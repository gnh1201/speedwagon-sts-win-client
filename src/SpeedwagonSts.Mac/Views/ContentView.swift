import SwiftUI

struct ContentView: View {
    @Bindable var model: Client
    @Environment(\.openWindow) private var openWindow
    @State private var mini = false
    @State private var showLog = false
    @State private var editDirection = false
    private var t: (String, String) -> String { model.t }
    private var active: Bool { !model.sessions.isEmpty }
    private var headroom: CGFloat { !mini && Finish.fairy != nil ? 79 : 0 }

    var body: some View {
        ZStack(alignment: .top) {
            VStack(spacing: 0) {
                header.frame(height: mini ? 41 : 56).padding(.horizontal, mini ? 15 : 22)
                if mini {
                    compact.padding(.horizontal, 11).padding(.bottom, 11)
                } else {
                    GeometryReader { space in
                        let visible = model.converter.open
                        let sideBySide = space.size.width >= WindowFrame.drawerSpace + 528
                        HStack(spacing: 10) {
                            chat
                            if visible && sideBySide { drawer }
                        }
                        .overlay(alignment: .trailing) {
                            if visible && !sideBySide {
                                ZStack(alignment: .trailing) {
                                    Color.black.opacity(0.12).onTapGesture { model.converter.open = false }
                                    drawer.background(.white, in: RoundedRectangle(cornerRadius: 18))
                                }
                            }
                        }
                        .clipShape(RoundedRectangle(cornerRadius: 18, style: .continuous))
                    }.padding(.horizontal, 16)
                    footer.padding(.horizontal, 25).frame(height: 46)
                }
            }
            .background(CaseSurface(radius: mini ? 23 : 34))
            .padding(.top, headroom)
            if headroom > 0 {
                fairyButton(size: 112)
            }
        }
        .frame(minWidth: mini ? 314 : 560, minHeight: mini ? 135 : 475)
        .ignoresSafeArea()
        .foregroundStyle(Finish.ink)
        .tint(Finish.teal)
        .preferredColorScheme(.light)
        .background(WindowFrame(mini: mini, drawer: model.converter.open))
        .onChange(of: model.reports.first?.id) {
            if !mini && !editDirection && NSApp.isActive && NSApp.mainWindow?.isMiniaturized != true {
                openWindow(id: "report")
            }
        }
        .sheet(isPresented: $editDirection) {
            VStack(spacing: 0) {
                HStack {
                    Label(t("방향 설정", "Direction settings"), systemImage: "slider.horizontal.3").font(.headline)
                    Spacer()
                    Button(t("완료", "Done")) { editDirection = false }.buttonStyle(KeyStyle(active: true)).keyboardShortcut(.defaultAction)
                }.padding(.horizontal, 22).frame(height: 53)
                if model.settings.pipelines.indices.contains(model.selected) {
                    DirectionView(model: model, id: model.selected)
                        .background(InsetSurface()).clipShape(RoundedRectangle(cornerRadius: 16))
                        .padding([.horizontal, .bottom], 14)
                }
            }
            .frame(width: 408, height: 620).background(CaseSurface(radius: 22))
            .tint(Finish.teal).preferredColorScheme(.light)
            .onChange(of: model.selected) { if model.selected < 0 { editDirection = false } }
        }
        .alert(t("통역 알림", "Speedwagon STS"), isPresented: Binding(
            get: { model.lastError != nil && !editDirection },
            set: { if !$0 { model.lastError = nil } })) {
                if model.accessRequired && !model.engineLocked {
                    Button(t("로컬로 전환", "Use on-device engine")) { model.switchToLocal() }
                }
                Button(t("확인", "OK")) { model.lastError = nil }
            } message: { Text(model.lastError ?? "") }
    }

    private func fairyButton(size: CGFloat) -> some View {
        Button { model.fairyAction() } label: {
            Fairy(live: active, size: size, face: model.fairyReaction.face)
                // The feet rest on the rim. Leave all header controls clickable.
                .contentShape(Path(CGRect(x: 0, y: 0, width: size, height: mini ? size : headroom)))
        }
            .buttonStyle(FairyButtonStyle()).help(model.fairyLabel).accessibilityLabel(model.fairyLabel)
            .disabled(model.singleID == nil && (model.locked || model.needsModels))
    }

    private var header: some View {
        HStack(spacing: mini ? 6 : 9) {
            WindowDots(korean: model.korean)
            if !mini {
                SettingsLink { Image(systemName: "line.3.horizontal").fontWeight(.bold) }
                    .buttonStyle(KeyStyle()).help(t("엔진 설정", "Engine settings"))
                Text("Speedwagon STS").font(.system(size: 17, weight: .bold)).tracking(-0.5).fixedSize()
            } else {
                SignalLamp(color: active ? .green : Finish.seam)
                Text(active ? t("통역 중", "Live") : t("대기", "Idle")).font(.caption.bold())
            }
            Spacer(minLength: headroom > 0 ? 34 : 0)
            if !mini {
                Button { openWindow(id: "board") } label: {
                    ViewThatFits(in: .horizontal) {
                        Label(t("공유 보드", "Board"), systemImage: "rectangle.on.rectangle").fixedSize()
                        Image(systemName: "rectangle.on.rectangle")
                    }
                }.buttonStyle(KeyStyle(active: model.links.grant != nil)).keyboardShortcut("b", modifiers: [.command, .shift])
                    .accessibilityLabel(t("공유 보드", "Board"))
                    .help(t("화면 공유와 화이트보드", "Screen sharing and whiteboard"))
            }
            Button { mini.toggle() } label: {
                if mini { Image(systemName: "arrow.up.left.and.arrow.down.right") }
                else { Label(t("미니", "Mini"), systemImage: "waveform.circle").fixedSize() }
            }
            .buttonStyle(KeyStyle()).keyboardShortcut("m", modifiers: [.command, .shift])
            .help(mini ? t("전체 창으로 복원", "Restore window") : t("요정 미니 모드", "Fairy mini mode"))
            Button { model.toggleAll() } label: {
                Label(active ? t("모두 중지", "Stop all") : t("모두 시작", "Start all"),
                      systemImage: active ? "stop.fill" : "play.fill").fixedSize()
            }
            .buttonStyle(KeyStyle(active: true, stop: active)).keyboardShortcut(.return, modifiers: .command)
            .disabled(!active && (model.needsModels || !model.jobs.isEmpty))
        }
    }

    private var chat: some View {
        VStack(spacing: 0) {
            controls.padding(.horizontal, 14).frame(height: 48)
            Divider().opacity(0.5).padding(.horizontal, 12)
            Conversation(model: model, editDirection: $editDirection)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(InsetSurface())
        .clipShape(RoundedRectangle(cornerRadius: 18, style: .continuous))
    }

    private var drawer: some View {
        ConversionDrawer(desk: model.converter, korean: model.korean)
            .frame(width: WindowFrame.drawerSpace - 10)
    }

    private var controls: some View {
        HStack(spacing: 8) {
            Menu {
                Button(t("전체 대화", "All lines")) { model.selection = -1 }
                Divider()
                ForEach(model.settings.pipelines.indices, id: \.self) { id in
                    Button(model.settings.pipelines[id].name) { model.selection = id }
                }
                Divider()
                Button(t("방향 추가", "Add direction")) { model.addDirection(); editDirection = true }
                    .disabled(model.locked)
            } label: {
                HStack(spacing: 7) {
                    Image(systemName: "text.bubble.fill").foregroundStyle(Finish.teal)
                    Text(model.selected < 0 ? t("전체 대화", "All lines") : model.settings.pipelines[model.selected].name)
                        .lineLimit(1).fontWeight(.semibold)
                    Image(systemName: "chevron.down").font(.caption.bold())
                }
            }.menuStyle(.borderlessButton).menuIndicator(.hidden).frame(maxWidth: 170, alignment: .leading)
            if model.selected >= 0 {
                Button { editDirection = true } label: { Image(systemName: "slider.horizontal.3") }
                    .buttonStyle(KeyStyle()).help(t("방향 설정", "Direction settings"))
            }
            Spacer(minLength: 0)
            if model.local && model.languages.count > 2 { CaptionLanguages(model: model) }
            Toggle(t("자동 스크롤", "Follow"), isOn: $model.follow).toggleStyle(.switch).controlSize(.mini).font(.caption)
            Button { openWindow(id: "report") } label: {
                Label(t("보고서", "Reports"), systemImage: "doc.text")
            }.buttonStyle(KeyStyle()).keyboardShortcut("r", modifiers: [.command, .shift])
                .help(t("완료된 대화 보고서", "Completed reports"))
            Button {
                Transcript.save(model.filteredHistory, korean: model.korean)
            } label: { Label("CSV", systemImage: "square.and.arrow.down") }
                .buttonStyle(KeyStyle()).disabled(model.filteredHistory.isEmpty)
            Button { model.converter.open.toggle() } label: {
                ViewThatFits(in: .horizontal) {
                    Label(t("변환", "Convert"), systemImage: "sidebar.right").fixedSize()
                    Image(systemName: "sidebar.right")
                }
            }.buttonStyle(KeyStyle(active: model.converter.open))
                .keyboardShortcut("u", modifiers: [.command, .shift])
                .accessibilityLabel(t("환율 및 단위 변환", "Currency and units"))
                .help(t("환율 및 단위 변환 열기 또는 닫기", "Toggle currency and unit converter"))
        }
    }

    private var footer: some View {
        HStack(spacing: 9) {
            SpeakerGrille()
            Button { showLog.toggle() } label: {
                HStack(spacing: 5) {
                    Image(systemName: "terminal")
                    Text(t("활동 기록", "Activity")).lineLimit(1)
                }.font(.caption.weight(.medium)).foregroundStyle(Finish.muted)
            }.buttonStyle(.plain)
            .popover(isPresented: $showLog) {
                ScrollView {
                    Text(model.logs.isEmpty ? t("기록 없음", "No activity") : model.logs.reversed().joined(separator: "\n"))
                        .textSelection(.enabled).font(.system(.caption, design: .monospaced))
                        .frame(maxWidth: .infinity, alignment: .leading).padding()
                }.frame(width: 470, height: 265).background(Finish.mist)
            }
            Spacer()
            if model.singleID != nil || (!active && !model.needsModels) {
                Button { model.fairyAction() } label: { Label(model.fairyLabel, systemImage: "mic.fill") }
                    .buttonStyle(KeyStyle(active: model.singleID != nil))
                    .disabled(model.singleID == nil && model.locked)
            }
            if model.sessions.values.contains(where: { $0.muted }) {
                Label(t("재입력 차단 중", "Echo guard"), systemImage: "mic.slash.fill").foregroundStyle(Finish.teal)
            }
            Spacer()
            SettingsLink {
                HStack(spacing: 6) {
                    SignalLamp(color: model.needsModels ? .orange : .green)
                    Text((model.local ? t("로컬", "Local") : t("서버", "Server")) + " " + model.status)
                }.fontWeight(.semibold)
            }.buttonStyle(.plain).help(t("엔진 설정", "Engine settings"))
        }.font(.caption)
    }

    private var compact: some View {
        HStack(spacing: 9) {
            fairyButton(size: 74)
            VStack(alignment: .leading, spacing: 5) {
                if model.singleID != nil && model.singleID.flatMap({ model.sessions[$0]?.state }) != "Finishing" {
                    Text(model.fairyLabel).font(.headline)
                } else if let line = model.history.last {
                    Text(line.source).font(.caption).foregroundStyle(Finish.muted).lineLimit(1)
                    Text(line.text.isEmpty ? line.status : line.text).font(.body.bold()).lineLimit(line.quantities.isEmpty ? 3 : 2)
                    CaptionValues(items: line.quantities, desk: model.converter, korean: model.korean, compact: true)
                } else {
                    Text("Speedwagon STS").font(.headline)
                    Text(active ? model.status : model.fairyLabel).font(.callout).foregroundStyle(Finish.teal)
                }
            }.frame(maxWidth: .infinity, alignment: .leading)
        }.padding(.horizontal, 12).frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(InsetSurface(radius: 14))
    }
}

extension Client {
    var filteredHistory: [Line] { selected < 0 ? history : history.filter { $0.direction == selected } }
    var status: String {
        if needsModels { return t("설치 필요", "Setup required") }
        if sessions.isEmpty { return t("대기", "idle") }
        if sessions.values.contains(where: { $0.stopping }) { return t("중지 중", "stopping") }
        if sessions.values.contains(where: { $0.state == "Reconnecting" }) { return t("재연결 중", "reconnecting") }
        if sessions.values.contains(where: { $0.state == "Connecting" }) { return t("준비 중", "starting") }
        return t("통역 중", "live")
    }
}
