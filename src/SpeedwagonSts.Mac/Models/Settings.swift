import Foundation

struct ClientConfiguration: Codable, Equatable {
    var settingsVersion: Int
    var serverUrl, uiLanguage, engineMode: String
    var local: LocalOptions
    var pipelines: [Direction]

    var usesAccess: Bool {
        guard engineMode == "server",
              let url = URL(string: serverUrl.trimmingCharacters(in: .whitespacesAndNewlines)),
              url.scheme?.lowercased() == "https", url.user == nil, url.password == nil else { return false }
        return url.host?.lowercased() == "speedwagon-sts.catswords.net"
    }
}

struct LocalOptions: Codable, Equatable {
    var sttModel, ttsModel, sttHintKo: String
    var ttsSteps, threads: Int
    var ttsSpeed, ttsSpeedEn, ttsMaxSpeed: Double
    var sttGpu: Bool
}

struct Direction: Codable, Equatable {
    var name, inputKind, sourceLang: String
    var inputDeviceId, processName, outputDeviceId, monitorDeviceId: String?
    var outputVolume, monitorVolume: Int
    var enVoice, koVoice, localEnVoice, localKoVoice: String
    var vadThreshold: Double
    var vadSilenceMs, maxChunkMs, maxPlaybackLagSec: Int
    var halfDuplex, preventSpeakerEcho, diagnostics: Bool
    var ttsPlayback: String
}

struct Voice: Codable, Identifiable {
    let id, name: String
}

struct Installation: Codable {
    let bytes: Int64
    let count: Int
    var size: String { ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file) }
}

struct CaptionLanguage: Decodable, Identifiable {
    let code, name: String
    var tag: String? = nil
    var id: String { code }

    func title(korean: Bool) -> String {
        guard korean else { return name }
        let variants = ["zh": "중국어 간체", "zh-TR": "중국어 번체", "kk": "카자흐어 아랍 문자",
                        "kk-Cyrl": "카자흐어 키릴 문자", "mn": "몽골어 전통 문자", "mn-Cyrl": "몽골어 키릴 문자",
                        "tl": "필리핀어", "yue": "광둥어"]
        return variants[code] ?? Locale(identifier: "ko").localizedString(forLanguageCode: code) ?? name
    }
}

struct Initial: Decodable {
    var settings: ClientConfiguration
    let korean: Bool
    let voices: [String: [Voice]]
    let installation: Installation
    let root: String
    var languages: [CaptionLanguage]? = nil
}

struct Session {
    var state = "Connecting"
    var epoch = UUID()
    var remote = false
    var folder: String?
    var level: Double = 0
    var muted = false
    var backlog = 0
    var stopping = false
}

struct Line: Identifiable {
    let id = UUID()
    let time = Date()
    let epoch: UUID
    let index: Int
    var direction: Int
    let name: String
    let folder: String?
    let microphone: Bool
    var conversation: UUID?
    var quantities = [CaptionQuantity]()
    var captionGrant: String?
    var targets = [String]()
    var subtitles = [String: String]()
    var guestID: String?
    var guestTarget: String?
    var recognized = false
    var finalized = false
    var warning = ""
    var language = ""
    var source = ""
    var text = ""
    var status = ""
    var skipped = false
    var summary: String { (skipped ? "⏭ " : "") + status }
}
