using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using SpeedwagonSts.Client.Core.Local;
using SpeedwagonSts.Client.Resources;

namespace SpeedwagonSts.Client.Core;

// Only control messages cross the UI bridge. Audio uses the typed callbacks in MacAudio.
internal sealed class MacClient
{
    delegate void Command(string json);
    delegate void Frame(IntPtr data, int length);
    [DllImport(Native.Library)] static extern void sw_run(string initial, Command callback, Frame frame);
    volatile BoardServer? _board;
    string? _room;
    readonly CaptionRelay _captions;

    public MacClient()
    {
        NormalizeEngine(_settings);
        _host.Settings = _settings.Local;
        _captions = new CaptionRelay(_host.TranslateCaptionAsync,
            (row, code, text) => Post("caption", new { row, code, text }));
    }
    [DllImport(Native.Library)] static extern void sw_post(string json);

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    readonly Channel<string> _requests = Channel.CreateUnbounded<string>();
    readonly Dictionary<int, InterpreterPipeline> _running = [];
    readonly Dictionary<int, (Guid Group, bool Single)> _starts = [];
    readonly LocalEngineHost _host = new();
    readonly Dictionary<string, CancellationTokenSource> _jobs = [];
    AppSettings _settings = AppSettings.Load();
    string? _browserToken;
    static bool Korean => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko";

    object Installation()
    {
        var missing = LocalEngineCatalog.Components(_settings.Local).Where(c => !c.Installed).ToList();
        return new { count = missing.Count, bytes = missing.Sum(c => c.ApproxBytes) };
    }

    public void Run()
    {
        Command callback = text =>
        {
            if (IsUnshare(text)) _board?.Stop();
            _requests.Writer.TryWrite(text);
        };
        Frame frame = (data, length) => _board?.Publish(data, length);
        _ = Task.Run(ProcessRequests);
        sw_run(JsonSerializer.Serialize(new
        {
            settings = _settings, korean = Korean, voices = VoiceCatalog.Fallback.Voices,
            installation = Installation(), root = LocalEngineCatalog.Root, languages = CaptionLanguage.All,
        }, Json), callback, frame);
        _board?.Stop();
        _captions.Dispose();
        GC.KeepAlive(frame);
        GC.KeepAlive(callback);
    }

    // Requests run one at a time, and starting or finishing a direction can hold the queue for a while
    // (permission dialog, last phrase). Ending a share must disconnect its guests without that wait.
    // The queued request still runs, and covers a share that has not opened yet.
    internal static bool IsUnshare(string text)
    {
        if (!text.Contains("\"unshare\"")) return false;
        try { return JsonNode.Parse(text) is JsonObject message && message.Str("action") == "unshare"; }
        catch (JsonException) { return false; }
    }

    static void Post(string kind, object? value = null, int id = -1) =>
        sw_post(JsonSerializer.Serialize(new { kind, id, value }, Json));

    async Task ProcessRequests()
    {
        await foreach (var text in _requests.Reader.ReadAllAsync())
        {
            int id = -1;
            string action = "";
            try
            {
                var message = JsonNode.Parse(text)!.AsObject();
                id = message.Int("id") ?? -1;
                action = message.Str("action")!;
                if (message["settings"] is { } settings)
                {
                    _settings = settings.Deserialize<AppSettings>(Json)!;
                    NormalizeEngine(_settings);
                    _settings.Save();
                    _host.Settings = _settings.Local;
                    Post("installation", Installation());
                    foreach (var (i, p) in _running)
                        if (!_starts[i].Single && (id < 0 || id == i)) p.ApplyLiveSettings(_settings.Pipelines[i]);
                }
                switch (action)
                {
                    case "networks": Post("networks", BoardServer.Addresses().Select(a => a.ToString()).Distinct()); break;
                    case "share": ShareBoard(message.Str("room")!, message.Str("address")!); break;
                    case "unshare": _board?.Stop(); _board = null; _room = null; break;
                    case "presenter":
                        if (_room != null && _room == message.Str("room"))
                            _board?.Presenter(message.Str("name") ?? "", message.Str("pixels") ?? "");
                        break;
                    case "offerCaptions":
                        if (_room != null && _room == message.Str("room"))
                            _board?.OfferCaptions(message.Str("grant"), _settings.EngineMode == "local", message.Str("permit"));
                        break;
                    case "guestCaption":
                        _captions.Guest(message.Str("row")!, message.Str("source")!, message.Str("from")!, message.Str("to")!,
                            message["targets"]?.Deserialize<string[]>() ?? [],
                            _board?.Audience(message.Str("grant"), message.Str("guest"), message.Str("permit"),
                                message["hints"]?.Deserialize<string[]>()) ?? [],
                            _settings.EngineMode == "local" && _host.IsRunning);
                        break;
                    case "caption":
                        var participants = _board?.Audience(message.Str("grant"), hints: message["hints"]?.Deserialize<string[]>()) ?? [];
                        var selected = message["targets"]?.Deserialize<string[]>() ?? [];
                        _captions.Publish(message.Str("row")!, message.Str("source")!, message.Str("from")!,
                            message.Str("translation")!, message.Str("to")!, selected, participants,
                            _settings.EngineMode == "local" && _host.IsRunning);
                        break;
                    case "startAll":
                        // Resolve the route before opening any input. One denied
                        // sign-in must not trigger one prompt per direction.
                        var server = ResolveServer(_settings, Access);
                        var group = Guid.NewGuid();
                        for (int i = 0; i < _settings.Pipelines.Count; i++)
                        {
                            try { await Start(i, false, server, group); }
                            catch (Exception ex) { Post("error", ex.Message, i); Post("stopped", null, i); }
                        }
                        break;
                    case "start": await Start(id, false, ResolveServer(_settings, Access)); break;
                    case "single": await Start(id, true, ResolveServer(_settings, Access)); break;
                    case "finish":
                        if (_starts.TryGetValue(id, out var started) && started.Single &&
                            (message.Str("key") == null || message.Str("key") == started.Group.ToString()))
                            await Stop(id, true);
                        break;
                    case "denied":
                        // Related directions share credentials. Ignore a delayed failure from a previous run.
                        if (_starts.TryGetValue(id, out var denied) && message.Str("key") == denied.Group.ToString())
                        {
                            foreach (var i in _starts.Where(p => p.Value.Group == denied.Group).Select(p => p.Key).ToArray())
                                await Stop(i);
                            Post("accessRequired", message.Str("reason"));
                        }
                        break;
                    case "stop":
                    case "failed":
                        if (message.Str("key") == null ||
                            (_starts.TryGetValue(id, out var current) && current.Group.ToString() == message.Str("key")))
                            await Stop(id);
                        break;
                    case "flush": _running.GetValueOrDefault(id)?.Flush(); break;
                    case "clear": _running.GetValueOrDefault(id)?.ClearAll(); break;
                    case "account": Account(); break;
                    case "logout":
                        if (!UsesAccess(_settings)) break;
                        AccessLogin.Logout();
                        CloudflareAccess.Delete();
                        _browserToken = null;
                        Account();
                        break;
                    case "service":
                        if (!UsesAccess(_settings)) break;
                        CloudflareAccess.Save(message.Str("clientId")!, message.Str("secret")!);
                        Account();
                        break;
                    case "cancel": _jobs.GetValueOrDefault(message.Str("job")!)?.Cancel(); break;
                    case "finished":
                        string job = message.Str("job")!;
                        if (_jobs.Remove(job, out var cts)) cts.Dispose();
                        Post("finished", job);
                        if (job == "install") Post("installation", Installation());
                        if (job == "login") Account();
                        // The alert offers the local engine only while no job is active, so report this last.
                        if (message.Str("denied") is { } refusal) Post("accessRequired", refusal);
                        break;
                    case "install": case "login": case "health": case "preview": case "replay":
                        if (_jobs.ContainsKey(action)) break;
                        var source = _jobs[action] = new CancellationTokenSource();
                        _ = RunJob(action, message, _settings, source.Token);
                        break;
                }
            }
            catch (Exception e)
            {
                if (action == "startAll")
                {
                    for (int i = 0; i < _settings.Pipelines.Count; i++)
                        if (!_running.ContainsKey(i)) Post("stopped", null, i);
                }
                else if (id >= 0 && !_running.ContainsKey(id)) Post("stopped", null, id);
                Post(e is AccessDeniedException ? "accessRequired" : "error", e.Message, id);
            }
        }
    }

    async Task<string> PrepareReply(short[]? audio, string code, CancellationToken ct)
    {
        var snapshot = _settings;
        if (snapshot.EngineMode != "local") throw new InvalidOperationException();
        await _host.EnsureStartedAsync(Math.Max(12000, snapshot.Pipelines.Max(p => p.MaxChunkMs)), ct);
        if (audio == null) return "";
        var result = await _host.TranscribeAsync(audio, code, ct);
        return result.Text;
    }

    void ShareBoard(string room, string address)
    {
        _board?.Stop();
        _room = room;
        var board = _board = new BoardServer((type, data) => Post("board", new { room, type, data }), Korean, PrepareReply);
        _ = Task.Run(async () =>
        {
            string? failure = null;
            try
            {
                bool internet = address == "internet";
                var ip = internet ? System.Net.IPAddress.Loopback :
                    BoardServer.Addresses().FirstOrDefault(a => a.ToString() == address) ??
                    throw new IOException(Korean ? "선택한 네트워크에 연결되지 않았습니다." : "Network unavailable.");
                await board.RunAsync(ip, internet);
                failure = Korean ? "링크 공유가 종료됐습니다." : "Link sharing ended.";
            }
            catch (Exception e) { failure = e.Message; }
            finally { Post("board", new { room, type = "ended", data = failure }); }
        });
    }

    CloudflareAccess? Access()
    {
        if (_browserToken == null || !Jwt.IsValid(_browserToken)) _browserToken = AccessLogin.SavedToken();
        return _browserToken != null ? CloudflareAccess.FromUserToken(_browserToken) : CloudflareAccess.LoadServiceToken();
    }

    void Account()
    {
        if (!UsesAccess(_settings)) return;
        var access = Access();
        Post("account", access?.Email ?? access?.Source ?? (Korean ? "저장된 로그인 정보가 없습니다." : "No saved sign-in."));
    }

    // A saved URL alone never selects a remote engine.
    internal static void NormalizeEngine(AppSettings settings)
    {
        if (settings.EngineMode != "server") settings.EngineMode = "local";
        settings.ServerUrl ??= "";
    }

    internal static bool UsesAccess(AppSettings settings) =>
        settings.EngineMode == "server" &&
        Uri.TryCreate(settings.ServerUrl?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo.Length == 0 && CloudflareAccess.AppliesTo(uri);

    internal static ServerApi? ResolveServer(AppSettings settings, Func<CloudflareAccess?> readAccess)
    {
        if (settings.EngineMode != "server") return null;
        if (!Uri.TryCreate(settings.ServerUrl?.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || (uri.IsLoopback && uri.Scheme == "http")) || uri.UserInfo.Length > 0)
            throw new InvalidOperationException(Korean ? "HTTPS 서버 주소를 입력하세요." : "Enter an HTTPS server URL.");
        CloudflareAccess? access = null;
        if (CloudflareAccess.AppliesTo(uri))
            access = readAccess() ?? throw new AccessDeniedException(Korean
                ? "이 서버는 Cloudflare Access 로그인이 필요합니다. 로컬 통역을 사용하거나 설정에서 로그인하세요."
                : "This server requires Cloudflare Access. Use the on-device engine or open Settings to sign in.");
        return new ServerApi(uri.AbsoluteUri, access);
    }

    async Task RunJob(string job, JsonObject m, AppSettings snapshot, CancellationToken ct)
    {
        string? denied = null;
        try
        {
            switch (job)
            {
                case "install":
                    var progress = new Progress<LocalEngineInstaller.Progress>(p => Post("progress", p));
                    await LocalEngineInstaller.InstallAsync(snapshot.Local, progress, ct);
                    break;
                case "login":
                    if (!UsesAccess(snapshot)) return;
                    _browserToken = await AccessLogin.LoginAsync(s => Post("log", s), ct);
                    break;
                case "health":
                    if (ResolveServer(snapshot, Access) is not { } api) return;
                    var health = await api.GetHealthAsync(ct);
                    Post("health", health.Summary);
                    if (health.Healthy) Post("voices", (await api.GetVoicesAsync(ct)).Voices);
                    break;
                case "replay":
                    var output = AudioDeviceCatalog.PersonalOutput(m.Str("monitor"));
                    using (var player = new ClipPlayer(output, 100))
                    {
                        var speech = await MacSpeech.Render(m.Str("text")!, m.Str("language")!, ct);
                        ct.ThrowIfCancellationRequested();
                        player.Enqueue(speech);
                        while (player.IsBusy) await Task.Delay(50, ct);
                    }
                    break;
                case "preview":
                    var p = snapshot.Pipelines[m.Int("id")!.Value];
                    bool ko = m.Str("language") == "ko";
                    byte[] audio;
                    var previewServer = ResolveServer(snapshot, Access);
                    if (previewServer == null)
                    {
                        await _host.EnsureStartedAsync(snapshot.Pipelines.Max(x => x.MaxChunkMs), ct);
                        audio = await Task.Run(() => _host.Synthesize(ko ? "안녕하세요. 통역을 시작합니다." : "Hello. Let's start the meeting.",
                            ko ? "ko" : "en", ko ? p.LocalKoVoice : p.LocalEnVoice).Wav, ct);
                    }
                    else audio = await previewServer.GetPreviewAsync(ko ? p.KoVoice : p.EnVoice, ct: ct);
                    await ClipPlayer.PlayOnceAsync(audio, AudioDeviceCatalog.PersonalOutput(p.MonitorDeviceId).Id);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (AccessDeniedException e) { denied = e.Message; }
        catch (Exception e) { Post("error", e.Message); }
        finally { _requests.Writer.TryWrite(JsonSerializer.Serialize(new { action = "finished", job, denied })); }
    }

    async Task Start(int id, bool single, ServerApi? server, Guid? group = null)
    {
        if (_running.ContainsKey(id)) return;
        if (_running.Count == 0) _host.BeginConversation();
        var settings = _settings.Pipelines[id].Clone();
        if (single)
        {
            if (settings.InputKind != InputKind.CaptureDevice) throw new InvalidOperationException("Microphone required");
            settings.MaxChunkMs = 15000;
            settings.VadSilenceMs = Math.Max(650, settings.VadSilenceMs);
        }
        bool local = server == null;
        if (local && !LocalEngineCatalog.IsInstalled(_settings.Local)) throw new InvalidOperationException(Strings.LocalEngineNotInstalled);
        if (settings.InputKind == InputKind.CaptureDevice)
        {
            var input = AudioDeviceCatalog.Open(settings.InputDeviceId, DataFlow.Capture);
            if (AudioDeviceCatalog.IsVirtualCable(input.Name) &&
                (settings.OutputDeviceId != "" && AudioDeviceCatalog.Open(settings.OutputDeviceId, DataFlow.Render).Id == input.Id ||
                 settings.MonitorDeviceId == input.Id))
                throw new InvalidOperationException(Korean ? "같은 가상 장치를 입력과 출력에 사용할 수 없습니다." : "Choose different virtual input and output devices.");
        }
        var key = group ?? Guid.NewGuid();
        void Denied(string reason) => _requests.Writer.TryWrite(JsonSerializer.Serialize(new { action = "denied", id, key, reason }));
        var pipeline = new InterpreterPipeline(settings, current => local
            ? new LocalSession(_host, current)
            : new StsSession(server!.WebSocketUri, () => current().ToConfigMessage(), server.Access)
            {
                AccessRejected = server.Access == null ? null : Denied
            });
        if (settings.Diagnostics)
            pipeline.Diagnostics = new DiagnosticsRecorder(settings.Name, settings, local, local ? _host.Description : server!.BaseUri.Host);
        void FinishPhrase() => _requests.Writer.TryWrite(JsonSerializer.Serialize(new { action = "finish", id, key }));
        bool stopping = false;
        void Failed()
        {
            if (stopping) return;
            stopping = true;
            _requests.Writer.TryWrite(JsonSerializer.Serialize(new { action = "failed", id, key }));
        }
        pipeline.Level += (level, muted) => Post("level", new { level, muted, backlog = pipeline.BacklogMs }, id);
        pipeline.Log += text => Post("log", text.Replace("Vulkan", "Metal"), id);
        pipeline.StateChanged += state =>
        {
            if (single && state == ConnectionState.Ready)
                _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => FinishPhrase());
            if (state == ConnectionState.Stopped) Failed();
            else Post("state", state.ToString(), id);
        };
        pipeline.CaptureFailed += ex => { Post("error", ex.Message, id); Failed(); };
        pipeline.ServerEvent += e =>
        {
            if (single && e.Str("type") == "chunk") FinishPhrase();
            if (e.Str("type") is "ready" or "transcript" or "same_language" or "translation_delta" or "translation"
                or "chunk_done" or "playback_skipped" or "error") Post("event", e, id);
        };
        await pipeline.StartAsync();
        _running.Add(id, pipeline);
        _starts[id] = (key, single);
        Post("started", new { remote = pipeline.DeliversToOtherParty, folder = pipeline.Diagnostics?.Folder }, id);
    }

    async Task Stop(int id, bool finish = false)
    {
        if (!_running.Remove(id, out var pipeline)) return;
        _starts.Remove(id);
        try
        {
            if (finish)
            {
                Post("state", "Finishing", id);
                await pipeline.StopGracefullyAsync();
                return;
            }
            pipeline.ClearAll();
            await pipeline.DisposeAsync();
        }
        finally { Post("stopped", null, id); }
    }
}
