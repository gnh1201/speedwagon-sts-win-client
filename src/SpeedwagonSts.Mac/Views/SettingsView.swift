import SwiftUI

struct InstallButton: View {
    var model: Client
    private var t: (String, String) -> String { model.t }
    var body: some View {
        if model.jobs.contains("install") {
            VStack {
                Text(model.progressLabel).font(.caption).lineLimit(1).truncationMode(.middle)
                ProgressView(value: model.progress)
                Button(t("취소", "Cancel")) { model.send("cancel", -1, ["job": "install"]) }
            }.frame(maxWidth: 320)
        } else if model.installation.count > 0 {
            Button(t("다운로드", "Download") + " · " + model.installation.size) { model.send("install") }
                .buttonStyle(.borderedProminent).disabled(model.engineLocked)
        } else {
            Label(t("설치 완료", "Installed"), systemImage: "checkmark.circle.fill").foregroundStyle(.green)
        }
    }
}

struct SettingsView: View {
    @Bindable var model: Client
    @State private var clientID = ""
    @State private var secret = ""
    @AppStorage("fairyMotionEnabled") private var animateFairy = true
    private var t: (String, String) -> String { model.t }
    var body: some View {
        Form {
            Section {
                Picker(t("통역 엔진", "Engine"), selection: $model.settings.engineMode) {
                    Text(t("로컬", "On device")).tag("local")
                    Text(t("서버", "Server")).tag("server")
                }.pickerStyle(.segmented).disabled(model.engineLocked)
                Picker(t("표시 언어 (재시작 후 적용)", "Display language (restart)"), selection: $model.settings.uiLanguage) {
                    Text(t("시스템 설정", "System")).tag("")
                    Text("한국어").tag("ko")
                    Text("English").tag("en")
                }
                if Finish.customFairy == nil {
                    Toggle(t("요정 애니메이션", "Animate fairy"), isOn: $animateFairy)
                }
            }
            if model.local {
                LocalSettings(model: model, options: $model.settings.local)
            } else {
                server
                if model.settings.usesAccess { accessSettings }
            }
            if let error = model.lastError {
                Text(error).foregroundStyle(.red).textSelection(.enabled)
            }
            Button(t("데이터 폴더 열기", "Open data folder")) {
                do {
                    try FileManager.default.createDirectory(at: model.root, withIntermediateDirectories: true)
                    NSWorkspace.shared.open(model.root)
                } catch { model.lastError = error.localizedDescription }
            }
        }
        .onChange(of: model.settings.serverUrl) {
            model.account = ""
            model.health = ""
            clientID = ""
            secret = ""
        }
        .onChange(of: model.local) {
            if model.local {
                model.account = ""
                model.health = ""
                clientID = ""
                secret = ""
            }
        }
        .formStyle(.grouped).scrollContentBackground(.hidden).padding(8)
        .frame(width: 535, height: 640).background(CaseSurface(radius: 22))
        .tint(Finish.teal).preferredColorScheme(.light)
    }

    @ViewBuilder var server: some View {
        Section {
            Text(t("서버 통역을 시작하면 음성이 아래 서버로 전송됩니다. 이 Mac에서만 통역하려면 로컬을 선택하세요.",
                   "Server mode sends audio to the server below when interpreting. Choose On device to interpret on this Mac."))
                .font(.callout).foregroundStyle(.secondary)
            TextField(t("서버 주소", "Server URL"), text: $model.settings.serverUrl).disabled(model.engineLocked)
            Button(t("서버 및 음성 목록 확인", "Check server and voices")) { model.send("health") }.disabled(!model.jobs.isEmpty)
            if !model.health.isEmpty { Text(model.health).font(.caption).textSelection(.enabled) }
        }
    }

    private var accessSettings: some View {
        Section("Cloudflare Access") {
            if !model.account.isEmpty { Text(model.account) }
            if model.jobs.contains("login") {
                Text(model.logs.last ?? "")
                Button(t("로그인 취소", "Cancel login")) { model.send("cancel", -1, ["job": "login"]) }
            } else {
                HStack {
                    Button(t("로그인 상태 확인", "Check sign-in")) { model.send("account") }
                    Button(t("브라우저로 로그인", "Sign in with browser")) { model.send("login") }
                    Button(t("로그아웃 및 토큰 삭제", "Sign out & remove tokens")) { model.send("logout") }
                }.disabled(model.engineLocked)
            }
            DisclosureGroup(t("서비스 토큰", "Service token")) {
                TextField("Client ID", text: $clientID)
                SecureField("Client Secret", text: $secret)
                Button(t("키체인에 저장", "Save to Keychain")) {
                    model.send("service", -1, ["clientId": clientID, "secret": secret])
                    secret = ""
                }.disabled(clientID.isEmpty || secret.isEmpty || model.engineLocked)
            }
            Text(t("인증 정보는 speedwagon-sts.catswords.net에만 전송합니다.",
                   "Credentials are sent only to speedwagon-sts.catswords.net.")).font(.caption).foregroundStyle(.secondary)
        }
    }
}

private struct LocalSettings: View {
    var model: Client
    @Binding var options: LocalOptions
    private var t: (String, String) -> String { model.t }
    var body: some View {
        Section(t("로컬 모델", "Local models")) {
            Picker(t("음성 인식", "Recognition"), selection: $options.sttModel) {
                Text("Cohere 2B (KO) / Nano (EN)").tag("ko-cohere")
                Text("Whisper turbo (KO) / small (EN)").tag("ko-turbo")
                Text("Whisper turbo").tag("turbo")
                Text("Whisper small").tag("small")
            }
            Picker(t("음성 합성", "Voice synthesis"), selection: $options.ttsModel) {
                Text("Supertonic 2").tag("supertonic-2")
                Text("Supertonic 3").tag("supertonic-3")
            }
            Toggle(t("인식 및 번역에 Metal 사용", "Use Metal for recognition and translation"), isOn: $options.sttGpu)
            Stepper(t("CPU 스레드", "CPU threads") + "  \(options.threads)", value: $options.threads, in: 1...16)
        }.disabled(model.engineLocked)
        Section {
            HStack {
                Text("Hy-MT3 1.8B · Q4_K_M").foregroundStyle(.secondary)
                Spacer()
                InstallButton(model: model)
            }
        }
        Section(t("통역 조정", "Interpretation")) {
            TextField(t("한국어 용어 (쉼표로 구분)", "Korean terms (comma separated)"), text: $options.sttHintKo)
            speed("KO", $options.ttsSpeed, 0.7...1.3)
            speed("EN", $options.ttsSpeedEn, 0.7...1.3)
            speed(t("최대 속도", "Maximum speed"), $options.ttsMaxSpeed, 1...2)
            Stepper(t("합성 단계", "Synthesis steps") + "  \(options.ttsSteps)", value: $options.ttsSteps, in: 1...12)
        }
    }

    private func speed(_ name: String, _ value: Binding<Double>, _ range: ClosedRange<Double>) -> some View {
        HStack {
            Text(name)
            Spacer()
            Slider(value: value, in: range, step: 0.05).frame(width: 200)
            Text(String(format: "%.2f×", value.wrappedValue)).monospacedDigit()
        }
    }
}
