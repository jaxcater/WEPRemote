import SwiftUI
import UIKit

struct UpdateSheetView: View {
    @EnvironmentObject var appState: AppState
    @ObservedObject private var updateManager = UpdateManager.shared
    @Environment(\.dismiss) private var dismiss
    @State private var showShareSheet = false

    var body: some View {
        NavigationStack {
            List {
                Section("Phiên bản & GitHub Release") {
                    LabeledContent("WEP iPhone hiện tại", value: "v\(updateManager.currentVersion) (\(updateManager.currentCommitSha))")
                    if let hostVer = appState.hostInfo?.version {
                        LabeledContent("WEP Host trên PC", value: "v\(hostVer)")
                    }
                    if let manifest = updateManager.availableUpdate ?? updateManager.latestManifest {
                        LabeledContent("Bản mới nhất trên GitHub", value: "v\(manifest.version)")
                        if let sha = manifest.commitSha, !sha.isEmpty {
                            LabeledContent("Commit", value: sha)
                        }
                        if let msg = manifest.commitMessage, !msg.isEmpty {
                            Text(msg)
                                .font(.system(size: 12.5))
                                .foregroundColor(AgyTheme.textSecondary)
                        }
                    }
                    if !updateManager.statusMessage.isEmpty {
                        Text(updateManager.statusMessage)
                            .font(.system(size: 12.5, weight: .medium))
                            .foregroundColor(AgyTheme.accentCyan)
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                Section("Cập nhật App WEP trên iPhone") {
                    Button {
                        Task { await updateManager.performBestOneTapUpdate() }
                    } label: {
                        HStack {
                            Image(systemName: "arrow.down.circle.fill")
                                .foregroundColor(.white)
                            Text(updateManager.isDownloadingIpa ? "Đang tải WEP.ipa..." : "Cập Nhật Ngay Lên Bản Mới Nhất")
                                .fontWeight(.semibold)
                                .foregroundColor(.white)
                            Spacer()
                            if updateManager.isDownloadingIpa {
                                ProgressView().tint(.white)
                            }
                        }
                    }
                    .listRowBackground(AgyTheme.accentIndigo)
                    .disabled(updateManager.isDownloadingIpa)

                    ForEach(updateManager.detectedInstalledUpdaters, id: \.self) { updater in
                        Button {
                            updateManager.openUpdaterDeepLink(updater)
                        } label: {
                            Label("Cài trực tiếp qua \(updater.rawValue)", systemImage: "bolt.fill")
                                .foregroundColor(AgyTheme.accentCyan)
                        }
                    }

                    Button {
                        Task {
                            await updateManager.downloadIpaForShareSheet()
                            if updateManager.downloadedIpaURL != nil {
                                showShareSheet = true
                            }
                        }
                    } label: {
                        Label("Tải file WEP.ipa & Chia sẻ / Mở trình cài", systemImage: "square.and.arrow.down")
                            .foregroundColor(AgyTheme.textPrimary)
                    }
                    .disabled(updateManager.isDownloadingIpa)

                    Button {
                        updateManager.openOtaManifestInstall()
                    } label: {
                        Label("Thử cài OTA trực tiếp (itms-services)", systemImage: "icloud.and.arrow.down")
                            .foregroundColor(AgyTheme.textSecondary)
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                if appState.isConnected {
                    Section("Điều khiển Update từ xa trên PC Windows") {
                        Button {
                            Task { await appState.prepareIosUpdateOnPc() }
                        } label: {
                            Label("Tải WEP.ipa về PC & Mở Sideloadly", systemImage: "desktopcomputer.and.arrow.down")
                                .foregroundColor(AgyTheme.accentCodex)
                        }
                        .disabled(appState.isUpdatingHost)

                        Button {
                            Task { await appState.triggerHostSelfUpdateOnPc() }
                        } label: {
                            Label("Cập Nhật WEP Host (WEPHOST_SETUP.exe) trên PC", systemImage: "arrow.triangle.2.circlepath.circle.fill")
                                .foregroundColor(AgyTheme.accentCyan)
                        }
                        .disabled(appState.isUpdatingHost)

                        if let feedback = appState.remoteUpdateFeedback {
                            Text(feedback)
                                .font(.system(size: 12))
                                .foregroundColor(AgyTheme.textSecondary)
                        }
                    }
                    .listRowBackground(AgyTheme.bgCard)
                }

                Section {
                    Button {
                        Task { await updateManager.checkForUpdates(includeCommitCheck: true) }
                    } label: {
                        HStack {
                            Label("Kiểm tra lại bản mới trên GitHub", systemImage: "arrow.clockwise")
                            Spacer()
                            if updateManager.isChecking {
                                ProgressView()
                            }
                        }
                    }
                }
                .listRowBackground(AgyTheme.bgCard)
            }
            .scrollContentBackground(.hidden)
            .background(AgyTheme.bgCanvas)
            .navigationTitle("Cập Nhật WEP (GitHub)")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Đóng") { dismiss() }
                }
            }
            .sheet(isPresented: $showShareSheet) {
                if let url = updateManager.downloadedIpaURL {
                    ActivityShareSheet(items: [url])
                }
            }
        }
    }
}

private struct ActivityShareSheet: UIViewControllerRepresentable {
    let items: [Any]

    func makeUIViewController(context: Context) -> UIActivityViewController {
        UIActivityViewController(activityItems: items, applicationActivities: nil)
    }

    func updateUIViewController(_ uiViewController: UIActivityViewController, context: Context) {}
}
