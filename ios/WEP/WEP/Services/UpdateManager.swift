import Foundation
import SwiftUI
import UIKit

enum InstalledIosUpdater: String, CaseIterable {
    case sidestore = "SideStore"
    case altstore = "AltStore"
    case trollstore = "TrollStore"
    case feather = "Feather"

    var schemePrefix: String {
        switch self {
        case .sidestore: return "sidestore://install?url="
        case .altstore: return "altstore://install?url="
        case .trollstore: return "apple-magnifier://install?url="
        case .feather: return "feather://install?url="
        }
    }

    var probeURL: URL? {
        switch self {
        case .sidestore: return URL(string: "sidestore://")
        case .altstore: return URL(string: "altstore://")
        case .trollstore: return URL(string: "apple-magnifier://")
        case .feather: return URL(string: "feather://")
        }
    }
}

@MainActor
final class UpdateManager: NSObject, ObservableObject {
    static let shared = UpdateManager()

    static let versionManifestURL = "https://github.com/jaxcater/WEPRemote/releases/download/latest/version.json"
    static let defaultIpaURL = "https://github.com/jaxcater/WEPRemote/releases/download/latest/WEP.ipa"
    static let defaultManifestPlistURL = "https://github.com/jaxcater/WEPRemote/releases/download/latest/manifest.plist"
    static let mainCommitAPIURL = "https://api.github.com/repos/jaxcater/WEPRemote/commits/main"

    @Published var availableUpdate: RemoteVersionManifest?
    @Published var latestManifest: RemoteVersionManifest?
    @Published var isChecking = false
    @Published var isDownloadingIpa = false
    @Published var downloadProgress: Double = 0
    @Published var isBuildingOnGitHub = false
    @Published var statusMessage: String = ""
    @Published var downloadedIpaURL: URL?
    @Published var showUpdateSheet = false

    private var lastCheckedAt: Date = .distantPast
    private var lastNotifiedVersionKey = "wep.last.notified.ios.version.v1"
    private var pollTimer: Timer?

    private let session: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 120
        cfg.waitsForConnectivity = false
        cfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        return URLSession(configuration: cfg)
    }()

    var currentVersion: String {
        Bundle.main.infoDictionary?["WEPReleaseVersion"] as? String
            ?? Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "2.4.0"
    }

    var currentBuildNumber: Int {
        let raw = Bundle.main.infoDictionary?["WEPReleaseBuild"] as? String
            ?? Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? "0"
        return Int(raw) ?? 0
    }

    var currentCommitSha: String {
        Bundle.main.infoDictionary?["WEPCommitSHA"] as? String ?? "local"
    }

    var detectedInstalledUpdaters: [InstalledIosUpdater] {
        InstalledIosUpdater.allCases.filter { updater in
            guard let probe = updater.probeURL else { return false }
            return UIApplication.shared.canOpenURL(probe)
        }
    }

    func startPeriodicChecks() {
        pollTimer?.invalidate()
        pollTimer = Timer.scheduledTimer(withTimeInterval: 180, repeats: true) { [weak self] _ in
            Task { @MainActor in
                await self?.checkForUpdates(includeCommitCheck: false)
            }
        }
    }

    func checkIfNeeded(minInterval: TimeInterval = 60) async {
        guard Date().timeIntervalSince(lastCheckedAt) >= minInterval else { return }
        await checkForUpdates(includeCommitCheck: false)
    }

    @discardableResult
    func checkForUpdates(includeCommitCheck: Bool = false) async -> Bool {
        guard !isChecking else { return availableUpdate != nil }
        isChecking = true
        lastCheckedAt = Date()
        defer { isChecking = false }

        do {
            let epoch = Int(Date().timeIntervalSince1970)
            guard let url = URL(string: "\(Self.versionManifestURL)?t=\(epoch)") else { return false }
            var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: 10)
            req.setValue("WEP-iOS/\(currentVersion)", forHTTPHeaderField: "User-Agent")

            let (data, resp) = try await session.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200 else {
                throw URLError(.badServerResponse)
            }
            do {
                let manifest = try JSONDecoder().decode(RemoteVersionManifest.self, from: data)
                latestManifest = manifest
                let newer = Self.isRemoteVersionNewer(
                    remoteVersion: manifest.version,
                    remoteBuild: manifest.buildNumber,
                    currentVersion: currentVersion,
                    currentBuild: currentBuildNumber,
                    remoteCommit: manifest.commitSha,
                    currentCommit: currentCommitSha
                )
                availableUpdate = newer ? manifest : nil
                if newer {
                    notifyIfNewVersion(manifest)
                }
            }

            isBuildingOnGitHub = false
            if includeCommitCheck {
                await checkGitHubBuildInProgress()
            }

            if let upd = availableUpdate {
                statusMessage = "Có bản cập nhật mới v\(upd.version) trên GitHub!"
            } else if isBuildingOnGitHub {
                statusMessage = "GitHub Actions đang build bản push mới (chờ 1-2 phút)..."
            } else {
                statusMessage = "Bạn đang dùng bản mới nhất (v\(currentVersion))."
            }

            return availableUpdate != nil
        } catch {
            statusMessage = "Không kiểm tra được GitHub: \(error.localizedDescription)"
            return availableUpdate != nil
        }
    }

    func handleRemotePushFromHost(payload: [String: Any]) {
        // Host notifications are hints; only the published iOS manifest decides availability.
        Task { await checkForUpdates() }
    }
    private func notifyIfNewVersion(_ manifest: RemoteVersionManifest) {
        let lastNotified = UserDefaults.standard.string(forKey: lastNotifiedVersionKey)
        let identity = "\(manifest.version):\(manifest.buildNumber ?? 0):\(manifest.commitSha ?? "")"
        guard lastNotified != identity else { return }
        UserDefaults.standard.set(identity, forKey: lastNotifiedVersionKey)
        NotificationManager.shared.notifyAppUpdateAvailable(
            version: manifest.version,
            commitMessage: manifest.commitMessage
        )
    }

    private func checkGitHubBuildInProgress() async {
        guard let url = URL(string: Self.mainCommitAPIURL) else { return }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: 8)
        req.setValue("WEP-iOS/\(currentVersion)", forHTTPHeaderField: "User-Agent")

        guard let (data, resp) = try? await session.data(for: req),
              let http = resp as? HTTPURLResponse, http.statusCode == 200,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let sha = json["sha"] as? String else {
            return
        }

        let shortSha = String(sha.prefix(7))
        let releasedSha = latestManifest?.commitSha ?? ""
        if !shortSha.isEmpty &&
           shortSha.caseInsensitiveCompare(releasedSha) != .orderedSame &&
           shortSha.caseInsensitiveCompare(currentCommitSha) != .orderedSame {
            isBuildingOnGitHub = true
        }
    }

    /// Attempts 1-tap handoff to an installed signer (SideStore / AltStore / TrollStore / Feather),
    /// or downloads WEP.ipa in-app for Share / AirDrop / Files / Sideloadly.
    func performBestOneTapUpdate() async {
        let ipaString = availableUpdate?.iosIpaUrl ?? latestManifest?.iosIpaUrl ?? Self.defaultIpaURL
        guard let encodedIpa = ipaString.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) else {
            return
        }

        for updater in detectedInstalledUpdaters {
            if let deepLink = URL(string: "\(updater.schemePrefix)\(encodedIpa)") {
                statusMessage = "Đang mở \(updater.rawValue) để cài bản mới..."
                await UIApplication.shared.open(deepLink)
                return
            }
        }

        // Otherwise download the .ipa directly inside WEP so user can share/install immediately
        await downloadIpaForShareSheet()
    }

    func openUpdaterDeepLink(_ updater: InstalledIosUpdater) {
        let ipaString = availableUpdate?.iosIpaUrl ?? latestManifest?.iosIpaUrl ?? Self.defaultIpaURL
        guard let encoded = ipaString.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed),
              let url = URL(string: "\(updater.schemePrefix)\(encoded)") else {
            return
        }
        UIApplication.shared.open(url)
    }

    func openOtaManifestInstall() {
        let manifestStr = availableUpdate?.iosManifestUrl ?? latestManifest?.iosManifestUrl ?? Self.defaultManifestPlistURL
        guard let encoded = manifestStr.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed),
              let url = URL(string: "itms-services://?action=download-manifest&url=\(encoded)") else {
            return
        }
        UIApplication.shared.open(url)
    }

    func downloadIpaForShareSheet() async {
        guard !isDownloadingIpa else { return }
        let ipaString = availableUpdate?.iosIpaUrl ?? latestManifest?.iosIpaUrl ?? Self.defaultIpaURL
        guard var components = URLComponents(string: ipaString) else { return }
        var query = components.queryItems ?? []
        query.append(URLQueryItem(name: "wepBuild", value: "\(latestManifest?.version ?? "latest")-\(latestManifest?.buildNumber ?? 0)"))
        components.queryItems = query
        guard let url = components.url else { return }

        isDownloadingIpa = true
        downloadProgress = 0
        statusMessage = "Đang tải WEP.ipa mới nhất từ GitHub..."

        do {
            let (tempFile, resp) = try await session.download(from: url)
            guard let http = resp as? HTTPURLResponse, (200...299).contains(http.statusCode) else {
                throw URLError(.badServerResponse)
            }
            let versionTag = availableUpdate?.version ?? latestManifest?.version ?? "latest"
            let dest = FileManager.default.temporaryDirectory.appendingPathComponent("WEP-v\(versionTag).ipa")
            try? FileManager.default.removeItem(at: dest)
            try FileManager.default.moveItem(at: tempFile, to: dest)
            downloadedIpaURL = dest
            downloadProgress = 1.0
            statusMessage = "Đã tải xong WEP-v\(versionTag).ipa — chọn ứng dụng cài đặt."
        } catch {
            statusMessage = "Tải WEP.ipa thất bại: \(error.localizedDescription)"
        }
        isDownloadingIpa = false
    }

    nonisolated static func isRemoteVersionNewer(
        remoteVersion: String,
        remoteBuild: Int?,
        currentVersion: String,
        currentBuild: Int,
        remoteCommit: String? = nil,
        currentCommit: String? = nil
    ) -> Bool {
        if let remoteCommit, let currentCommit,
           isSameReleaseCommit(remoteCommit, currentCommit) { return false }
        let rParts = parseVersionTuple(remoteVersion)
        let lParts = parseVersionTuple(currentVersion)

        let maxCount = max(rParts.count, lParts.count)
        for i in 0..<maxCount {
            let r = i < rParts.count ? rParts[i] : 0
            let l = i < lParts.count ? lParts[i] : 0
            if r != l { return r > l }
        }

        if let rb = remoteBuild, rb > currentBuild && currentBuild > 0 {
            return true
        }
        return false
    }

    nonisolated private static func isSameReleaseCommit(_ lhs: String, _ rhs: String) -> Bool {
        let a = lhs.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let b = rhs.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let hex = CharacterSet(charactersIn: "0123456789abcdef")
        guard a.count >= 7, b.count >= 7,
              a.unicodeScalars.allSatisfy({ hex.contains($0) }),
              b.unicodeScalars.allSatisfy({ hex.contains($0) }) else { return false }
        return a.hasPrefix(b) || b.hasPrefix(a)
    }

    nonisolated private static func parseVersionTuple(_ raw: String) -> [Int] {
        let clean = raw
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "v", with: "", options: [.anchored, .caseInsensitive])
            .split(separator: "+").first.map(String.init) ?? ""
        return clean.split(separator: ".").map { Int($0) ?? 0 }
    }
}
