import CryptoKit
import Foundation
import Network

enum WEPError: LocalizedError {
    case notConfigured
    case invalidURL
    case hardLocked(String)
    case httpError(Int, String)
    case decodingError(String)

    var errorDescription: String? {
        switch self {
        case .notConfigured: return "No host paired. Scan QR code on WEP Host to hard-lock 1:1."
        case .invalidURL: return "Invalid host URL."
        case .hardLocked(let msg): return msg
        case .httpError(let code, let msg): return "HTTP \(code): \(msg)"
        case .decodingError(let msg): return "Response error: \(msg)"
        }
    }
}

enum RoutePreference: String, CaseIterable, Codable, Identifiable {
    case auto = "auto"
    case preferTunnel = "tunnel"
    case preferLan = "lan"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .auto: return "Auto (Smart LAN / Tailscale / Tunnel)"
        case .preferTunnel: return "Force Tunnel (4G / Remote)"
        case .preferLan: return "Prefer LAN (Home Wi-Fi)"
        }
    }

    var shortLabel: String {
        switch self {
        case .auto: return "Auto"
        case .preferTunnel: return "Tunnel"
        case .preferLan: return "LAN"
        }
    }
}

@MainActor
final class WEPClient {
    private let apiSession: URLSession
    private let probeSession: URLSession
    private let wsSession: URLSession

    private var webSocketTask: URLSessionWebSocketTask?
    private var receiveTask: Task<Void, Never>?
    private var pingTask: Task<Void, Never>?
    private var supervisorTask: Task<Void, Never>?
    private var lanUpgradeTask: Task<Void, Never>?

    private var pathMonitor: NWPathMonitor?
    private let monitorQueue = DispatchQueue(label: "com.wep.remote.pathmonitor")
    private var lastNetworkSignature: String = ""
    private var pathChangeDebounceTask: Task<Void, Never>?
    private(set) var isCellularOnly: Bool = false

    let deviceIdentity: DeviceIdentity
    private var activeProfile: HostProfile?
    private var shouldMaintainConnection = false
    private var isCurrentlyConnected = false
    private var reconnectAttempt = 0
    private var connectionGeneration: UInt64 = 0
    private var lastInboundActivityAt: Date = .distantPast
    private var pingSeq: Int = 0
    private var lastRendezvousLookupAt: Date = .distantPast

    var routePreference: RoutePreference = .auto
    private(set) var activeBaseURL: String = ""
    private(set) var activeRouteLabel: String = "Disconnected"

    var onWebSocketEvent: ((String, [String: Any]) -> Void)?
    var onConnectionStateChange: ((Bool, String) -> Void)?
    var onProfileDiscoveredUpdate: ((HostProfile) -> Void)?

    init(deviceIdentity: DeviceIdentity? = nil) {
        self.deviceIdentity = deviceIdentity ?? KeychainStore.loadOrCreateDeviceIdentity()

        // waitsForConnectivity MUST be false so unreachable LAN IPs fail immediately
        // instead of hanging when on 4G/5G or an external Wi-Fi network.
        let apiCfg = URLSessionConfiguration.default
        apiCfg.timeoutIntervalForRequest = 14
        apiCfg.timeoutIntervalForResource = 90
        apiCfg.waitsForConnectivity = false
        apiCfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        self.apiSession = URLSession(configuration: apiCfg)

        let probeCfg = URLSessionConfiguration.ephemeral
        probeCfg.timeoutIntervalForRequest = 4
        probeCfg.timeoutIntervalForResource = 6
        probeCfg.waitsForConnectivity = false
        probeCfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        self.probeSession = URLSession(configuration: probeCfg)

        let wsCfg = URLSessionConfiguration.default
        wsCfg.timeoutIntervalForRequest = 15
        wsCfg.timeoutIntervalForResource = 0
        wsCfg.waitsForConnectivity = false
        wsCfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        self.wsSession = URLSession(configuration: wsCfg)

        startNetworkPathMonitor()
    }

    deinit {
        pathMonitor?.cancel()
    }

    nonisolated static func normalizeBaseURL(_ raw: String?, isTunnel: Bool) -> String {
        guard let raw else { return "" }
        var clean = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard !clean.isEmpty else { return "" }

        if !clean.lowercased().hasPrefix("http://") && !clean.lowercased().hasPrefix("https://") {
            if isTunnel || clean.lowercased().contains(".trycloudflare.com") {
                clean = "https://\(clean)"
            } else {
                clean = "http://\(clean)"
            }
        }
        return clean
    }

    private func startNetworkPathMonitor() {
        let monitor = NWPathMonitor()
        monitor.pathUpdateHandler = { [weak self] path in
            let usesWifi = path.usesInterfaceType(.wifi) || path.usesInterfaceType(.wiredEthernet)
            let usesCell = path.usesInterfaceType(.cellular)
            let cellularOnly = usesCell && !usesWifi
            let ifaces = path.availableInterfaces.map(\.name).joined(separator: ",")
            let sig = "\(path.status)-wifi:\(usesWifi)-cell:\(usesCell)-\(ifaces)"

            Task { @MainActor [weak self] in
                guard let self else { return }
                self.isCellularOnly = cellularOnly
                let previousSig = self.lastNetworkSignature
                self.lastNetworkSignature = sig

                guard !previousSig.isEmpty, previousSig != sig else { return }
                guard self.shouldMaintainConnection, self.activeProfile != nil else { return }

                self.pathChangeDebounceTask?.cancel()
                self.pathChangeDebounceTask = Task { @MainActor [weak self] in
                    try? await Task.sleep(nanoseconds: 500_000_000)
                    guard !Task.isCancelled, let self else { return }
                    await self.handleNetworkTransition()
                }
            }
        }
        monitor.start(queue: monitorQueue)
        self.pathMonitor = monitor
    }

    private func handleNetworkTransition() async {
        guard shouldMaintainConnection, let profile = activeProfile else { return }
        reconnectAttempt = 0

        // Make-before-break: probe new route while existing socket stays up if healthy
        if let resolved = try? await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: false) {
            if resolved.baseURL != activeBaseURL || !isCurrentlyConnected {
                await openWebSocketAndConfirm(baseURL: resolved.baseURL, routeLabel: resolved.routeLabel, profile: profile)
                return
            }
        }

        // If current socket is still alive, verify with fast ping; otherwise let supervisor reconnect immediately
        if let task = webSocketTask {
            let pingFailed = await sendPingWithTimeout(task: task, timeoutSeconds: 2.0)
            if !pingFailed { return }
        }

        markDisconnectedAndEnsureSupervisor(statusLabel: "Switching...")
    }

    func updateActiveProfile(_ profile: HostProfile) {
        self.activeProfile = profile
    }

    func resolveAndConnect(profile: HostProfile) async throws {
        activeProfile = profile
        shouldMaintainConnection = true
        reconnectAttempt = 0

        do {
            let resolved = try await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true)
            let latestProfile = activeProfile ?? profile
            let connected = await openWebSocketAndConfirm(
                baseURL: resolved.baseURL,
                routeLabel: resolved.routeLabel,
                profile: latestProfile
            )
            if !connected {
                markDisconnectedAndEnsureSupervisor(statusLabel: "Reconnecting...")
                throw WEPError.httpError(0, "WebSocket handshake could not be confirmed.")
            }
        } catch {
            // CRITICAL: keep supervisor alive so it auto-recovers even if launch probe failed!
            ensureSupervisorRunning()
            throw error
        }
    }

    func disconnectWebSocket() {
        shouldMaintainConnection = false
        supervisorTask?.cancel()
        supervisorTask = nil
        lanUpgradeTask?.cancel()
        lanUpgradeTask = nil
        pathChangeDebounceTask?.cancel()
        pathChangeDebounceTask = nil
        teardownSocketOnly()
        isCurrentlyConnected = false
        activeRouteLabel = "Disconnected"
        onConnectionStateChange?(false, "Disconnected")
    }

    func verifyOrReconnectOnWake() async {
        guard shouldMaintainConnection, let profile = activeProfile else { return }

        if isCurrentlyConnected,
           let task = webSocketTask,
           Date().timeIntervalSince(lastInboundActivityAt) < 12 {
            let failed = await sendPingWithTimeout(task: task, timeoutSeconds: 2.0)
            if !failed {
                return
            }
        }

        reconnectAttempt = 0
        if (try? await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true)) != nil {
            let latest = activeProfile ?? profile
            let ok = await openWebSocketAndConfirm(baseURL: activeBaseURL, routeLabel: activeRouteLabel, profile: latest)
            if ok { return }
        }

        markDisconnectedAndEnsureSupervisor(statusLabel: "Reconnecting...")
    }

    // MARK: - Multi-Path + Encrypted Rendezvous Route Resolution

    @discardableResult
    func resolveReachableBaseURL(
        profile: HostProfile,
        allowRendezvousFallback: Bool = true
    ) async throws -> (baseURL: String, routeLabel: String) {
        if let direct = await probeProfileCandidates(profile: profile) {
            activeBaseURL = direct.baseURL
            activeRouteLabel = direct.routeLabel
            return direct
        }

        // If all saved URLs are unreachable (e.g. PC restarted and Quick Tunnel got a new URL),
        // fetch AES-256-GCM encrypted locator beacon from Rendezvous topic!
        if allowRendezvousFallback,
           let topic = profile.rendezvousTopic, !topic.isEmpty,
           let secret = profile.rendezvousSecret, !secret.isEmpty,
           Date().timeIntervalSince(lastRendezvousLookupAt) > 4 {
            lastRendezvousLookupAt = Date()
            if let beacon = await fetchEncryptedRendezvousBeacon(topic: topic, secret: secret) {
                var updated = profile
                var changed = false

                let newTunnel = Self.normalizeBaseURL(beacon.tunnelUrl, isTunnel: true)
                let newLan = Self.normalizeBaseURL(beacon.lanUrl, isTunnel: false)
                let newTailscale = Self.normalizeBaseURL(beacon.tailscaleUrl, isTunnel: false)

                if !newTunnel.isEmpty, newTunnel != updated.tunnelUrl {
                    updated.tunnelUrl = newTunnel
                    changed = true
                }
                if !newLan.isEmpty, newLan != updated.lanUrl {
                    updated.lanUrl = newLan
                    changed = true
                }
                if !newTailscale.isEmpty, newTailscale != updated.tailscaleUrl {
                    updated.tailscaleUrl = newTailscale
                    changed = true
                }
                if let list = beacon.lanUrls, !list.isEmpty {
                    let normList = list.map { Self.normalizeBaseURL($0, isTunnel: false) }.filter { !$0.isEmpty }
                    if !normList.isEmpty, normList != updated.lanUrls {
                        updated.lanUrls = normList
                        changed = true
                    }
                }

                if changed {
                    activeProfile = updated
                    onProfileDiscoveredUpdate?(updated)
                }

                if let recovered = await probeProfileCandidates(profile: updated) {
                    activeBaseURL = recovered.baseURL
                    activeRouteLabel = recovered.routeLabel
                    return recovered
                }
            }
        }

        let fallback = Self.normalizeBaseURL(profile.tunnelUrl, isTunnel: true)
        activeBaseURL = fallback.isEmpty ? Self.normalizeBaseURL(profile.lanUrl, isTunnel: false) : fallback
        activeRouteLabel = "Offline"
        throw WEPError.httpError(0, "Could not reach Windows host via LAN, Tailscale, or Tunnel.")
    }

    private func probeProfileCandidates(profile: HostProfile) async -> (baseURL: String, routeLabel: String)? {
        var lanCandidates: [String] = []
        let primaryLan = Self.normalizeBaseURL(profile.lanUrl, isTunnel: false)
        if !primaryLan.isEmpty { lanCandidates.append(primaryLan) }
        for item in profile.lanUrls ?? [] {
            let norm = Self.normalizeBaseURL(item, isTunnel: false)
            if !norm.isEmpty && !lanCandidates.contains(norm) {
                lanCandidates.append(norm)
            }
        }

        let tailscale = Self.normalizeBaseURL(profile.tailscaleUrl, isTunnel: false)
        let tunnel = Self.normalizeBaseURL(profile.tunnelUrl, isTunnel: true)

        if routePreference == .preferTunnel || isCellularOnly {
            if !tunnel.isEmpty, await probeHealth(baseURL: tunnel, profile: profile, timeout: 6.5) {
                return (tunnel, "Tunnel")
            }
            if !tailscale.isEmpty, await probeHealth(baseURL: tailscale, profile: profile, timeout: 2.5) {
                return (tailscale, "Tailscale")
            }
            if !isCellularOnly {
                for lan in lanCandidates {
                    if await probeHealth(baseURL: lan, profile: profile, timeout: 1.0) {
                        return (lan, "LAN")
                    }
                }
            }
            return nil
        }

        if routePreference == .preferLan {
            if !isCellularOnly {
                for lan in lanCandidates {
                    if await probeHealth(baseURL: lan, profile: profile, timeout: 1.3) {
                        return (lan, "LAN")
                    }
                }
            }
            if !tailscale.isEmpty, await probeHealth(baseURL: tailscale, profile: profile, timeout: 2.2) {
                return (tailscale, "Tailscale")
            }
            if !tunnel.isEmpty, await probeHealth(baseURL: tunnel, profile: profile, timeout: 6.5) {
                return (tunnel, "Tunnel")
            }
            return nil
        }

        // Smart Auto: race LAN + Tailscale + Tunnel in parallel, with a 180ms grace window so LAN wins if at home!
        return await raceRoutes(lanCandidates: lanCandidates, tailscale: tailscale, tunnel: tunnel, profile: profile)
    }

    private func raceRoutes(
        lanCandidates: [String],
        tailscale: String,
        tunnel: String,
        profile: HostProfile
    ) async -> (baseURL: String, routeLabel: String)? {
        await withTaskGroup(of: (String, String, Int, Bool).self) { group in
            for lan in lanCandidates {
                group.addTask {
                    let ok = await self.probeHealth(baseURL: lan, profile: profile, timeout: 1.15)
                    return (lan, "LAN", 1, ok)
                }
            }
            if !tailscale.isEmpty {
                group.addTask {
                    let ok = await self.probeHealth(baseURL: tailscale, profile: profile, timeout: 2.4)
                    return (tailscale, "Tailscale", 2, ok)
                }
            }
            if !tunnel.isEmpty {
                group.addTask {
                    let ok = await self.probeHealth(baseURL: tunnel, profile: profile, timeout: 6.5)
                    return (tunnel, "Tunnel", 3, ok)
                }
            }

            var bestRemote: (String, String, Int)?
            for await (url, label, priority, ok) in group {
                guard ok else { continue }
                if priority == 1 {
                    group.cancelAll()
                    return (url, label)
                }

                if bestRemote == nil || priority < bestRemote!.2 {
                    bestRemote = (url, label, priority)
                }

                // If Tunnel or Tailscale wins first while LAN probe might still be in flight,
                // give LAN 180ms to finish if on Wi-Fi, otherwise return right away.
                if !lanCandidates.isEmpty && !isCellularOnly {
                    try? await Task.sleep(nanoseconds: 180_000_000)
                }
                if let chosen = bestRemote {
                    group.cancelAll()
                    return (chosen.0, chosen.1)
                }
            }

            return bestRemote.map { ($0.0, $0.1) }
        }
    }

    private func probeHealth(baseURL: String, profile: HostProfile, timeout: TimeInterval) async -> Bool {
        let clean = baseURL.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard let url = URL(string: "\(clean)/api/health") else { return false }

        return await withTaskGroup(of: Bool.self) { group in
            group.addTask { [probeSession, deviceIdentity] in
                var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: timeout)
                req.setValue("Bearer \(profile.token)", forHTTPHeaderField: "Authorization")
                req.setValue(deviceIdentity.deviceId, forHTTPHeaderField: "X-WEP-Device-Id")
                req.setValue(deviceIdentity.deviceName, forHTTPHeaderField: "X-WEP-Device-Name")
                if let sec = profile.deviceSecret, !sec.isEmpty {
                    req.setValue(sec, forHTTPHeaderField: "X-WEP-Device-Secret")
                }

                do {
                    let (data, resp) = try await probeSession.data(for: req)
                    guard let http = resp as? HTTPURLResponse, http.statusCode == 200 else { return false }
                    let health = try JSONDecoder().decode(HealthResponse.self, from: data)
                    return health.ok && (health.authenticated ?? false)
                } catch {
                    return false
                }
            }
            group.addTask {
                let ns = UInt64(max(0.25, timeout) * 1_000_000_000)
                try? await Task.sleep(nanoseconds: ns)
                return false
            }

            let first = await group.next() ?? false
            group.cancelAll()
            return first
        }
    }

    // MARK: - Encrypted Rendezvous Locator (AES-256-GCM)

    private func fetchEncryptedRendezvousBeacon(topic: String, secret: String) async -> RendezvousBeaconPayload? {
        guard let url = URL(string: "https://ntfy.sh/\(topic)/json?poll=1&since=12h") else { return nil }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: 8.0)

        do {
            let (data, resp) = try await probeSession.data(for: req)
            guard let http = resp as? HTTPURLResponse, http.statusCode == 200,
                  let text = String(data: data, encoding: .utf8) else {
                return nil
            }

            let lines = text.split(separator: "\n")
            for line in lines.reversed() {
                guard let lineData = line.data(using: .utf8),
                      let obj = try? JSONSerialization.jsonObject(with: lineData) as? [String: Any],
                      let msg = obj["message"] as? String,
                      msg.hasPrefix("WEP1:") else {
                    continue
                }
                if let decoded = Self.decryptRendezvousEnvelope(msg, secret: secret) {
                    return decoded
                }
            }
        } catch {
            return nil
        }
        return nil
    }

    nonisolated static func decryptRendezvousEnvelope(_ envelope: String, secret: String) -> RendezvousBeaconPayload? {
        guard envelope.hasPrefix("WEP1:") else { return nil }
        let b64 = String(envelope.dropFirst("WEP1:".count))
        guard let combined = Data(base64Encoded: b64), combined.count > 28 else { return nil }

        let keyMaterial = Data(("wep-rvz-key-v1:" + secret).utf8)
        let keyHash = SHA256.hash(data: keyMaterial)
        let key = SymmetricKey(data: keyHash)

        do {
            let sealedBox = try AES.GCM.SealedBox(combined: combined)
            let plainData = try AES.GCM.open(sealedBox, using: key)
            return try JSONDecoder().decode(RendezvousBeaconPayload.self, from: plainData)
        } catch {
            return nil
        }
    }

    // MARK: - Make-Before-Break WebSocket + Heartbeat + Permanent Supervisor

    @discardableResult
    private func openWebSocketAndConfirm(
        baseURL: String,
        routeLabel: String,
        profile: HostProfile
    ) async -> Bool {
        let wsScheme = baseURL.hasPrefix("https://")
            ? "wss://" + baseURL.dropFirst("https://".count)
            : (baseURL.hasPrefix("http://") ? "ws://" + baseURL.dropFirst("http://".count) : "wss://\(baseURL)")

        guard var comps = URLComponents(string: "\(wsScheme)/ws") else { return false }
        var items = [
            URLQueryItem(name: "token", value: profile.token),
            URLQueryItem(name: "deviceId", value: deviceIdentity.deviceId),
            URLQueryItem(name: "deviceName", value: deviceIdentity.deviceName)
        ]
        if let sec = profile.deviceSecret, !sec.isEmpty {
            items.append(URLQueryItem(name: "deviceSecret", value: sec))
        }
        comps.queryItems = items
        guard let wsURL = comps.url else { return false }

        var req = URLRequest(url: wsURL)
        applyAuthHeaders(to: &req, token: profile.token, deviceSecret: profile.deviceSecret)

        let candidateTask = wsSession.webSocketTask(with: req)
        candidateTask.resume()

        // Confirm real handshake by reading the first message (host.connected) with a 7s timeout!
        let firstMessage: URLSessionWebSocketTask.Message? = await withTaskGroup(of: URLSessionWebSocketTask.Message?.self) { group in
            group.addTask {
                try? await candidateTask.receive()
            }
            group.addTask {
                try? await Task.sleep(nanoseconds: 7_000_000_000)
                return nil
            }
            let first = await group.next() ?? nil
            group.cancelAll()
            return first
        }

        guard let firstMessage else {
            candidateTask.cancel(with: .goingAway, reason: nil)
            return false
        }

        // Handshake succeeded! Swap out old socket cleanly (make-before-break)
        teardownSocketOnly()
        connectionGeneration &+= 1
        let gen = connectionGeneration

        self.webSocketTask = candidateTask
        self.activeBaseURL = baseURL
        self.activeRouteLabel = routeLabel
        self.lastInboundActivityAt = Date()
        self.reconnectAttempt = 0
        self.isCurrentlyConnected = true

        handleSocketMessage(firstMessage)
        onConnectionStateChange?(true, routeLabel)

        startHeartbeatAndReceiveLoops(task: candidateTask, generation: gen)
        startLanUpgradeMonitorIfNeeded(generation: gen)
        return true
    }

    private func startHeartbeatAndReceiveLoops(task: URLSessionWebSocketTask, generation: UInt64) {
        pingTask = Task { [weak self, weak task] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 12_000_000_000)
                guard !Task.isCancelled,
                      let self,
                      let task,
                      self.connectionGeneration == generation,
                      self.webSocketTask === task else {
                    break
                }

                let failed = await self.sendPingWithTimeout(task: task, timeoutSeconds: 6.0)
                if failed {
                    if self.connectionGeneration == generation {
                        self.markDisconnectedAndEnsureSupervisor(statusLabel: "Reconnecting...")
                    }
                    break
                }
            }
        }

        receiveTask = Task { [weak self, weak task] in
            while !Task.isCancelled {
                do {
                    guard let task else { break }
                    let message = try await task.receive()
                    guard let self, self.connectionGeneration == generation else { break }
                    self.lastInboundActivityAt = Date()
                    self.handleSocketMessage(message)
                } catch {
                    if !Task.isCancelled, let self, self.connectionGeneration == generation {
                        self.markDisconnectedAndEnsureSupervisor(statusLabel: "Reconnecting...")
                    }
                    break
                }
            }
        }
    }

    private func startLanUpgradeMonitorIfNeeded(generation: UInt64) {
        lanUpgradeTask?.cancel()
        lanUpgradeTask = nil

        guard activeRouteLabel == "Tunnel", routePreference == .auto, !isCellularOnly else { return }

        lanUpgradeTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 45_000_000_000)
                guard !Task.isCancelled,
                      let self,
                      self.connectionGeneration == generation,
                      self.shouldMaintainConnection,
                      self.activeRouteLabel == "Tunnel",
                      self.routePreference == .auto,
                      !self.isCellularOnly,
                      let profile = self.activeProfile else {
                    break
                }

                let primaryLan = Self.normalizeBaseURL(profile.lanUrl, isTunnel: false)
                if !primaryLan.isEmpty, await self.probeHealth(baseURL: primaryLan, profile: profile, timeout: 1.0) {
                    _ = await self.openWebSocketAndConfirm(baseURL: primaryLan, routeLabel: "LAN", profile: profile)
                    break
                }
            }
        }
    }

    private func teardownSocketOnly() {
        pingTask?.cancel()
        pingTask = nil
        receiveTask?.cancel()
        receiveTask = nil
        lanUpgradeTask?.cancel()
        lanUpgradeTask = nil
        webSocketTask?.cancel(with: .normalClosure, reason: nil)
        webSocketTask = nil
    }

    private func markDisconnectedAndEnsureSupervisor(statusLabel: String) {
        teardownSocketOnly()
        isCurrentlyConnected = false
        activeRouteLabel = statusLabel
        onConnectionStateChange?(false, statusLabel)
        ensureSupervisorRunning()
    }

    private func ensureSupervisorRunning() {
        guard shouldMaintainConnection, activeProfile != nil else { return }
        if let existing = supervisorTask, !existing.isCancelled {
            return
        }

        supervisorTask = Task { [weak self] in
            guard let self else { return }
            defer { self.supervisorTask = nil }

            while !Task.isCancelled && self.shouldMaintainConnection {
                if self.isCurrentlyConnected && self.webSocketTask != nil {
                    return
                }

                let attempt = min(self.reconnectAttempt, 4)
                let delaySeconds: Double = attempt == 0 ? 0.5 : min(Double(1 << attempt), 8.0)
                self.reconnectAttempt += 1

                try? await Task.sleep(nanoseconds: UInt64(delaySeconds * 1_000_000_000))
                if Task.isCancelled || !self.shouldMaintainConnection { return }

                guard let profile = self.activeProfile else { return }
                if let resolved = try? await self.resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true) {
                    let latest = self.activeProfile ?? profile
                    let connected = await self.openWebSocketAndConfirm(
                        baseURL: resolved.baseURL,
                        routeLabel: resolved.routeLabel,
                        profile: latest
                    )
                    if connected {
                        return
                    }
                }
            }
        }
    }

    private func sendPingWithTimeout(task: URLSessionWebSocketTask, timeoutSeconds: TimeInterval) async -> Bool {
        pingSeq &+= 1
        let expectedSeq = pingSeq
        let sentBefore = lastInboundActivityAt

        // Send application-level JSON ping (verifies end-to-end Kestrel + Cloudflare path, not just local socket!)
        let pingPayload = "{\"type\":\"ping\",\"seq\":\(expectedSeq)}"
        do {
            try await task.send(.string(pingPayload))
        } catch {
            return true
        }

        // Wait up to timeoutSeconds for any inbound message (e.g. pong)
        let deadline = Date().addingTimeInterval(timeoutSeconds)
        while Date() < deadline {
            if Task.isCancelled || webSocketTask !== task { return true }
            if lastInboundActivityAt > sentBefore {
                return false
            }
            try? await Task.sleep(nanoseconds: 150_000_000)
        }
        return lastInboundActivityAt <= sentBefore
    }

    private func handleSocketMessage(_ message: URLSessionWebSocketTask.Message) {
        switch message {
        case .string(let text):
            handleRawWsMessage(text)
        case .data(let data):
            if let text = String(data: data, encoding: .utf8) {
                handleRawWsMessage(text)
            }
        @unknown default:
            break
        }
    }

    private func handleRawWsMessage(_ text: String) {
        guard let data = text.data(using: .utf8),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = json["type"] as? String else {
            return
        }
        let payload = json["payload"] as? [String: Any] ?? [:]
        onWebSocketEvent?(type, payload)
    }

    // MARK: - Pairing Claim & REST API

    func claimPair(profile: HostProfile) async throws -> PairClaimResponse {
        activeProfile = profile
        let resolved = try await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true)
        activeBaseURL = resolved.baseURL
        activeRouteLabel = resolved.routeLabel

        let body: [String: Any] = [
            "deviceId": deviceIdentity.deviceId,
            "deviceName": deviceIdentity.deviceName
        ]
        return try await request(
            path: "/api/pair/claim",
            method: "POST",
            jsonBody: body,
            token: profile.token,
            allowFailoverRetry: false
        )
    }

    func getUpdateStatus(check: Bool = true, token: String) async throws -> HostUpdateStatusResponse {
        try await request(path: "/api/update/status?check=\(check)", token: token)
    }

    func applyHostUpdate(token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/update/apply-host", method: "POST", jsonBody: [:], token: token)
    }

    func prepareIosUpdateOnPc(token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/update/prepare-ios", method: "POST", jsonBody: [:], token: token)
    }

    func getInfo(token: String) async throws -> HostInfoResponse {
        try await request(path: "/api/info", token: token)
    }

    func getCursorLive(token: String) async throws -> CursorLiveState {
        try await request(path: "/api/cursor/live", token: token)
    }

    func openInCursor(path: String, line: Int? = nil, token: String) async throws -> GenericActionResponse {
        var body: [String: Any] = ["path": path]
        if let line { body["line"] = line }
        return try await request(path: "/api/cursor/open", method: "POST", jsonBody: body, token: token)
    }

    func listExtensions(token: String) async throws -> [ExtensionItem] {
        try await request(path: "/api/extensions", token: token)
    }

    func installExtension(id: String, source: String = "cursor", token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/extensions/install", method: "POST", jsonBody: ["id": id, "source": source], token: token)
    }

    func uninstallExtension(id: String, source: String, token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/extensions/uninstall", method: "POST", jsonBody: ["id": id, "source": source], token: token)
    }

    func updateExtensions(token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/extensions/update", method: "POST", jsonBody: [:], token: token)
    }

    func togglePlugin(id: String, enable: Bool, token: String) async throws -> GenericActionResponse {
        try await request(path: "/api/extensions/plugin-toggle", method: "POST", jsonBody: ["id": id, "source": "antigravity", "enable": enable], token: token)
    }

    func listCodexThreads(token: String) async throws -> [CodexThreadSummary] {
        try await request(path: "/api/codex/threads", token: token)
    }

    func importCodexThread(threadId: String, title: String?, workspacePath: String?, model: String, effort: String, token: String) async throws -> SessionRecord {
        var body: [String: Any] = ["threadId": threadId, "model": model, "effort": effort]
        if let title { body["title"] = title }
        if let workspacePath { body["workspacePath"] = workspacePath }
        return try await request(path: "/api/codex/import", method: "POST", jsonBody: body, token: token)
    }

    func listSessions(token: String) async throws -> [SessionRecord] {
        try await request(path: "/api/sessions", token: token)
    }

    func createSession(engine: String, workspacePath: String, model: String, effort: String, mode: String, token: String) async throws -> SessionRecord {
        let body: [String: Any] = [
            "engine": engine,
            "workspacePath": workspacePath,
            "model": model,
            "effort": effort,
            "mode": mode
        ]
        return try await request(path: "/api/sessions", method: "POST", jsonBody: body, token: token)
    }

    func deleteSession(id: String, token: String) async throws {
        let _: [String: Bool] = try await request(path: "/api/sessions/\(id)", method: "DELETE", token: token)
    }

    func getDrives(token: String) async throws -> [FsDriveItem] {
        try await request(path: "/api/fs/drives", token: token)
    }

    func listDirectory(path: String?, hidden: Bool = false, token: String) async throws -> FsListResponse {
        var query = "?hidden=\(hidden)"
        if let path, let encoded = path.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            query += "&path=\(encoded)"
        }
        return try await request(path: "/api/fs/list\(query)", token: token)
    }

    func searchFiles(root: String, query: String, token: String) async throws -> [FsEntryItem] {
        let er = root.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let eq = query.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        return try await request(path: "/api/fs/search?root=\(er)&q=\(eq)", token: token)
    }

    func readFile(path: String, token: String) async throws -> FileContentResponse {
        let ep = path.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        return try await request(path: "/api/fs/read?path=\(ep)", token: token)
    }

    func writeFile(path: String, content: String, token: String) async throws -> FileContentResponse {
        let body: [String: Any] = ["path": path, "content": content]
        return try await request(path: "/api/fs/write", method: "POST", jsonBody: body, token: token)
    }

    func createItem(path: String, isDirectory: Bool, token: String) async throws {
        let body: [String: Any] = ["path": path, "isDirectory": isDirectory]
        let _: [String: AnyCodable] = try await request(path: "/api/fs/create", method: "POST", jsonBody: body, token: token)
    }

    func deleteItem(path: String, token: String) async throws {
        let ep = path.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let _: [String: AnyCodable] = try await request(path: "/api/fs/item?path=\(ep)", method: "DELETE", token: token)
    }

    func pinWorkspace(path: String, token: String) async throws {
        let body: [String: Any] = ["path": path, "isDirectory": true]
        let _: [String: AnyCodable] = try await request(path: "/api/workspace/pin", method: "POST", jsonBody: body, token: token)
    }

    func gitStatus(cwd: String, token: String) async throws -> GitStatusResponse {
        let ec = cwd.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        return try await request(path: "/api/git/status?cwd=\(ec)", token: token)
    }

    func gitDiff(cwd: String, file: String?, token: String) async throws -> String {
        let ec = cwd.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        var url = "/api/git/diff?cwd=\(ec)"
        if let file, let ef = file.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) {
            url += "&file=\(ef)"
        }
        let resp: GitDiffResponse = try await request(path: url, token: token)
        return resp.diff
    }

    func execTerminal(cwd: String, command: String, token: String) async throws -> TerminalExecResponse {
        let body: [String: Any] = ["cwd": cwd, "command": command, "timeoutSeconds": 90]
        return try await request(path: "/api/terminal/exec", method: "POST", jsonBody: body, token: token)
    }

    @discardableResult
    func startAgent(
        sessionId: String?,
        engine: String,
        workspacePath: String,
        prompt: String,
        model: String,
        effort: String,
        mode: String,
        skipPermissions: Bool,
        attachedFiles: [String],
        token: String
    ) async throws -> AgentStartResponse {
        var body: [String: Any] = [
            "engine": engine,
            "workspacePath": workspacePath,
            "prompt": prompt,
            "model": model,
            "effort": effort,
            "mode": mode,
            "skipPermissions": skipPermissions,
            "attachedFiles": attachedFiles
        ]
        if let sessionId { body["sessionId"] = sessionId }
        return try await request(path: "/api/agent/start", method: "POST", jsonBody: body, token: token)
    }

    func cancelAgent(sessionId: String, clearQueue: Bool = false, token: String) async throws {
        let es = sessionId.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let _: [String: AnyCodable] = try await request(
            path: "/api/agent/cancel?sessionId=\(es)&clearQueue=\(clearQueue)",
            method: "POST",
            token: token
        )
    }

    func cancelTurn(sessionId: String, turnId: String, token: String) async throws {
        let es = sessionId.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let et = turnId.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
        let _: [String: AnyCodable] = try await request(
            path: "/api/agent/cancel-turn?sessionId=\(es)&turnId=\(et)",
            method: "POST",
            token: token
        )
    }

    func managerAccounts(token: String) async throws -> ManagerAccountsResponse {
        try await request(path: "/api/antigravity/accounts", token: token)
    }

    func switchManagerAccount(id: String, token: String) async throws -> ManagerAccountsResponse {
        try await request(path: "/api/antigravity/accounts/switch", method: "POST",
                          jsonBody: ["accountId": id], token: token, allowFailoverRetry: false)
    }

    func uploadImage(_ data: Data, workspace: String, token: String) async throws -> String {
        let response: ImageUploadResponse = try await request(path: "/api/attachments/image", method: "POST",
            jsonBody: ["workspacePath": workspace, "base64": data.base64EncodedString()], token: token)
        return response.path
    }

    private func applyAuthHeaders(to req: inout URLRequest, token: String, deviceSecret: String?) {
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        req.setValue(deviceIdentity.deviceId, forHTTPHeaderField: "X-WEP-Device-Id")
        req.setValue(deviceIdentity.deviceName, forHTTPHeaderField: "X-WEP-Device-Name")
        if let deviceSecret, !deviceSecret.isEmpty {
            req.setValue(deviceSecret, forHTTPHeaderField: "X-WEP-Device-Secret")
        }
    }

    private func request<T: Decodable>(
        path: String,
        method: String = "GET",
        jsonBody: [String: Any]? = nil,
        token: String,
        allowFailoverRetry: Bool = true
    ) async throws -> T {
        if activeBaseURL.isEmpty, let profile = activeProfile {
            _ = try await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true)
        }

        do {
            return try await performSingleRequest(path: path, method: method, jsonBody: jsonBody, token: token)
        } catch let error as WEPError {
            throw error
        } catch {
            if allowFailoverRetry, let profile = activeProfile {
                let previousBase = activeBaseURL
                if let resolved = try? await resolveReachableBaseURL(profile: profile, allowRendezvousFallback: true) {
                    if resolved.baseURL != previousBase {
                        let latest = activeProfile ?? profile
                        _ = await openWebSocketAndConfirm(
                            baseURL: resolved.baseURL,
                            routeLabel: resolved.routeLabel,
                            profile: latest
                        )
                    }
                    return try await performSingleRequest(path: path, method: method, jsonBody: jsonBody, token: token)
                }
            }
            throw error
        }
    }

    private func performSingleRequest<T: Decodable>(
        path: String,
        method: String,
        jsonBody: [String: Any]?,
        token: String
    ) async throws -> T {
        guard !activeBaseURL.isEmpty, let url = URL(string: activeBaseURL + path) else {
            throw WEPError.invalidURL
        }

        var req = URLRequest(url: url)
        req.httpMethod = method
        req.timeoutInterval = (activeRouteLabel == "LAN") ? 5.0 : 16.0
        applyAuthHeaders(to: &req, token: token, deviceSecret: activeProfile?.deviceSecret)

        if let jsonBody {
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            req.httpBody = try JSONSerialization.data(withJSONObject: jsonBody)
        }

        let (data, resp) = try await apiSession.data(for: req)
        guard let http = resp as? HTTPURLResponse else {
            throw WEPError.httpError(0, "Invalid HTTP response")
        }

        if !(200...299).contains(http.statusCode) {
            let msg = (try? JSONSerialization.jsonObject(with: data) as? [String: Any])?["error"] as? String
                ?? String(data: data, encoding: .utf8)
                ?? "Unknown error"
            if http.statusCode == 403 {
                throw WEPError.hardLocked(msg)
            }
            throw WEPError.httpError(http.statusCode, msg)
        }

        do {
            return try JSONDecoder().decode(T.self, from: data)
        } catch {
            throw WEPError.decodingError(error.localizedDescription)
        }
    }
}

struct AnyCodable: Codable {}
