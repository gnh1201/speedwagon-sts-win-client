import Foundation

@MainActor enum EngineChecks {
    private static var commands: [[String: Any]] = []

    static func run(_ initial: Initial) throws {
        var saved = initial
        saved.settings.engineMode = "unexpected"
        saved.settings.serverUrl = "https://speedwagon-sts.catswords.net"
        commands.removeAll()
        let client = Client(saved) { raw in
            let data = Data(String(cString: raw).utf8)
            let packet = try! JSONSerialization.jsonObject(with: data) as! [String: Any]
            MainActor.assumeIsolated { EngineChecks.commands.append(packet) }
        }
        func receive(_ kind: String, id: Int = -1) throws {
            let fields: [String: Any] = ["kind":kind, "id":id, "value":"Test"]
            client.receive(try JSONSerialization.data(withJSONObject: fields))
        }
        guard client.local, client.settings.engineMode == "local", !client.settings.usesAccess else { exit(1) }
        for command in ["account", "login", "service", "logout", "health"] { client.send(command) }
        try receive("accessRequired")
        guard commands.isEmpty, client.jobs.isEmpty, client.lastError == nil else { exit(1) }

        client.settings.engineMode = "server"
        client.settings.serverUrl = "http://127.0.0.1:8000"
        client.send("account")
        guard commands.isEmpty && !client.settings.usesAccess else { exit(1) }
        client.settings.serverUrl = saved.settings.serverUrl
        guard client.settings.usesAccess else { exit(1) }
        client.toggleAll()
        guard commands.count == 1, commands.first?["action"] as? String == "startAll",
              client.sessions.count == saved.settings.pipelines.count else { exit(1) }
        for id in saved.settings.pipelines.indices { try receive("stopped", id: id) }
        try receive("accessRequired")
        guard client.accessRequired && client.lastError != nil && !client.engineLocked else { exit(1) }
        client.switchToLocal()
        guard client.local, !client.accessRequired, client.lastError == nil, client.sessions.isEmpty,
              client.settings.serverUrl == saved.settings.serverUrl, client.reports.isEmpty else { exit(1) }
        client.toggleAll()
        let snapshot = commands.last?["settings"] as? [String: Any]
        guard commands.count == 2 && snapshot?["engineMode"] as? String == "local" else { exit(1) }
        for id in saved.settings.pipelines.indices { try receive("stopped", id: id) }
        print("PASS · no automatic account request, one start command, return to local without opening inputs")
    }
}
