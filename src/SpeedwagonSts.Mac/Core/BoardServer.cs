using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpeedwagonSts.Client.Core.Local;

namespace SpeedwagonSts.Client.Core;

// Separate board roles from optional caption and reply permissions. Participant
// packets never enter the host command channel.
internal sealed partial class BoardServer
{
    internal record Stroke(int color, int width, double[][] points);
    public static string TunnelExe => Path.Combine(LocalEngineCatalog.EnginesDir, "cloudflared-2026.12.2", "cloudflared");
    static readonly byte[] Page = Resource("Board.html");
    static readonly Dictionary<string, byte[]> Scripts = new[] { "Board.js", "Room.js", "Talk.js", "Microphone.js" }
        .ToDictionary(name => "/" + name, Resource);
    readonly string _viewer = RandomNumberGenerator.GetHexString(48);
    readonly string _editor = RandomNumberGenerator.GetHexString(48);
    readonly byte[] _viewerBytes;
    readonly byte[] _editorBytes;
    readonly ConcurrentDictionary<WebSocket, BoardPeer> _clients = new();
    readonly object _gate = new();
    string? _session;
    bool _multi;
    readonly SemaphoreSlim _httpCapacity = new(32);
    readonly SemaphoreSlim _capacity = new(16);
    readonly CancellationTokenSource _stop = new();
    readonly Action<string, object> _notify;
    readonly bool _korean;
    string _origin = "";
    public int Count => _clients.Count;
    public string ViewLink => _origin + "/#" + _viewer;
    public string EditLink => _origin + "/#" + _editor;

    public BoardServer(Action<string, object> notify, bool korean,
                       Func<short[]?, string, CancellationToken, Task<string>>? prepare = null)
    {
        _viewerBytes = Encoding.ASCII.GetBytes(_viewer);
        _editorBytes = Encoding.ASCII.GetBytes(_editor);
        _prepare = prepare;
        _notify = notify;
        _korean = korean;
    }

    static byte[] Resource(string name)
    {
        using var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Speedwagon." + name)!;
        using var bytes = new MemoryStream();
        input.CopyTo(bytes);
        return bytes.ToArray();
    }

    public static IEnumerable<IPAddress> Addresses()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(x => x.OperationalStatus == OperationalStatus.Up))
        foreach (var endpoint in adapter.GetIPProperties().UnicastAddresses)
        {
            var ip = endpoint.Address;
            if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
            var b = ip.GetAddressBytes();
            if (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 100 && b[1] is >= 64 and <= 127) yield return ip;
        }
    }

    public void Stop()
    {
        _stop.Cancel();
        lock (_gate)
        {
            _replyStop?.Cancel();
            _replyStop?.Dispose();
            _replyStop = null;
            _session = _replies = null;
        }
    }

    public void Publish(IntPtr pointer, int size)
    {
        if (_stop.IsCancellationRequested || _clients.IsEmpty || size is <= 0 or > 4_000_000) return;
        var bytes = new byte[size];
        Marshal.Copy(pointer, bytes, 0, size);
        Publish(bytes);
    }

    internal void Publish(byte[] bytes)
    {
        foreach (var peer in _clients.Values) peer.Image(bytes);
    }

    public void OfferCaptions(string? session, bool multi, string? replies = null)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            if (!multi || session == null || _prepare == null || string.IsNullOrEmpty(replies)) replies = null;
            if (_session != session || _replies != replies)
            {
                _replyStop?.Cancel();
                _replyStop?.Dispose();
                _replyStop = replies == null ? null : CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                if (_speaker != null) AnnounceSpeaker(null);
            }
            _session = session;
            _replies = replies;
            _multi = multi;
            foreach (var peer in _clients.Values) peer.Offer(session, multi, replies);
        }
        Listeners();
    }

    public Dictionary<string, List<Action<string>>> Audience(string? session, string? guest = null,
        string? replies = null, string[]? hints = null)
    {
        var result = new Dictionary<string, List<Action<string>>>();
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || string.IsNullOrEmpty(session) || session != _session) return result;
            Participant speaker = _presenter;
            if (guest != null)
            {
                var peer = _clients.Values.FirstOrDefault(p => p.Person.id == guest);
                if (peer == null || replies == null || replies != _replies) return result;
                speaker = peer.Person;
            }
            foreach (var peer in _clients.Values)
            {
                if (peer.Subscribe(session, speaker, replies, hints) is not { } subscription) continue;
                if (!result.TryGetValue(subscription.Code, out var list)) result[subscription.Code] = list = [];
                list.Add(subscription.Deliver);
            }
        }
        return result;
    }

    void Listeners()
    {
        _notify("listeners", _clients.Values.Select(p => p.Language).Where(s => s.Length > 0).ToArray());
    }

    public async Task RunAsync(IPAddress address, bool internet)
    {
        var ct = _stop.Token;
        if (internet && !IPAddress.IsLoopback(address)) throw new ArgumentException("Loopback required");
        HttpListener? listener = null;
        int port = 0;
        string local = "";
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var probe = new TcpListener(address, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            local = $"http://{address}:{port}";
            var candidate = new HttpListener();
            candidate.Prefixes.Add(local + "/");
            try
            {
                candidate.Start();
                listener = candidate;
                break;
            }
            catch (HttpListenerException) when (attempt < 4)
            {
                candidate.Close();
            }
        }
        if (listener == null) throw new HttpListenerException(48, "Could not bind a local board port.");
        Process? tunnel = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (internet)
            {
                if (!File.Exists(TunnelExe)) throw new FileNotFoundException(_korean
                    ? "인터넷 공유 도구를 설치하세요. ./script/install_board_tunnel.sh"
                    : "Install the internet share helper with ./script/install_board_tunnel.sh");
                var start = new ProcessStartInfo(TunnelExe,
                    $"tunnel --no-autoupdate --url {local} --http-host-header 127.0.0.1:{port}")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                MacEngines.Supervise(start);
                var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                tunnel = new Process { StartInfo = start, EnableRaisingEvents = true };
                void Read(object _, DataReceivedEventArgs line)
                {
                    if (line.Data == null || url.Task.IsCompleted) return;
                    var match = Regex.Match(line.Data, @"https://[a-z0-9-]+\.trycloudflare\.com\b");
                    if (match.Success) url.TrySetResult(match.Value);
                }
                tunnel.OutputDataReceived += Read;
                tunnel.ErrorDataReceived += Read;
                tunnel.Exited += (_, _) => {
                    url.TrySetException(new IOException("Cloudflare Quick Tunnel"));
                    _stop.Cancel();
                };
                tunnel.Start();
                tunnel.BeginErrorReadLine();
                tunnel.BeginOutputReadLine();
                _origin = await url.Task.WaitAsync(TimeSpan.FromSeconds(35), ct);
            }
            else _origin = local;
            ct.ThrowIfCancellationRequested();
            _notify("links", new { view = ViewLink, draw = EditLink });
            while (!ct.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(ct);
                if (!_httpCapacity.Wait(0)) { Refuse(context.Response); continue; }
                _ = Serve(context, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            Stop();
            listener.Close();
            foreach (var peer in _clients.Keys) peer.Abort();
            if (tunnel != null)
            {
                try { tunnel.StandardInput.Close(); } catch (InvalidOperationException) { }
                tunnel.Dispose();
            }
        }
    }

    // A visitor who has already gone must not end the share for everyone else.
    static void Refuse(HttpListenerResponse response)
    {
        try { response.StatusCode = 503; response.Close(); }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }

    async Task Serve(HttpListenerContext ctx, CancellationToken ct)
    {
        var request = ctx.Request;
        var response = ctx.Response;
        WebSocket? socket = null;
        bool holdsHttp = true;
        bool holdsWs = false;
        try
        {
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Permissions-Policy"] = "camera=(), geolocation=(), microphone=(self)";
            response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; worker-src 'self'; style-src 'unsafe-inline'; connect-src 'self' " +
                (_origin.StartsWith("https:") ? "wss://" : "ws://") + new Uri(_origin).Authority + "; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            if (request.HttpMethod != "GET" || request.HasEntityBody) { response.StatusCode = 405; return; }
            var path = request.Url?.AbsolutePath ?? "";
            var bytes = path == "/" ? Page : Scripts.GetValueOrDefault(path);
            if (bytes != null)
            {
                response.ContentType = path == "/" ? "text/html; charset=utf-8" : "text/javascript; charset=utf-8";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, ct);
                return;
            }
            if (request.Url?.AbsolutePath != "/board" || !request.IsWebSocketRequest
                || request.Headers["Origin"] != _origin) { response.StatusCode = 403; return; }
            if (!_capacity.Wait(0)) { response.StatusCode = 503; return; }
            holdsWs = true;
            _httpCapacity.Release();
            holdsHttp = false;
            socket = (await ctx.AcceptWebSocketAsync(null).WaitAsync(ct)).WebSocket;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lifetime.CancelAfter(TimeSpan.FromSeconds(8));
            var buffer = new byte[8192];
            int size = await Receive(socket, buffer, lifetime.Token);
            if (size != 48) return;
            var keySpan = buffer.AsSpan(0, size);
            bool editor = CryptographicOperations.FixedTimeEquals(keySpan, _editorBytes);
            bool viewer = CryptographicOperations.FixedTimeEquals(keySpan, _viewerBytes);
            if (!editor && !viewer) return;
            await socket.SendAsync(Encoding.ASCII.GetBytes(editor ? "draw" : "view").AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
            lifetime.CancelAfter(Timeout.Infinite);
            var peer = new BoardPeer(Interlocked.Increment(ref _serial));
            lock (_gate)
            {
                _clients[socket] = peer;
                if (_session != null) peer.Offer(_session, _multi, _replies);
            }
            _notify("peers", Count);
            var outgoing = peer.WriteAsync(socket, lifetime.Token);
            var incoming = ReadMessages(socket, peer, editor, lifetime.Token);
            await Task.WhenAny(outgoing, incoming);
            lifetime.Cancel();
            socket.Abort();
            await Task.WhenAll(outgoing, incoming);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or WebSocketException
                                       or JsonException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            if (socket != null)
            {
                if (_clients.TryRemove(socket, out var previous))
                {
                    lock (_gate)
                    {
                        previous.Offer(null, false);
                        if (_speaker == previous) AnnounceSpeaker(null);
                        if (previous.Joined) Roster();
                    }
                    _notify("peers", Count);
                    Listeners();
                }
                socket.Dispose();
            }
            else { try { response.Close(); } catch { } }
            if (holdsHttp) _httpCapacity.Release();
            if (holdsWs) _capacity.Release();
        }
    }

    static async Task<int> Receive(WebSocket socket, byte[] bytes, CancellationToken ct)
    {
        int offset = 0;
        while (offset < bytes.Length)
        {
            var part = await socket.ReceiveAsync(bytes.AsMemory(offset), ct);
            if (part.MessageType != WebSocketMessageType.Text || part.Count == 0) return 0;
            offset += part.Count;
            if (part.EndOfMessage) return offset;
        }
        return 0;
    }

    async Task ReadMessages(WebSocket socket, BoardPeer peer, bool editor, CancellationToken ct)
    {
        var buffer = new byte[514048];  // 12 seconds of PCM16 as Base64, plus a bounded JSON envelope.
        while (true)
        {
            int length = await Receive(socket, buffer, ct);
            if (length == 0) return;
            using var packet = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (packet.RootElement.ValueKind != JsonValueKind.Object) return;
            if (packet.RootElement.TryGetProperty("type", out var type))
            {
                string? command = type.GetString();
                if (command == "listen")
                {
                    if (length > 256 || !packet.RootElement.TryGetProperty("code", out var code)
                        || code.GetString() is not { Length: <= 12 } language) return;
                    if (peer.Select(language)) Listeners();
                }
                else if (command == null || length > (command == "voice" ? 514048 : command == "profile" ? 24000 : 8192)
                         || !await ParticipantMessage(peer, command, packet.RootElement, ct)) return;
                await Task.Delay(40, ct);
                continue;
            }
            if (!editor || length > 8192) return;
            var stroke = JsonSerializer.Deserialize<Stroke>(buffer.AsSpan(0, length));
            if (stroke == null || stroke.color is < 0 or > 4 || stroke.width is < 2 or > 14 ||
                stroke.points is not { Length: > 0 and <= 128 } ||
                stroke.points.Any(p => p is not { Length: 2 } || p.Any(n => !double.IsFinite(n) || n is < 0 or > 1))) return;
            _notify("stroke", stroke);
            await Task.Delay(40, ct);
        }
    }

}
