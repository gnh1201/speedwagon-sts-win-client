import SwiftUI

@MainActor func checkMeeting() async throws {
    // Exercise the real UI bridge with deterministic events. No device is opened.
    let mic = Direction(name: "Me", inputKind: "CaptureDevice", sourceLang: "ko",
                        outputVolume: 80, monitorVolume: 80, enVoice: "", koVoice: "", localEnVoice: "", localKoVoice: "",
                        vadThreshold: 0.5, vadSilenceMs: 500, maxChunkMs: 4000, maxPlaybackLagSec: 3,
                        halfDuplex: false, preventSpeakerEcho: true, diagnostics: false, ttsPlayback: "")
    var speakers = mic
    speakers.inputKind = "SystemExceptSelf"
    speakers.sourceLang = "en"
    let config = ClientConfiguration(settingsVersion: 1, serverUrl: "", uiLanguage: "ko", engineMode: "local",
        local: LocalOptions(sttModel: "", ttsModel: "", sttHintKo: "", ttsSteps: 1, threads: 1,
                            ttsSpeed: 1, ttsSpeedEn: 1, ttsMaxSpeed: 1, sttGpu: false), pipelines: [mic, speakers])
    let initial = Initial(settings: config, korean: true, voices: [:], installation: Installation(bytes: 0, count: 0), root: "/tmp")
    let client = Client(initial) { _ in }
    @MainActor func send(_ id: Int, _ text: String? = nil) {
        var message: [String: Any] = ["id": id, "kind": "stopped"]
        if let text {
            message["kind"] = "event"
            message["value"] = ["type": "transcript", "chunk_index": 1, "text": text, "raw_text": "filtered"]
        }
        client.receive(try! JSONSerialization.data(withJSONObject: message))
    }
    if CommandLine.arguments.contains("--test-dialogue") {
        let events = try String(contentsOfFile: ".build/dialogue.jsonl", encoding: .utf8)
        client.toggleAll()
        for packet in events.split(separator: "\n") { client.receive(Data(packet.utf8)) }
        let values = client.history.flatMap(\.quantities)
        for item in values {
            print("  ↳ " + (client.converter.caption(item, korean: true) ?? item.label))
        }
        guard values.contains(where: { $0.unit == "ft" && $0.amount == 6 }),
              values.contains(where: { $0.unit == "USD" && $0.amount == 50 }),
              values.contains(where: { $0.unit == "lb" && $0.amount == 10 }) else {
            print("FAIL · expected conversions after spoken dialogue")
            exit(1)
        }
        print("PASS · voice to captions to conversions")
        send(0)
        send(1)
        guard let report = client.reports.first else { exit(1) }
        while report.busy { try await Task.sleep(for: .milliseconds(150)) }
        guard !report.draft.isEmpty else { print(report.status); exit(1) }
        print(report.document.plainText)
        try report.document.pdf().write(to: URL(fileURLWithPath: "dist/DialogueReport.pdf"), options: .atomic)
        try Transcript.csv(report.input.rows, korean: true).write(to: URL(fileURLWithPath: "dist/Dialogue.csv"), options: .atomic)
        return
    }
    try await ConverterChecks.check()
    try EngineChecks.run(initial)
    try ConferenceChecks.check(initial)
    client.fairyAction()
    send(0, "한 문장")
    send(0)
    client.toggleAll()
    send(0, "")
    send(0)
    send(1)
    guard client.reports.isEmpty else { exit(1) }
    client.toggleAll()
    send(0, "금요일까지 준비합니다.")
    send(0)
    guard client.reports.isEmpty else { exit(1) }
    send(1, "We agreed.")
    send(1)
    send(1)
    guard client.reports.count == 1, client.reports.first?.input.rows.count == 2 else { exit(1) }
    client.reports.first?.cancel()
    client.start(1)
    send(1, "New meeting")
    send(1)
    guard client.reports.count == 2, client.reports.first?.input.rows.map(\.source) == ["New meeting"] else { exit(1) }
    client.reports.first?.cancel()
    print("PASS · report after last direction, no one-phrase or filtered reports, no duplicate or stale rows")

    var line = BoardStroke(color: .red, width: 4, eraser: false)
    let size = CGSize(width: 960, height: 540)
    line.append(CGPoint(x: 480, y: 270), in: size)
    line.append(CGPoint(x: 990, y: -21), in: size)
    var page = BoardDrawing()
    page.commit(line)
    page.clear()
    guard page.visible.isEmpty else { exit(1) }
    page.undo()
    guard page.visible.first?.points == [CGPoint(x: 0.5, y: 0.5), CGPoint(x: 1, y: 0)] else { exit(1) }
    page.redo()
    guard page.visible.isEmpty else { exit(1) }
    page.undo()
    page.commit(line)
    guard !page.canRedo, page.visible.count == 2 else { exit(1) }
    let canvas = Canvas { context, size in for item in page.visible { item.paint(&context, size: size) } }
    let render = ImageRenderer(content: canvas.frame(width: 1920, height: 1080))
    guard let cg = render.cgImage, cg.width == 1920, cg.height == 1080,
          let bytes = NSBitmapImageRep(cgImage: cg).representation(using: .png, properties: [:]), !bytes.isEmpty else { exit(1) }
    let links = BoardLinks { _, length in if length <= 0 { exit(1) } }
    links.room = "test"
    var edits = 0
    let listener = links.incoming.sink { stroke in
        if stroke.points.count == 2 && stroke.width == 5 { edits += 1 }
    }
    let data: [String: Any] = ["color": 3, "width": 5, "points": [[0, 0.2], [0.6, 1]]]
    let decoded = try JSONSerialization.jsonObject(with: JSONSerialization.data(withJSONObject: data))
    links.receive(["room": "test", "type": "stroke", "data": decoded])
    links.receive(["room": "test", "type": "peers", "data": 2])
    guard links.publish(cg) else { print("FAIL · JPEG publication"); exit(1) }
    links.reset()
    links.receive(["room": "test", "type": "stroke", "data": decoded])
    guard edits == 1, links.peers == 0 else { exit(1) }
    listener.cancel()
    print("PASS · receiving a guest stroke, ignoring expired rooms, board JPEG encoding")
    print("PASS · board scaling, clamping, clear, undo, redo, PNG · \(cg.width) × \(cg.height)")
    try await BoardUpdates.check(initial)
    try await FairyChecks.check(initial)
}

do { try await checkMeeting() }
catch { print(error); exit(1) }
