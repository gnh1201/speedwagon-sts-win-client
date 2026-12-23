using SpeedwagonSts.Client.Resources;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace SpeedwagonSts.Client.Core;

public enum ConnectionState { Stopped, Connecting, Ready, Reconnecting }

/// <summary>
/// One speedwagon-sts WebSocket session (spec §3) with automatic reconnection,
/// keepalive pings, and audio_meta ↔ binary MP3 frame pairing.
/// All events are raised on background threads.
/// </summary>
public sealed class StsSession : IStsSession
{
    const int MaxMessageBytes = 16 * 1024 * 1024;
    const int MaxPendingAudioFrames = 50; // ~5 s at 100 ms frames
    static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(20);
    static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(65);

    readonly Uri _uri;
    readonly Func<JsonObject> _configFactory;
    readonly CancellationTokenSource _cts = new();
    readonly object _doneLock = new();
    Task? _runTask;
    volatile Channel<Outgoing>? _out;
    volatile ClientWebSocket? _ws;
    int _pendingAudio;
    long _lastReceive;
    TaskCompletionSource<int>? _doneTcs;

    readonly CloudflareAccess? _access;
    /// <summary>
    /// The upgrade goes through a handler that never follows redirects: ClientWebSocket's own handler follows
    /// Cloudflare Access's 302 to the login page (and would take the request headers along).
    /// </summary>
    static readonly HttpMessageInvoker NoRedirect = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
#if MACOS
    // Only the Mac Access client opts into stopping on an authentication rejection.
    internal Action<string>? AccessRejected { get; init; }
    static readonly HttpMessageInvoker Loopback = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
#endif

    public StsSession(Uri uri, Func<JsonObject> configFactory, CloudflareAccess? access = null)
    {
        _uri = uri;
        _configFactory = configFactory;
        _access = access;
    }

    public ConnectionState State { get; private set; } = ConnectionState.Stopped;
    public string? SessionId { get; private set; }

    public event Action<ConnectionState>? StateChanged;
    /// <summary>Every JSON message from the server (including audio_meta).</summary>
    public event Action<JsonObject>? MessageReceived;
    /// <summary>MP3 bytes, paired with their audio_meta (null if none preceded the frame).</summary>
    public event Action<JsonObject?, byte[]>? AudioReceived;
    public Func<int>? PlaybackBacklogMs { get; set; } // the server picks its own speaking rate
    public DiagnosticsRecorder? Diagnostics { get; set; }
    public event Action<string>? Log;

    readonly record struct Outgoing(byte[] Data, WebSocketMessageType Type, bool IsAudio);

    public void Start()
    {
        if (_runTask != null) throw new InvalidOperationException("Already started.");
        _runTask = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>Queue one PCM16 frame. Dropped while not connected (live audio is never replayed late).</summary>
    public bool TrySendAudio(byte[] pcm)
    {
        var ch = _out;
        if (ch == null || State != ConnectionState.Ready) return false;
        if (Interlocked.Increment(ref _pendingAudio) > MaxPendingAudioFrames)
        {
            Interlocked.Decrement(ref _pendingAudio);
            return false;
        }
        if (ch.Writer.TryWrite(new Outgoing(pcm, WebSocketMessageType.Binary, true))) return true;
        Interlocked.Decrement(ref _pendingAudio);
        return false;
    }

    public bool SendJson(JsonObject msg)
    {
        var ch = _out;
        if (ch == null || State != ConnectionState.Ready) return false;
        return ch.Writer.TryWrite(new Outgoing(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, false));
    }

    /// <summary>Re-send the current config (live voice / language / VAD changes).</summary>
    public bool SendConfig() => SendJson(_configFactory());

    /// <summary>Send {"type":"end"} and wait for the server's "done".</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        TaskCompletionSource<int> tcs;
        lock (_doneLock)
        {
            _doneTcs ??= new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _doneTcs;
        }
        if (!SendJson(new JsonObject { ["type"] = "end" })) return false;
        return await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false) == tcs.Task;
    }

    async Task RunAsync(CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(attempt == 0 ? ConnectionState.Connecting : ConnectionState.Reconnecting);
            var channel = Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });
            bool reachedReady = false;
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            // Service token on the upgrade request (only for the Access host); keep the HTTP status of a refused upgrade.
            _access?.Apply(ws.Options, _uri);
            ws.Options.CollectHttpResponseDetails = true;
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(10));
#if MACOS
                    await ws.ConnectAsync(_uri, _uri.IsLoopback ? Loopback : NoRedirect, connectCts.Token).ConfigureAwait(false);
#else
                    await ws.ConnectAsync(_uri, NoRedirect, connectCts.Token).ConfigureAwait(false);
#endif
                }
                _ws = ws;
                Interlocked.Exchange(ref _lastReceive, Environment.TickCount64);
                RaiseLog(string.Format(Strings.LogConnected, _uri));

                var recv = ReceiveLoopAsync(ws, channel, () => reachedReady = true, connCts.Token);
                var send = SendLoopAsync(ws, channel, connCts.Token);
                var keep = KeepAliveLoopAsync(channel, connCts.Token);
                var first = await Task.WhenAny(recv, send, keep).ConfigureAwait(false);
                connCts.Cancel();
                try { await first.ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    RaiseLog(string.Format(Strings.LogDisconnected, ex.Message));
                }
                try { await Task.WhenAll(recv, send, keep).ConfigureAwait(false); } catch { /* already reported */ }
#if MACOS
                if (ws.CloseStatus == WebSocketCloseStatus.PolicyViolation && AccessRejected != null)
                {
                    Safe(() => AccessRejected(CloudflareAccess.AuthClosed(_access)));
                    break;
                }
#endif
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) when (ws.HttpStatusCode != 0 &&
                CloudflareAccess.AuthFailure(ws.HttpStatusCode, Location(ws), _access) is { } authError)
            {
                RaiseLog(Strings.LogConnectFailedPrefix + authError);
#if MACOS
                if (AccessRejected != null)
                {
                    Safe(() => AccessRejected(authError));
                    break;
                }
#endif
            }
            catch (Exception ex)
            {
                RaiseLog(ex.Message.Contains("530")
                    ? Strings.LogConnectFailed530
                    : string.Format(Strings.LogConnectFailed, ex.Message));
            }
            finally
            {
                _ws = null;
                _out = null;
                Interlocked.Exchange(ref _pendingAudio, 0);
                channel.Writer.TryComplete();
            }

            if (ct.IsCancellationRequested) break;
            attempt = reachedReady ? 1 : attempt + 1;
            // 1s → 2s → 4s → 8s → max 15s, ±20% jitter so many clients don't retry in lockstep after a tunnel drop.
            var baseSeconds = Math.Min(15, Math.Pow(2, Math.Min(attempt - 1, 4)));
            var delay = TimeSpan.FromSeconds(baseSeconds * (0.8 + Random.Shared.NextDouble() * 0.4));
            SetState(ConnectionState.Reconnecting);
            RaiseLog(string.Format(Strings.LogReconnectIn, delay.TotalSeconds, attempt));
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        SetState(ConnectionState.Stopped);
    }

    static Uri? Location(ClientWebSocket ws) =>
        ws.HttpResponseHeaders?.TryGetValue("Location", out var v) == true && v.FirstOrDefault() is { } loc &&
        Uri.TryCreate(loc, UriKind.Absolute, out var u) ? u : null;

    async Task ReceiveLoopAsync(ClientWebSocket ws, Channel<Outgoing> channel, Action onReady, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        JsonObject? pendingMeta = null;
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    RaiseLog(r.CloseStatus == WebSocketCloseStatus.PolicyViolation
                        ? CloudflareAccess.AuthClosed(_access)
                        : string.Format(Strings.LogServerClosed, r.CloseStatus, r.CloseStatusDescription));
                    return;
                }
                ms.Write(buffer, 0, r.Count);
                if (ms.Length > MaxMessageBytes) throw new InvalidDataException(Strings.MessageTooLarge);
            } while (!r.EndOfMessage);
            Interlocked.Exchange(ref _lastReceive, Environment.TickCount64);

            if (r.MessageType == WebSocketMessageType.Binary)
            {
                // Spec §3.3.7: the very next binary frame after audio_meta is that clause's MP3.
                var meta = pendingMeta;
                pendingMeta = null;
                Safe(() => AudioReceived?.Invoke(meta, ms.ToArray()));
                continue;
            }

            JsonObject? msg;
            try { msg = JsonNode.Parse(ms.GetBuffer().AsSpan(0, (int)ms.Length)) as JsonObject; }
            catch (JsonException ex) { RaiseLog(string.Format(Strings.LogBadJson, ex.Message)); continue; }
            if (msg == null) continue;

            switch (msg.Str("type"))
            {
                case "ready":
                    SessionId = msg.Str("session_id");
                    // Spec §3.1: vad defaults to false — send our config before any audio.
                    channel.Writer.TryWrite(new Outgoing(
                        Encoding.UTF8.GetBytes(_configFactory().ToJsonString()), WebSocketMessageType.Text, false));
                    _out = channel;
                    onReady();
                    SetState(ConnectionState.Ready);
                    RaiseLog(string.Format(Strings.LogSessionReady, SessionId));
                    break;
                case "audio_meta":
                    if (msg["data"] is JsonNode data)
                    {
                        byte[] mp3;
                        try { mp3 = Convert.FromBase64String(data.GetValue<string>()); }
                        catch (FormatException) { RaiseLog(Strings.AudioMetaDecodeFailed); break; }
                        Safe(() => AudioReceived?.Invoke(msg, mp3));
                    }
                    else
                    {
                        pendingMeta = msg;
                    }
                    break;
                case "done":
                    lock (_doneLock)
                    {
                        _doneTcs?.TrySetResult(msg.Int("chunks") ?? 0);
                        _doneTcs = null;
                    }
                    break;
            }
            Safe(() => MessageReceived?.Invoke(msg));
        }
    }

    async Task SendLoopAsync(ClientWebSocket ws, Channel<Outgoing> channel, CancellationToken ct)
    {
        await foreach (var m in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (m.IsAudio) Interlocked.Decrement(ref _pendingAudio);
            await ws.SendAsync(m.Data, m.Type, true, ct).ConfigureAwait(false);
        }
    }

    async Task KeepAliveLoopAsync(Channel<Outgoing> channel, CancellationToken ct)
    {
        var ping = Encoding.UTF8.GetBytes("{\"type\":\"ping\"}");
        using var timer = new PeriodicTimer(PingInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastReceive) > DeadAfter.TotalMilliseconds)
                throw new TimeoutException(Strings.ServerNoPong);
            channel.Writer.TryWrite(new Outgoing(ping, WebSocketMessageType.Text, false));
        }
    }

    void SetState(ConnectionState s)
    {
        if (State == s) return;
        State = s;
        Safe(() => StateChanged?.Invoke(s));
    }

    void RaiseLog(string text) => Safe(() => Log?.Invoke(text));

    void Safe(Action a)
    {
        try { a(); }
        catch (Exception ex) { try { Log?.Invoke(string.Format(Strings.LogEventError, ex.Message)); } catch { } }
    }

    public async ValueTask DisposeAsync()
    {
        var ws = _ws;
        if (ws != null && ws.State == WebSocketState.Open)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client stop", closeCts.Token).ConfigureAwait(false);
            }
            catch { /* best effort */ }
        }
        _cts.Cancel();
        if (_runTask != null)
        {
            try { await _runTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}

internal static class JsonExt
{
    public static string? Str(this JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(this JsonObject o, string key)
    {
        if (o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return null;
    }
}
