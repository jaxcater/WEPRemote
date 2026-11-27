import AVFoundation
import SwiftUI

struct PairingView: View {
    @EnvironmentObject var appState: AppState
    @Environment(\.dismiss) var dismiss

    @State private var name = "Home PC"
    @State private var hostId = ""
    @State private var tunnelUrl = ""
    @State private var lanUrl = ""
    @State private var tailscaleUrl = ""
    @State private var lanUrls: [String] = []
    @State private var token = ""
    @State private var rendezvousTopic = ""
    @State private var rendezvousSecret = ""
    @State private var showQrScanner = false
    @State private var showUnpairConfirm = false
    @State private var statusText: String?

    var body: some View {
        NavigationStack {
            Form {
                if let bound = appState.activeProfile, bound.isHardLocked == true {
                    Section("Khóa Cứng 1:1 (Single-Host Lock)") {
                        HStack(spacing: 10) {
                            Image(systemName: "lock.shield.fill")
                                .font(.system(size: 20))
                                .foregroundColor(AgyTheme.success)
                            VStack(alignment: .leading, spacing: 2) {
                                Text("Đang khóa cứng 1:1 với \(bound.name)")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundColor(AgyTheme.success)
                                Text("Device ID: \(appState.deviceIdentity.deviceId.prefix(12))...")
                                    .font(.system(size: 11, design: .monospaced))
                                    .foregroundColor(AgyTheme.textSecondary)
                            }
                        }

                        Button(role: .destructive) {
                            showUnpairConfirm = true
                        } label: {
                            Label("Mở khóa & đổi sang Windows PC khác", systemImage: "lock.open")
                        }
                    }
                    .listRowBackground(AgyTheme.bgCard)
                }

                Section("Ghép Nối Nhanh & Khóa Cứng 1:1") {
                    Button {
                        showQrScanner = true
                    } label: {
                        Label("Quét QR Code trên WEP Host", systemImage: "qrcode.viewfinder")
                            .font(.system(size: 15, weight: .semibold))
                            .foregroundColor(AgyTheme.accentCyan)
                    }

                    Button {
                        if let paste = UIPasteboard.general.string {
                            parsePairingJSON(paste)
                        }
                    } label: {
                        Label("Dán Pairing JSON từ Clipboard", systemImage: "doc.on.clipboard")
                            .foregroundColor(AgyTheme.textPrimary)
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                Section("Thông Tin Kết Nối PC") {
                    TextField("PC Name", text: $name)
                    TextField("Cloudflare Tunnel URL (https://...)", text: $tunnelUrl)
                        .keyboardType(.URL)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    TextField("LAN URL (http://192.168.x.x:8420)", text: $lanUrl)
                        .keyboardType(.URL)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    TextField("Tailscale URL (tùy chọn)", text: $tailscaleUrl)
                        .keyboardType(.URL)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    SecureField("Access Token (wep_...)", text: $token)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)

                    Picker("Route Preference", selection: Binding(
                        get: { appState.routePreference },
                        set: { pref in Task { await appState.setRoutePreference(pref) } }
                    )) {
                        ForEach(RoutePreference.allCases) { pref in
                            Text(pref.label).tag(pref)
                        }
                    }
                }
                .listRowBackground(AgyTheme.bgCard)

                if let statusText {
                    Section {
                        Text(statusText)
                            .font(.system(size: 12.5))
                            .foregroundColor(AgyTheme.warning)
                    }
                    .listRowBackground(AgyTheme.bgCard)
                }

                Section {
                    Button {
                        Task { await connectNow() }
                    } label: {
                        HStack {
                            Spacer()
                            if appState.isConnecting {
                                ProgressView().tint(.white)
                            } else {
                                Text("Khóa Cứng 1:1 & Kết Nối PC")
                                    .fontWeight(.semibold)
                            }
                            Spacer()
                        }
                    }
                    .listRowBackground(AgyTheme.accentIndigo)
                    .foregroundColor(.white)
                    .disabled(token.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ||
                              (tunnelUrl.isEmpty && lanUrl.isEmpty && tailscaleUrl.isEmpty))
                }
            }
            .scrollContentBackground(.hidden)
            .scrollDismissesKeyboard(.interactively)
            .background(AgyTheme.bgCanvas)
            .navigationTitle("Pair Windows Host (1:1)")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Close") {
                        hideKeyboard()
                        dismiss()
                    }
                }
                ToolbarItemGroup(placement: .keyboard) {
                    Spacer()
                    Button {
                        hideKeyboard()
                    } label: {
                        Label("Ẩn bàn phím", systemImage: "keyboard.chevron.compact.down")
                    }
                }
            }
            .sheet(isPresented: $showQrScanner) {
                QRScannerSheet { scanned in
                    showQrScanner = false
                    parsePairingJSON(scanned)
                }
            }
            .alert("Mở khóa cứng 1:1?", isPresented: $showUnpairConfirm) {
                Button("Hủy", role: .cancel) {}
                Button("Mở khóa", role: .destructive) {
                    appState.unpairHardLockedHost()
                    name = "Home PC"
                    hostId = ""
                    tunnelUrl = ""
                    lanUrl = ""
                    tailscaleUrl = ""
                    lanUrls = []
                    token = ""
                    rendezvousTopic = ""
                    rendezvousSecret = ""
                }
            } message: {
                Text("iPhone này sẽ gỡ liên kết với PC hiện tại để bạn quét QR ghép với máy mới.")
            }
            .onAppear {
                if token.isEmpty, let current = appState.activeProfile {
                    name = current.name
                    hostId = current.hostId ?? ""
                    tunnelUrl = current.tunnelUrl ?? ""
                    lanUrl = current.lanUrl ?? ""
                    tailscaleUrl = current.tailscaleUrl ?? ""
                    lanUrls = current.lanUrls ?? []
                    token = current.token
                    rendezvousTopic = current.rendezvousTopic ?? ""
                    rendezvousSecret = current.rendezvousSecret ?? ""
                }
            }
        }
    }

    private func parsePairingJSON(_ raw: String) {
        guard let data = raw.data(using: .utf8),
              let payload = try? JSONDecoder().decode(HostProfile.self, from: data) else {
            statusText = "Clipboard/QR did not contain valid WEP pairing JSON."
            return
        }
        name = payload.name
        hostId = payload.hostId ?? ""
        tunnelUrl = WEPClient.normalizeBaseURL(payload.tunnelUrl, isTunnel: true)
        lanUrl = WEPClient.normalizeBaseURL(payload.lanUrl, isTunnel: false)
        tailscaleUrl = WEPClient.normalizeBaseURL(payload.tailscaleUrl, isTunnel: false)
        lanUrls = payload.lanUrls ?? []
        token = payload.token
        rendezvousTopic = payload.rendezvousTopic ?? ""
        rendezvousSecret = payload.rendezvousSecret ?? ""
        statusText = "Đã đọc thông tin ghép nối. Đang khóa cứng 1:1 & kết nối..."
        Task { await connectNow() }
    }

    private func connectNow() async {
        let profile = HostProfile(
            hostId: hostId.isEmpty ? nil : hostId,
            name: name.isEmpty ? "Home PC" : name,
            tunnelUrl: WEPClient.normalizeBaseURL(tunnelUrl, isTunnel: true),
            lanUrl: WEPClient.normalizeBaseURL(lanUrl, isTunnel: false),
            tailscaleUrl: WEPClient.normalizeBaseURL(tailscaleUrl, isTunnel: false),
            lanUrls: lanUrls.isEmpty ? nil : lanUrls,
            token: token.trimmingCharacters(in: .whitespacesAndNewlines),
            deviceSecret: appState.activeProfile?.deviceSecret,
            rendezvousTopic: rendezvousTopic.isEmpty ? nil : rendezvousTopic,
            rendezvousSecret: rendezvousSecret.isEmpty ? nil : rendezvousSecret,
            isHardLocked: true,
            version: UpdateManager.shared.currentVersion
        )
        await appState.addOrUpdateAndConnect(profile: profile)
        if appState.isConnected {
            dismiss()
        } else {
            statusText = appState.connectionError ?? "Connection failed."
        }
    }
}

struct QRScannerSheet: UIViewControllerRepresentable {
    let onCodeScanned: (String) -> Void

    func makeUIViewController(context: Context) -> QRScannerViewController {
        let vc = QRScannerViewController()
        vc.onCodeScanned = onCodeScanned
        return vc
    }

    func updateUIViewController(_ uiViewController: QRScannerViewController, context: Context) {}
}

final class QRScannerViewController: UIViewController, AVCaptureMetadataOutputObjectsDelegate {
    var onCodeScanned: ((String) -> Void)?
    private var captureSession: AVCaptureSession?
    private var didEmit = false

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .black

        let session = AVCaptureSession()
        guard let videoDevice = AVCaptureDevice.default(for: .video),
              let input = try? AVCaptureDeviceInput(device: videoDevice),
              session.canAddInput(input) else {
            return
        }
        session.addInput(input)

        let output = AVCaptureMetadataOutput()
        guard session.canAddOutput(output) else { return }
        session.addOutput(output)
        output.setMetadataObjectsDelegate(self, queue: DispatchQueue.main)
        output.metadataObjectTypes = [.qr]

        let preview = AVCaptureVideoPreviewLayer(session: session)
        preview.frame = view.layer.bounds
        preview.videoGravity = .resizeAspectFill
        view.layer.addSublayer(preview)

        self.captureSession = session
        DispatchQueue.global(qos: .userInitiated).async {
            session.startRunning()
        }
    }

    override func viewWillDisappear(_ animated: Bool) {
        super.viewWillDisappear(animated)
        captureSession?.stopRunning()
    }

    func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput metadataObjects: [AVMetadataObject], from connection: AVCaptureConnection) {
        guard !didEmit,
              let obj = metadataObjects.first as? AVMetadataMachineReadableCodeObject,
              let str = obj.stringValue else {
            return
        }
        didEmit = true
        captureSession?.stopRunning()
        onCodeScanned?(str)
    }
}
