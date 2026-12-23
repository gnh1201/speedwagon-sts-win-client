import AppKit
import Observation

public typealias SendCommand = @convention(c) (UnsafePointer<CChar>) -> Void

@MainActor @Observable final class Client {
    let korean: Bool
    let root: URL
    var settings: ClientConfiguration
    var voices: [String: [Voice]]
    var installation: Installation
    var sessions: [Int: Session] = [:]
    var singleID: Int?
    var replaying: UUID?
    var history: [Line] = []
    var conversation: ConversationSpan?
    let languages: [CaptionLanguage]
    var selectedLanguages = Set<String>()
    var reports = [MeetingReport]()
    var logs: [String] = []
    var jobs: Set<String> = []
    var progress = 0.0
    var progressLabel = ""
    var account = ""
    var health = ""
    private(set) var accessRequired = false
    var lastError: String? {
        didSet {
            accessRequired = false
            if lastError != nil { fairyReaction.show(.teary) }
        }
    }
    var inputs = [Device]()
    var outputs = [Device]()
    var apps = [String: String]()
    var selection: Int? = -1
    var follow = true
    let converter = Converter()
    let fairyReaction = FairyReaction()
    let links: BoardLinks
    private let callback: SendCommand

    init(_ initial: Initial, frame: @escaping SendFrame = { _, _ in }, _ callback: @escaping SendCommand) {
        links = BoardLinks(frame)
        languages = initial.languages ?? []
        self.callback = callback
        var saved = initial.settings
        if saved.engineMode != "server" { saved.engineMode = "local" }
        settings = saved
        korean = initial.korean
        voices = initial.voices
        installation = initial.installation
        root = URL(fileURLWithPath: initial.root)
        refresh()
    }

    var local: Bool { settings.engineMode != "server" }
    var needsModels: Bool { local && installation.count > 0 }
    var locked: Bool { !sessions.isEmpty || !jobs.isEmpty }
    var selected: Int { selection ?? -1 }
    func t(_ ko: String, _ en: String) -> String { korean ? ko : en }

    func refresh() {
        inputs = devices(input: true)
        outputs = devices(input: false)
        apps = [:]
        for app in NSWorkspace.shared.runningApplications where app.activationPolicy == .regular {
            if let id = app.bundleIdentifier, id != Bundle.main.bundleIdentifier {
                apps[id] = app.localizedName ?? id
            }
        }
    }

    func send(_ action: String, _ id: Int = -1, _ fields: [String: Any] = [:]) {
        if action == "health" && local { return }
        if ["account", "login", "service", "logout"].contains(action) && !settings.usesAccess { return }
        var message = fields
        message["action"] = action
        message["id"] = id
        do {
            if ["save", "start", "startAll", "single", "install", "preview", "health", "offerCaptions"].contains(action) {
                message["settings"] = try JSONSerialization.jsonObject(with: JSONEncoder().encode(settings))
            }
            let data = try JSONSerialization.data(withJSONObject: message)
            if ["install", "login", "health", "preview", "replay"].contains(action) { jobs.insert(action) }
            String(decoding: data, as: UTF8.self).withCString(callback)
        } catch { lastError = error.localizedDescription }
    }

    var fairyLabel: String {
        guard let id = singleID, let session = sessions[id] else { return t("한 문장 통역", "One phrase") }
        if session.state == "Finishing" { return t("통역 중", "Interpreting") }
        if session.state == "Ready" { return t("듣는 중 · 입력 마치기", "Listening · Finish") }
        return t("준비 중 · 취소", "Starting · Cancel")
    }

    func fairyAction() {
        if let id = singleID {
            if sessions[id]?.state == "Ready" { send("finish", id) }
            else if sessions[id]?.state != "Finishing" { stop(id) }
            return
        }
        let candidates = settings.pipelines.indices.filter { settings.pipelines[$0].inputKind == "CaptureDevice" }
        guard let id = candidates.contains(selected) ? selected : candidates.first else {
            lastError = t("마이크 입력 방향을 추가하세요.", "Add a microphone direction first.")
            return
        }
        guard !locked && !needsModels else { return }
        selection = -1
        singleID = id
        fairyReaction.show(.focused)
        sessions[id] = Session()
        send("single", id)
    }

    func replay(_ line: Line) {
        if replaying != nil { send("cancel", -1, ["job": "replay"]); return }
        replaying = line.id
        let monitor = settings.pipelines.indices.contains(line.direction) ? settings.pipelines[line.direction].monitorDeviceId : nil
        send("replay", -1, ["text": line.text, "language": line.language.hasSuffix("ko") ? "ko" : "en", "monitor": monitor ?? ""])
    }

    func switchToLocal() {
        guard !engineLocked else { return }
        settings.engineMode = "local"
        health = ""
        account = ""
        lastError = nil
    }

    private func prepareStart(_ ids: [Int]) {
        fairyReaction.show(.focused)
        if conversation == nil { conversation = ConversationSpan() }
        for id in ids { sessions[id] = Session() }
    }

    func start(_ id: Int) {
        guard sessions[id] == nil else { return }
        prepareStart([id])
        send("start", id)
    }

    func stop(_ id: Int) {
        sessions[id]?.stopping = true
        send("stop", id)
    }

    func toggleAll() {
        if sessions.isEmpty {
            selection = -1
            prepareStart(Array(settings.pipelines.indices))
            send("startAll")
        } else {
            for id in Array(sessions.keys) { stop(id) }
        }
    }

    func addDirection() {
        var copy = settings.pipelines[0]
        copy.name = t("통역 ", "Direction ") + String(settings.pipelines.count + 1)
        copy.diagnostics = false
        settings.pipelines.append(copy)
        selection = settings.pipelines.count - 1
    }

    func removeDirection(_ id: Int) {
        selection = -1
        // Keep historical rows in the combined transcript even after deleting a direction.
        for i in history.indices where history[i].direction >= id {
            history[i].direction = history[i].direction == id ? -2 : history[i].direction - 1
        }
        settings.pipelines.remove(at: id)
    }

    func receive(_ data: Data) {
        guard let msg = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let kind = msg["kind"] as? String, let id = msg["id"] as? Int else { return }
        let value = msg["value"]
        let fields = value as? [String: Any] ?? [:]
        let text = value as? String ?? ""
        func decode<T: Decodable>(_ type: T.Type) -> T? {
            guard let bytes = try? JSONSerialization.data(withJSONObject: fields) else { return nil }
            return try? JSONDecoder().decode(type, from: bytes)
        }
        switch kind {
        case "board":
            guard let room = links.room, fields["room"] as? String == room else { return }
            links.receive(fields)
            if fields["type"] as? String == "reply", let data = fields["data"] as? [String: Any] { receiveReply(data) }
            if fields["type"] as? String == "ended" { finishIfIdle() }
        case "caption": receiveCaption(fields)
        case "networks": links.addresses = value as? [String] ?? []
        case "installation":
            if let status = decode(Installation.self) { installation = status }
        case "progress":
            let done = fields["done"] as? Double ?? 0, total = fields["total"] as? Double ?? 1
            let index = fields["index"] as? Int ?? 1, count = fields["count"] as? Int ?? 1
            progress = min(1, done / max(total, 1))
            progressLabel = "\(index)/\(count) · " + (fields["component"] as? String ?? "")
        case "finished":
            jobs.remove(text)
            if text == "replay" { replaying = nil }
            if text == "install" { progress = 0; progressLabel = "" }
        case "started":
            sessions[id]?.remote = fields["remote"] as? Bool ?? false
            sessions[id]?.folder = fields["folder"] as? String
        case "state": sessions[id]?.state = text
        case "stopped":
            guard sessions.removeValue(forKey: id) != nil else { return }
            let phrase = singleID == id
            if phrase { singleID = nil }
            if sessions.isEmpty, !phrase, links.grant != nil { offerCaptions(false) }
            finishIfIdle()
        case "level":
            sessions[id]?.level = fields["level"] as? Double ?? 0
            sessions[id]?.muted = fields["muted"] as? Bool ?? false
            sessions[id]?.backlog = fields["backlog"] as? Int ?? 0
        case "account": if settings.usesAccess { account = text }
        case "accessRequired":
            guard !local else { return }
            log(text)
            lastError = text
            accessRequired = settings.usesAccess
        case "voices": voices = decode([String: [Voice]].self) ?? voices
        case "health": if !local { health = text }
        case "log": log(text)
        case "error": log(text); lastError = text
        case "event": event(id, fields)
        default: break
        }
    }

    private func log(_ message: String) {
        logs.append(message)
        if logs.count > 400 { logs.removeFirst(100) }
    }

    private func event(_ id: Int, _ fields: [String: Any]) {
        guard let type = fields["type"] as? String, let session = sessions[id] else { return }
        if type == "ready" { sessions[id]?.epoch = UUID(); return }
        if type == "error" && fields["chunk_index"] == nil {
            lastError = fields["message"] as? String
            return
        }
        guard let index = fields["chunk_index"] as? Int else { return }
        let existing = history.lastIndex { $0.epoch == session.epoch && $0.index == index }
        if existing == nil {
            guard type != "playback_skipped" else { return }
            if history.count >= 50000 { history.removeFirst(1000) }
            history.append(Line(epoch: session.epoch, index: index, direction: id,
                                name: settings.pipelines[id].name, folder: session.folder,
                                microphone: settings.pipelines[id].inputKind == "CaptureDevice",
                                conversation: conversation?.id))
        }
        let i = existing ?? (history.count - 1)
        var line = history[i]
        let text = fields["text"] as? String ?? ""
        switch type {
        case "transcript":
            line.recognized = !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            line.language = fields["language"] as? String ?? ""
            line.source = text.isEmpty ? fields["raw_text"] as? String ?? "" : text
            if line.source.isEmpty { history.remove(at: i); return }
            // Run once when the recognizer commits this utterance. Display only.
            // Never modify source text, translation, CSV, TTS or report input.
            line.quantities = line.recognized ? CaptionConversion.read(text) : []
            if line.recognized {
                fairyReaction.show(.focused)
                line.captionGrant = links.grant
                line.targets = extraLanguages(excluding: line.language)
            }
            if !line.recognized { line.status = t("인식 제외", "Filtered") }
        case "translation_delta": line.text += fields["delta"] as? String ?? ""
        case "translation":
            let from = fields["source_lang"] as? String ?? ""
            let to = fields["target_lang"] as? String ?? ""
            guard !line.finalized else { return }
            line.text = text
            line.finalized = true
            line.warning = numberWarning(line)
            line.language = from + " → " + to
            if line.recognized && !text.isEmpty {
                fairyReaction.show(.hearts)
                shareCaption(line, from: from, to: to)
            }
        case "same_language":
            line.targets.removeAll()
            line.status = t("같은 언어 · 통역 생략", "Same language")
        case "playback_skipped": line.skipped = true
        case "error":
            fairyReaction.show(.teary)
            if !line.finalized { line.targets.removeAll() }
            line.status = fields["message"] as? String ?? ""
        case "chunk_done":
            if let ms = fields["latency_ms"] as? [String: Any] {
                line.status = ["stt", "mt", "tts"].compactMap { key in
                    (ms[key] as? Int).map { "\(key.uppercased()) \($0) ms" }
                }.joined(separator: " · ")
            }
        default: break
        }
        history[i] = line
    }
}
