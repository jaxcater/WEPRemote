import Foundation
import Security
import UIKit

struct DeviceIdentity: Codable, Equatable {
    let deviceId: String
    var deviceName: String
}

enum KeychainStore {
    private static let service = "com.wep.remote.ios.secure"
    private static let identityAccount = "device.identity.v1"
    private static let profileAccount = "bound.host.profile.v1"

    static func loadOrCreateDeviceIdentity() -> DeviceIdentity {
        if let data = readData(account: identityAccount),
           let decoded = try? JSONDecoder().decode(DeviceIdentity.self, from: data),
           !decoded.deviceId.isEmpty {
            return decoded
        }

        let name = UIDevice.current.name.trimmingCharacters(in: .whitespacesAndNewlines)
        let identity = DeviceIdentity(
            deviceId: UUID().uuidString.lowercased(),
            deviceName: name.isEmpty ? "iPhone" : name
        )
        if let data = try? JSONEncoder().encode(identity) {
            saveData(data, account: identityAccount)
        }
        return identity
    }

    static func loadBoundProfile() -> HostProfile? {
        guard let data = readData(account: profileAccount) else { return nil }
        return try? JSONDecoder().decode(HostProfile.self, from: data)
    }

    static func saveBoundProfile(_ profile: HostProfile?) {
        guard let profile else {
            deleteData(account: profileAccount)
            return
        }
        if let data = try? JSONEncoder().encode(profile) {
            saveData(data, account: profileAccount)
        }
    }

    private static func readData(account: String) -> Data? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess else { return nil }
        return result as? Data
    }

    private static func saveData(_ data: Data, account: String) {
        let baseQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account
        ]
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlock
        ]
        let updateStatus = SecItemUpdate(baseQuery as CFDictionary, attributes as CFDictionary)
        if updateStatus == errSecItemNotFound {
            var addQuery = baseQuery
            addQuery[kSecValueData as String] = data
            addQuery[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlock
            SecItemAdd(addQuery as CFDictionary, nil)
        }
    }

    private static func deleteData(account: String) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account
        ]
        SecItemDelete(query as CFDictionary)
    }
}
