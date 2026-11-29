import SwiftUI
import UIKit

struct SettingsView: View {
    @EnvironmentObject var appState: AppState
    @ObservedObject private var notifications = NotificationManager.shared
    @ObservedObject private var updateManager = UpdateManager.shared
    @Environment(\.dismiss) var dismiss

    @State private var showUnpairAlert = false

    var body: some View {
        NavigationStack {
            Form {
                Section("Antigravity Manager trên PC") {
                    NavigationLink("Tài khoản & chuyển tài khoản") {
                        AntigravityAccountsView()
                    }
                    .disabled(!appState.isConnected)
                }
                Section("App Updates (GitHub)") {
                    LabeledContent("WEP iPhone Version", value: "v\(updateManager.currentVersion)")
                    if let hostVer = appState.hostInfo?.version {
                        LabeledContent("WEP Host (PC)", value: "v\(hostVer)")
                    }
                    if let upd = updateManager.availableUpdate {
                        HStack {
                            Image(systemName: "sparkles")
                                .foregroundColor(AgyTheme.accentCyan)
                            Text("Bản mới v\(upd.version) đã sẵn sàng!")
                                .font(.system(size: 13.5, weight: .semibold))
                                .foregroundColor(AgyTheme.accentCyan)
                        }
                        Button("Cập Nhật Ngay Lên v\(upd.version)") {
                            dismiss()
                            updateManager.showUpdateSheet = true
                        }
                        .foregroundColor(AgyTheme.success)
                    } else if !updateManager.statusMessage.isEmpty {
                        Text(updateManager.statusMessage)
                            .font(.system(size: 12))
                            .foregroundColor(AgyTheme.textSecondary)
                    }

                    Button {
                        Task { await updateManager.checkForUpdates(includeCommitCheck: true) }
                    } label: {
                        HStack {
                            Text("Kiểm tra bản Update trên GitHub")
                            Spacer()
                            if updateManager.isChecking {
                                ProgressView()
                            }
                        }
                    }

                    Button("Mở Trung Tâm Cập Nhật (iPhone & PC)") {
                        dismiss()
                        updateManager.showUpdateSheet = true
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                Section("Background & Notifications") {
                    Toggle("Allow Background Execution", isOn: $appState.backgroundExecutionEnabled)
                    Toggle("Notify When Task Completes", isOn: $appState.notifyOnTaskCompleted)
                    Toggle("Notify When Decision Needed", isOn: $appState.notifyOnDecisionNeeded)
                    Toggle("Show Banner While App Is Open", isOn: $appState.notifyWhenInForeground)

                    LabeledContent("Notification Permission", value: permissionLabel)

                    if notifications.authorizationStatus == .notDetermined {
                        Button("Enable Notifications") {
                            Task { await notifications.requestAuthorizationIfNeeded() }
                        }
                    } else if notifications.authorizationStatus == .denied {
                        Button("Open iOS Settings") {
                            if let url = URL(string: UIApplication.openSettingsURLString) {
                                UIApplication.shared.open(url)
                            }
                        }
                    }

                    Button("Send Test Notification") {
                        Task {
                            await notifications.requestAuthorizationIfNeeded()
                            notifications.sendTestNotification()
                        }
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                Section("AI Engine, Model & Effort") {
                    Picker("Engine", selection: Binding(
                        get: { appState.selectedEngine },
                        set: { appState.selectEngine($0) }
                    )) {
                        ForEach(AgentEngine.allCases) { eng in
                            Text(eng.displayName).tag(eng)
                        }
                    }

                    Picker("Model", selection: Binding(
                        get: { appState.selectedModel },
                        set: { appState.selectModel($0) }
                    )) {
                        ForEach(appState.modelsForSelectedEngine) { model in
                            Text(model.displayName).tag(model.id)
                        }
                    }

                    Picker("Reasoning Effort", selection: $appState.selectedEffort) {
                        ForEach(appState.supportedEffortsForCurrentModel, id: \.self) { eff in
                            Text(ReasoningEffort(rawValue: eff)?.label ?? eff.capitalized).tag(eff)
                        }
                    }

                    Picker("Execution Mode", selection: $appState.selectedMode) {
                        ForEach(ExecutionMode.allCases) { mode in
                            Text(mode.label).tag(mode)
                        }
                    }

                    Toggle("Auto-approve remote tool calls", isOn: $appState.skipPermissions)
                }
                .listRowBackground(AgyTheme.bgCard)

                Section("1:1 Hard-Locked Windows Host") {
                    LabeledContent("Host Name", value: appState.hostInfo?.deviceName ?? appState.activeProfile?.name ?? "None")
                    LabeledContent("1:1 Lock Status", value: (appState.activeProfile?.isHardLocked == true || appState.hostInfo?.hardLocked == true) ? "Locked 1:1" : "Standard")
                    LabeledContent("iPhone Device ID", value: String(appState.deviceIdentity.deviceId.prefix(12)))
                    LabeledContent("Route", value: appState.connectionRoute)
                    LabeledContent("Antigravity CLI", value: (appState.hostInfo?.agyInstalled ?? false) ? "Ready" : "Unavailable")
                    LabeledContent("Codex CLI", value: (appState.hostInfo?.codexInstalled ?? false) ? "Ready" : "Unavailable")
                    LabeledContent("Cursor Live", value: (appState.cursorLive?.isCursorRunning ?? false) ? "Running (\(appState.cursorLive?.processCount ?? 0))" : "Idle")
                    if let tunnel = appState.hostInfo?.tunnelUrl ?? appState.activeProfile?.tunnelUrl, !tunnel.isEmpty {
                        LabeledContent("Tunnel", value: tunnel)
                    }
                    if let ts = appState.hostInfo?.tailscaleUrl ?? appState.activeProfile?.tailscaleUrl, !ts.isEmpty {
                        LabeledContent("Tailscale", value: ts)
                    }
                    if let lan = appState.hostInfo?.lanUrl ?? appState.activeProfile?.lanUrl, !lan.isEmpty {
                        LabeledContent("LAN", value: lan)
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                Section {
                    Button("Refresh Host Info & Models") {
                        Task { await appState.refreshHostData() }
                    }
                    Button("Xem / Chỉnh Pairing & Route") {
                        dismiss()
                        appState.showPairingSheet = true
                    }
                    if appState.activeProfile != nil {
                        Button("Mở Khóa & Gỡ Liên Kết PC Này", role: .destructive) {
                            showUnpairAlert = true
                        }
                    }
                }
                .listRowBackground(AgyTheme.bgCard)
            }
            .scrollContentBackground(.hidden)
            .background(AgyTheme.bgCanvas)
            .navigationTitle("Settings")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
            .alert("Gỡ khóa cứng 1:1?", isPresented: $showUnpairAlert) {
                Button("Hủy", role: .cancel) {}
                Button("Gỡ liên kết", role: .destructive) {
                    dismiss()
                    appState.unpairHardLockedHost()
                }
            } message: {
                Text("App trên iPhone sẽ ngắt khóa cứng với PC hiện tại và quay lại màn hình quét QR.")
            }
        }
    }

    private var permissionLabel: String {
        switch notifications.authorizationStatus {
        case .authorized, .provisional, .ephemeral:
            return "Authorized"
        case .denied:
            return "Denied"
        case .notDetermined:
            return "Not Asked"
        @unknown default:
            return "Unknown"
        }
    }
}
