import SwiftUI

struct ManagerAccountsResponse: Decodable {
    let accounts: [ManagerAccount]
}

struct ManagerAccount: Decodable, Identifiable {
    let id: String
    let email: String
    let name: String
    let isCurrent: Bool
    let disabled: Bool
    let quotas: [ManagerQuota]
}

struct ManagerQuota: Decodable {
    let name: String
    let percentage: Double
}

struct ImageUploadResponse: Decodable { let path: String }

struct AntigravityAccountsView: View {
    @EnvironmentObject var appState: AppState
    @State private var accounts: [ManagerAccount] = []
    @State private var busy = false
    @State private var message: String?

    var body: some View {
        List {
            Section {
                Text("Chuyển tài khoản Antigravity đã đăng nhập trong Manager trên PC. Hãy chờ tác vụ đang chạy kết thúc trước khi chuyển.")
                    .font(.footnote)
                if let message { Text(message).foregroundStyle(.orange) }
                if busy { ProgressView("Đang kết nối Manager…") }
                if accounts.isEmpty && !busy {
                    Text("Chưa có tài khoản. Mở Antigravity Manager trên PC rồi tải lại.")
                }
            }
            ForEach(accounts) { account in
                Section {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(account.name.isEmpty ? account.email : account.name).font(.headline)
                        if !account.name.isEmpty { Text(account.email).font(.caption) }
                        ForEach(Array(account.quotas.enumerated()), id: \.offset) { _, quota in
                            Text("\(quota.name): \(Int(quota.percentage))%")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                    }
                    if account.isCurrent {
                        Label("Đang sử dụng", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                    } else {
                        Button(account.disabled ? "Tài khoản không khả dụng" : "Chuyển sang tài khoản này") {
                            Task { await load(switchTo: account.id) }
                        }
                        .disabled(busy || account.disabled || appState.sessions.contains(where: { $0.isRunning }))
                    }
                }
            }
        }
        .navigationTitle("Tài khoản Antigravity")
        .toolbar { Button("Tải lại") { Task { await load() } }.disabled(busy) }
        .task { await load() }
        .refreshable { await load() }
    }

    @MainActor private func load(switchTo id: String? = nil) async {
        guard !busy, let token = appState.activeProfile?.token else { return }
        busy = true
        message = nil
        defer { busy = false }
        do {
            let response: ManagerAccountsResponse
            if let id {
                response = try await appState.client.switchManagerAccount(id: id, token: token)
                message = "Đã yêu cầu chuyển tài khoản. Danh sách bên dưới phản ánh trạng thái từ Manager."
            } else {
                response = try await appState.client.managerAccounts(token: token)
            }
            accounts = response.accounts
        } catch { message = error.localizedDescription }
    }
}
