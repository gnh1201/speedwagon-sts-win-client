using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using NAudio.Wave;
using SpeedwagonSts.Client.Core.Local;

namespace SpeedwagonSts.Client.Core;

internal static partial class SmokeTests
{
    sealed class Progress : IProgress<LocalEngineInstaller.Progress>
    {
        public void Report(LocalEngineInstaller.Progress p)
        {
            if (p.Done == 0) Console.WriteLine($"{p.Index}/{p.Count} · {p.Component}");
        }
    }

    static void Check(bool pass, string detail)
    {
        if (!pass) throw new InvalidOperationException(detail);
    }

    // Exercise the same package and token-opening path used after browser sign-in.
    // This uses ephemeral local data only. No HTTP, browser, account or Keychain access.
    public static void AccessComponent()
    {
        var (client, clientPublic) = NaCl.Curve25519XSalsa20Poly1305.KeyPair();
        var (server, serverPublic) = NaCl.Curve25519XSalsa20Poly1305.KeyPair();
        using var sender = new NaCl.Curve25519XSalsa20Poly1305(server, clientPublic);
        var fixture = "offline sign-in check"u8;
        var sealedValue = new byte[24 + 16 + fixture.Length];
        System.Security.Cryptography.RandomNumberGenerator.Fill(sealedValue.AsSpan(0, 24));
        sender.Encrypt(sealedValue.AsSpan(24), fixture, sealedValue.AsSpan(0, 24));
        Check(fixture.SequenceEqual(AccessLogin.Open(sealedValue, serverPublic, client)), "Access component");
        Console.WriteLine("PASS · Cloudflare Access · " + typeof(NaCl.Curve25519XSalsa20Poly1305).Assembly.GetName().Name);
    }

    // Exercise the same selection path as start, preview and server health
    // without opening a device, the network or the real Keychain.
    static void EngineSelection()
    {
        int reads = 0;
        CloudflareAccess? Missing() { reads++; return null; }
        var settings = new AppSettings();
        Check(settings.EngineMode == "local", "Clean install must start locally");
        foreach (var mode in new[] { "local", "", "unknown" })
        {
            settings.EngineMode = mode;
            MacClient.NormalizeEngine(settings);
            Check(settings.EngineMode == "local" && !MacClient.UsesAccess(settings) &&
                  MacClient.ResolveServer(settings, Missing) == null && reads == 0, "Local route queried Access");
        }
        settings.EngineMode = "server";
        settings.ServerUrl = "http://127.0.0.1:8000";
        Check(!MacClient.UsesAccess(settings) && MacClient.ResolveServer(settings, Missing)?.BaseUri.IsLoopback == true &&
              reads == 0, "Independent server queried Access");

        settings.ServerUrl = AppSettings.DefaultServerUrl;
        Check(MacClient.UsesAccess(settings), "Default server lost Access");
        bool rejected = false;
        try { MacClient.ResolveServer(settings, Missing); }
        catch (AccessDeniedException) { rejected = true; }
        Check(rejected && reads == 1, "Expected one sign-in check");
        settings.EngineMode = "local";
        Check(MacClient.ResolveServer(settings, Missing) == null && reads == 1, "Local switch retried login");
        Console.WriteLine("PASS · local, custom server and Access engine selection (offline)");
    }

    public static async Task BasicAsync()
    {
        EngineSelection();
        AccessComponent();
        foreach (var phrase in new[] { "bigger.", "The weather over there.", "over there.", "The weather over there, bigger." })
            Check(LocalEngineHost.TranscriptLanguage(phrase, "ko") == "en", phrase);
        Check(LocalEngineHost.TranscriptLanguage("GitHub에서 확인할게요.", "ko") == "ko", "Mixed Korean");
        Check(LocalEngineHost.TranscriptLanguage("네.", "ko") == "ko", "Short Korean");
        Check(LocalEngineHost.IsReferenceText("We will launch the product.") &&
              !LocalEngineHost.IsReferenceText("The meetings? It's nine tomorrow morning.") &&
              !LocalEngineHost.IsReferenceText("내일 아침 9시에 만나요."), "Translation reference filter");
        Check(MacClient.IsUnshare("""{"action":"unshare","id":-1}""") &&
              !MacClient.IsUnshare("""{"action":"guestCaption","source":"unshare"}"""), "End share request");
        var mic = new PipelineSettings();
        SpeakerGuard.Rendered(new byte[3840]);
        Check(!SpeakerGuard.Mute(mic, true), "Idle output muted capture");
        SpeakerGuard.Rendered(BitConverter.GetBytes(0.1f));
        Check(SpeakerGuard.Mute(mic, true), "Speaker leakage");
        Check(!SpeakerGuard.Mute(mic, false), "System capture muted");
        Check(!SpeakerGuard.Mute(new() { PreventSpeakerEcho = false }, true), "Headphone opt-out");
        await Task.Delay(480);
        Check(!SpeakerGuard.Mute(mic, true), "Microphone did not reopen");

        int frames = 0;
        var framer = new Pcm16kFramer(WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        framer.FrameReady += (bytes, rms) => { Check(bytes.Length == 3200 && rms > 0, "PCM frame"); frames++; };
        var tone = Enumerable.Range(0, 960).Select(i => 0.1f * (float)Math.Sin(i * Math.PI / 48)).ToArray();
        var source = MemoryMarshal.AsBytes(tone.AsSpan()).ToArray();
        for (int i = 0; i < 51; i++) framer.Write(source, 0, source.Length);
        Check(frames == 10, "Resampling");
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions();
        Console.WriteLine($"PASS · language, microphone gate, PCM, ONNX · devices {AudioDeviceCatalog.Devices(DataFlow.Capture).Length} in / {AudioDeviceCatalog.Devices(DataFlow.Render).Length} out");
        await ServerAsync();
        await BoardAsync();
    }


    static async Task BoardAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var linked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drawing = new TaskCompletionSource<BoardServer.Stroke>(TaskCreationOptions.RunContinuationsAsynchronously);
        int edits = 0;
        var replies = new System.Collections.Concurrent.ConcurrentQueue<JsonNode>();
        var board = new BoardServer((type, data) =>
        {
            if (type == "links") linked.TrySetResult();
            if (type == "peers" && (int)data == 2) changed.TrySetResult();
            if (type == "stroke") { Interlocked.Increment(ref edits); drawing.TrySetResult((BoardServer.Stroke)data); }
            if (type == "reply") replies.Enqueue(System.Text.Json.JsonSerializer.SerializeToNode(data)!);
        }, false, (audio, _, _) => Task.FromResult(audio == null ? "" : "Voice check."));
        var serve = board.RunAsync(IPAddress.Loopback, false);
        try
        {
            await linked.Task.WaitAsync(ct);
            var page = new Uri(board.ViewLink);
            string origin = page.GetLeftPart(UriPartial.Authority);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            string html = await http.GetStringAsync(page, ct);
            Check(html.Contains("Speedwagon Board") && !html.Contains(page.Fragment[1..]) &&
                  !html.Contains(new Uri(board.EditLink).Fragment[1..]), "Board page");
            async Task<ClientWebSocket> Join(string url, string role)
            {
                var peer = new ClientWebSocket();
                peer.Options.Proxy = null;
                peer.Options.SetRequestHeader("Origin", origin);
                await peer.ConnectAsync(new Uri("ws://" + page.Authority + "/board"), ct);
                await peer.SendAsync(Encoding.ASCII.GetBytes(new Uri(url).Fragment[1..]).AsMemory(), WebSocketMessageType.Text, true, ct);
                var buffer = new byte[128];
                int size = (await peer.ReceiveAsync(buffer.AsMemory(), ct)).Count;
                Check(Encoding.ASCII.GetString(buffer, 0, size) == role, "Board role");
                return peer;
            }
            using var read = await Join(board.ViewLink, "view");
            using var write = await Join(board.EditLink, "draw");
            await changed.Task.WaitAsync(ct);
            board.Publish([255, 216, 1, 2, 255, 217]);
            foreach (var peer in new[] { read, write })
            {
                var bytes = new byte[100];
                var frame = await peer.ReceiveAsync(bytes.AsMemory(), ct);
                Check(frame.MessageType == WebSocketMessageType.Binary && frame.Count == 6 && bytes[2] == 1, "Board frame");
            }
            foreach (var file in new[] { "Board.js", "Room.js", "Talk.js", "Microphone.js" })
                Check((await http.GetStringAsync(origin + "/" + file, ct)).Length > 300, "Board script " + file);
            using (var bad = new ClientWebSocket())
            {
                bad.Options.Proxy = null;
                bad.Options.SetRequestHeader("Origin", origin);
                await bad.ConnectAsync(new Uri("ws://" + page.Authority + "/board"), ct);
                await bad.SendAsync(Encoding.ASCII.GetBytes(new string('0', 48)).AsMemory(), WebSocketMessageType.Text, true, ct);
                bool rejected = false;
                try
                {
                    var reply = await bad.ReceiveAsync(new byte[16].AsMemory(), ct);
                    rejected = reply.MessageType == WebSocketMessageType.Close || reply.Count == 0;
                }
                catch (WebSocketException) { rejected = true; }
                Check(rejected, "Invalid board key accepted");
            }
            var extraPeers = new List<ClientWebSocket>();
            try
            {
                for (int i = 0; i < 14; i++) extraPeers.Add(await Join(board.ViewLink, "view"));
                Check((await http.GetStringAsync(origin + "/Room.js", ct)).Length > 300, "Static asset starved by active sockets");
                bool full = false;
                try { extraPeers.Add(await Join(board.ViewLink, "view")); }
                catch (WebSocketException) { full = true; }
                Check(full, "17th board connection accepted");
            }
            finally { foreach (var peer in extraPeers) peer.Dispose(); }
            while (board.Count > 2) await Task.Delay(10, ct);
            await CheckConference(board, read, write, replies, ct);
            const string stroke = """{"color":2,"width":5,"points":[[0,0.3],[0.4,1]]}""";
            await read.SendAsync(Encoding.UTF8.GetBytes(stroke).AsMemory(), WebSocketMessageType.Text, true, ct);
            while (board.Count > 1) await Task.Delay(10, ct);
            Check(edits == 0, "Read-only peer changed drawing");
            await write.SendAsync(Encoding.UTF8.GetBytes(stroke).AsMemory(), WebSocketMessageType.Text, true, ct);
            var received = await drawing.Task.WaitAsync(ct);
            Check(received.color == 2 && received.points[1][0] == 0.4 && edits == 1, "Collaborator stroke");
        }
        finally { board.Stop(); await serve.WaitAsync(ct); }
        while (board.Count > 0) await Task.Delay(10, ct);
        Check(new BoardServer((_, _) => { }, false).EditLink.Split('#')[1] != board.EditLink.Split('#')[1], "Invitation reused");
        Console.WriteLine("PASS · board page, simultaneous viewer and editor, frames, role enforcement, pen and disconnect");
    }

    static async Task RejectionAsync(HttpListener listener, Uri uri, CancellationToken ct)
    {
        // Never send credentials. The loopback listener plays both the upgrade
        // and the established connection paths, including one transient outage.
        foreach (int status in new[] { 302, 401, 403, 1008 })
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int rejections = 0, retries = 0;
            await using var session = new StsSession(uri, new PipelineSettings().ToConfigMessage)
            {
                AccessRejected = _ => Interlocked.Increment(ref rejections)
            };
            session.StateChanged += state =>
            {
                if (state == ConnectionState.Reconnecting) Interlocked.Increment(ref retries);
                if (state == ConnectionState.Stopped) stopped.TrySetResult();
            };
            session.Start();
            if (status == 403)
            {
                var unavailable = await listener.GetContextAsync().WaitAsync(ct);
                unavailable.Response.StatusCode = 503;
                unavailable.Response.Close();
            }
            var attempt = await listener.GetContextAsync().WaitAsync(ct);
            if (status == 1008)
            {
                using var socket = (await attempt.AcceptWebSocketAsync(null).WaitAsync(ct)).WebSocket;
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "sign-in required", ct);
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
            }
            else
            {
                attempt.Response.StatusCode = status;
                if (status == 302) attempt.Response.RedirectLocation = "https://login.cloudflareaccess.com/";
                attempt.Response.Close();
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
            }
            Check(rejections == 1 && retries == (status == 403 ? 1 : 0), $"Retry policy for {status}: {rejections}/{retries}");
        }
        Console.WriteLine("PASS · no retry after 302/401/403/1008, transient 503 reconnects (loopback)");
    }

    static async Task ServerAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        await RejectionAsync(server, new ServerApi($"http://127.0.0.1:{port}").WebSocketUri, ct);
        var settings = new PipelineSettings { SourceLang = "ko" };
        await using var session = new StsSession(new ServerApi($"http://127.0.0.1:{port}").WebSocketUri, settings.ToConfigMessage);
        session.Log += Console.WriteLine;
        Console.WriteLine("WebSocket mock: " + new ServerApi($"http://127.0.0.1:{port}").WebSocketUri);
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AudioReceived += (meta, bytes) => received.TrySetResult(meta?.Int("chunk_index") == 1 && bytes.SequenceEqual(new byte[] { 7, 8 }));
        session.Start();
        var ctx = await server.GetContextAsync().WaitAsync(ct);
        using var socket = (await ctx.AcceptWebSocketAsync(null).WaitAsync(ct)).WebSocket;
        Task Send(string msg) => socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(msg)), WebSocketMessageType.Text, true, ct);
        var buf = new byte[8192];
        await Send("""{"type":"ready","session_id":"mock"}""");
        var config = await socket.ReceiveAsync(new ArraySegment<byte>(buf), ct);
        Check(JsonNode.DeepEquals(JsonNode.Parse(buf.AsSpan(0, config.Count)), settings.ToConfigMessage()), "Server config");
        Check(session.TrySendAudio(new byte[3200]), "WebSocket queue");
        var pcm = await socket.ReceiveAsync(new ArraySegment<byte>(buf), ct);
        Check(pcm.MessageType == WebSocketMessageType.Binary && pcm.Count == 3200, "WebSocket audio");
        await Send("""{"type":"audio_meta","chunk_index":1}""");
        await socket.SendAsync(new ArraySegment<byte>(new byte[] { 7, 8 }), WebSocketMessageType.Binary, true, ct);
        Check(await received.Task.WaitAsync(ct), "Audio metadata pairing");
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
        Console.WriteLine("PASS · local WebSocket ready, config, audio frame, audio_meta");
    }

    public static async Task LanguagesAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = timeout.Token;
        await using var host = new LocalEngineHost();
        await host.EnsureStartedAsync(new PipelineSettings().MaxChunkMs, ct);
        const string phrase = "Our meeting starts tomorrow morning.";
        Check(CaptionLanguage.ByCode.Count == 102, "Incomplete caption catalog");
        var clock = Stopwatch.StartNew();
        var outcomes = new List<string>();
        var extra = CaptionLanguage.All.Where(x => CaptionLanguage.Extra(x.Code)).ToArray();
        foreach (var pair in extra.Chunk(2))
        {
            var elapsed = clock.ElapsedMilliseconds;
            var result = await Task.WhenAll(pair.Select((lang, lane) => host.TranslateCaptionAsync(phrase, lang, lane, ct)));
            for (int i = 0; i < result.Length; i++)
            {
                Console.WriteLine($"{pair[i].Code}\t{clock.ElapsedMilliseconds - elapsed} ms\t{result[i]}");
                Check(!string.IsNullOrWhiteSpace(result[i]), "Empty translation for " + pair[i].Code);
                outcomes.Add(result[i]);
            }
        }
        Check(outcomes.Distinct().Count() > 75, "Translation diversity");
        Console.WriteLine($"PASS · {extra.Length} additional language responses in {clock.Elapsed.TotalSeconds:F1}s");
    }

    public static async Task DialogueAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        await using var host = new LocalEngineHost();
        await host.EnsureStartedAsync(new PipelineSettings().MaxChunkMs, ct);
        var mic = new PipelineSettings { SourceLang = "ko", InputKind = InputKind.CaptureDevice };
        var speaker = new PipelineSettings { SourceLang = "en", InputKind = InputKind.SystemExceptSelf };
        await using var outbound = new LocalSession(host, () => mic);
        await using var inbound = new LocalSession(host, () => speaker);
        Directory.CreateDirectory(".build");
        Directory.CreateDirectory("dist");
        using var recording = new WaveFileWriter("dist/Dialogue.wav", new WaveFormat(16000, 16, 1));
        using var events = TextWriter.Synchronized(new StreamWriter(".build/dialogue.jsonl", false, new UTF8Encoding(false)));
        int translations = 0, outputs = 0;
        async Task Prepare(LocalSession session, int id)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.StateChanged += state => { if (state == ConnectionState.Ready) ready.TrySetResult(); };
            session.MessageReceived += e =>
            {
                if (e.Str("type") is not ("transcript" or "translation")) return;
                events.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "event", id, value = e }));
                Console.WriteLine($"  {e.Str("type")} · {e.Str("text")}");
                if (e.Str("type") == "translation") Interlocked.Increment(ref translations);
            };
            session.AudioReceived += (_, bytes) => { if (bytes.Length > 100) Interlocked.Increment(ref outputs); };
            session.Start();
            await ready.Task.WaitAsync(ct);
        }
        await Prepare(outbound, 0);
        await Prepare(inbound, 1);
        string[] turns = [
            "신제품 출시 일정을 정해 봅시다. 이번 주에 출시할 수 있나요?",
            "We need more time because we found a problem with the payment system.",
            "그럼 출시를 다음 주 월요일로 미루는 게 어떨까요?",
            "I agree. We will launch next Monday.",
            "제가 금요일까지 결제 오류를 수정하겠습니다.",
            "I will send the test results on Friday. What about the advertising budget?",
            "광고 예산은 아직 결정하지 않았습니다. 다음 회의에서 논의합시다.",
            "Agreed. We will discuss the budget at our next meeting.",
            "행사장 벽은 높이가 몇 피트인가요?",
            "The wall is six feet tall and ten feet wide.",
            "배송비는 얼마나 드나요?",
            "Shipping costs fifty dollars. The box weighs ten pounds."
        ];
        for (int i = 0; i < turns.Length; i++)
        {
            bool ko = i % 2 == 0;
            Console.WriteLine($"{i + 1} · {turns[i]}");
            var session = ko ? outbound : inbound;
            var audio = host.Synthesize(turns[i], ko ? "ko" : "en", ko ? "F1" : "M1").Wav;
            var samples = Mp3Decoder.DecodeMono(audio, 16000).Select(v => (short)Math.Clamp(v * 32767, -32768, 32767)).ToArray();
            int previous = translations, played = outputs;
            var pcm = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
            recording.Write(pcm, 0, pcm.Length);
            recording.Write(new byte[17600], 0, 17600);
            foreach (var frame in pcm.Chunk(3200)) session.TrySendAudio(frame);
            Check(await session.FlushAsync(TimeSpan.FromSeconds(40)), "Dialogue timeout");
            Check(translations > previous && outputs > played, $"Turn {i + 1} did not produce speech");
        }
        Console.WriteLine($"PASS · {turns.Length} turns, {translations} translations, {outputs} synthesized clauses");
    }

    public static async Task LocalAsync(bool install)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var ct = timeout.Token;
        await using var host = new LocalEngineHost();
        host.Log += Console.WriteLine;
        if (install) await LocalEngineInstaller.InstallAsync(host.Settings, new Progress(), ct);
        var clock = Stopwatch.StartNew();
        await host.EnsureStartedAsync(new PipelineSettings().MaxChunkMs, ct);
        Console.WriteLine($"Ready · {clock.Elapsed.TotalSeconds:F1} s");
        foreach (var (lang, phrase, target) in new[]
        {
            ("en", "The meeting starts at nine tomorrow morning.", "ko"),
            ("ko", "오늘 날씨가 아주 좋습니다.", "en"),
        })
        {
            var audio = host.Synthesize(phrase, lang, "F1").Wav;
            var floats = Mp3Decoder.DecodeMono(audio, 16000);
            var input = floats.Select(f => (short)Math.Clamp(f * 32767, -32768, 32767)).ToArray();
            var stt = await host.TranscribeAsync(input, lang, ct);
            Check(stt.Language == lang && !string.IsNullOrWhiteSpace(stt.Text), "Transcript");
            var translation = await host.TranslateAsync(stt.Text, target, _ => { }, ct);
            Check(!string.IsNullOrWhiteSpace(translation), "Empty translation");
            var speech = host.Synthesize(translation, target, "M1");
            Check(speech.DurationMs > 100, "Missing speech");
            Console.WriteLine($"{lang} {stt.Device} · {stt.Text} → {translation} · {speech.DurationMs} ms");
            if (lang == "en") await AppCaptionsAsync(host, audio, ct);
        }
        await FeedbackAsync(host, ct);
        host.BeginConversation();
        await host.TranslateAsync("The meetings? It's nine tomorrow morning.", "ko", _ => { }, ct);
        var followUp = await host.TranslateAsync("The meetings?", "ko", _ => { }, ct);
        Check(followUp.Contains("회의") && !followUp.Any(char.IsDigit) && !followUp.Contains("아홉") &&
              !followUp.Contains("내일") && !followUp.Contains("아침"), "Previous time leaked into a short question");
        Console.WriteLine($"PASS · short question without the previous time · {followUp}");
    }

    // Use synthetic samples in the app capture format. Never start ScreenCaptureKit in a smoke test.
    static async Task AppCaptionsAsync(LocalEngineHost host, byte[] wav, CancellationToken ct)
    {
        host.BeginConversation();
        var settings = new PipelineSettings {
            SourceLang = "en", InputKind = InputKind.AppAudio, ProcessName = "example.player", TtsPlayback = TtsPlayback.Off
        };
        using var source = await CaptureSourceFactory.CreateAsync(settings);
        Check(source.Description == settings.ProcessName && source.WaveFormat.SampleRate == 48000 &&
              source.WaveFormat.Channels == 1 && source.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat, "App audio format");
        await using var session = new LocalSession(host, () => settings);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string caption = "";
        int spoken = 0;
        session.StateChanged += state => { if (state == ConnectionState.Ready) ready.TrySetResult(); };
        session.MessageReceived += e =>
        {
            if (e.Str("type") == "translation" && e.Str("target_lang") == "ko") caption += " " + e.Str("text");
        };
        session.AudioReceived += (_, _) => Interlocked.Increment(ref spoken);
        session.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var framer = new Pcm16kFramer(source.WaveFormat);
        framer.FrameReady += (bytes, _) => Check(session.TrySendAudio(bytes), "App audio session not ready");
        var samples = Mp3Decoder.DecodeMono(wav, source.WaveFormat.SampleRate);
        var pcm = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        foreach (var block in pcm.Chunk(960 * sizeof(float))) framer.Write(block, 0, block.Length);
        var silence = new byte[source.WaveFormat.AverageBytesPerSecond / 4];
        framer.Write(silence, 0, silence.Length);
        Check(await session.FlushAsync(TimeSpan.FromSeconds(30)), "App captions timeout");
        Check(caption.Any(c => c is >= '가' and <= '힣') && spoken == 0, "App captions only");
        Console.WriteLine($"PASS · synthetic 48 kHz app audio → Korean captions, no playback · {caption.Trim()}");
    }

    static async Task FeedbackAsync(LocalEngineHost host, CancellationToken ct)
    {
        var settings = new PipelineSettings { SourceLang = "ko", InputKind = InputKind.CaptureDevice };
        await using var session = new LocalSession(host, () => settings);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int filtered = 0, spoken = 0, translated = 0;
        session.StateChanged += state => { if (state == ConnectionState.Ready) ready.TrySetResult(); };
        session.MessageReceived += e =>
        {
            if (e.Str("reason") == "target_language") filtered++;
            if (e.Str("type") == "translation") translated++;
        };
        session.AudioReceived += (_, _) => spoken++;
        session.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        foreach (var phrase in new[] { "The weather over there.", "Bigger.", "The weather over there." })
        {
            var wav = host.Synthesize(phrase, "en", "M1").Wav;
            var mono = Mp3Decoder.DecodeMono(wav, 16000);
            var samples = mono.Select(f => (short)Math.Clamp(f * 32767, -32768, 32767)).ToArray();
            var bytes = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
            foreach (var frame in bytes.Chunk(3200)) session.TrySendAudio(frame);
            session.TrySendAudio(new byte[32000]);
        }
        Check(await session.FlushAsync(TimeSpan.FromSeconds(30)), "Feedback flush");
        Console.WriteLine($"Korean mic · filtered {filtered}, translated {translated}, spoken {spoken}");
        Check(filtered >= 2 && translated == 0 && spoken == 0, "English feedback regression");

        var spokenPhrase = host.Synthesize("내일 아침에 회의를 시작합니다.", "ko", "F1").Wav;
        var utterance = Mp3Decoder.DecodeMono(spokenPhrase, 16000).Select(v => (short)Math.Clamp(v * 32767, -32768, 32767)).ToArray();
        foreach (var frame in MemoryMarshal.AsBytes(utterance.AsSpan()).ToArray().Chunk(3200)) session.TrySendAudio(frame);
        Check(await session.FlushAsync(TimeSpan.FromSeconds(30)), "One phrase timeout");
        Check(translated == 1 && spoken > 0, "Missing Korean phrase");
        Console.WriteLine($"PASS · Korean phrase · translated {translated}, spoken {spoken}");
    }
}
