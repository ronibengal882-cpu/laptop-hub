import Foundation

/// What the app and its screen extension share: the code, the allowed computers and who is watching.
enum Store {
    static let d = UserDefaults(suiteName: "group.laptophub.app") ?? .standard
    private static let life: TimeInterval = 600

    static func newCode() {
        var g = SystemRandomNumberGenerator()
        d.set(String(format: "%08d", Int.random(in: 0..<100_000_000, using: &g)), forKey: "code")
        d.set(Date().timeIntervalSince1970 + life, forKey: "until")
        d.set(0, forKey: "wrong")
    }
    static var expired: Bool {
        let left = d.double(forKey: "until") - Date().timeIntervalSince1970
        return left <= 0 || left > life // also after the clock was moved back
    }
    static var code: String {
        if d.string(forKey: "code") == nil || expired { newCode() }
        return d.string(forKey: "code") ?? ""
    }
    static var wrong: Int {
        get { d.integer(forKey: "wrong") }
        set { d.set(newValue, forKey: "wrong") }
    }
    /// Computer id -> its key, as base64.
    static var controllers: [String: String] {
        get { d.dictionary(forKey: "controllers") as? [String: String] ?? [:] }
        set { d.set(newValue, forKey: "controllers") }
    }
    /// The extension renews this every second while the screen is shared.
    static var sharing: Bool {
        get { abs(Date().timeIntervalSince1970 - d.double(forKey: "alive")) < 4 }
        set { d.set(newValue ? Date().timeIntervalSince1970 : 0, forKey: "alive") }
    }
    static var viewers: [String] {
        get { d.stringArray(forKey: "viewers") ?? [] }
        set { d.set(newValue, forKey: "viewers") }
    }
}

/// Files pass through folders that the app and its extension both see.
/// "shared": chosen by the person, the computer may copy them. "received": sent by the computer, the app moves them to its folder in Files.
enum Box {
    static func folder(_ name: String) -> URL {
        let base = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: "group.laptophub.app") ?? FileManager.default.temporaryDirectory
        let u = base.appendingPathComponent(name, isDirectory: true)
        try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
        return u
    }
    static func files(_ name: String) -> [URL] {
        let l = try? FileManager.default.contentsOfDirectory(at: folder(name), includingPropertiesForKeys: [.fileSizeKey], options: .skipsHiddenFiles)
        return (l ?? []).sorted { $0.lastPathComponent < $1.lastPathComponent }
    }
    static func size(_ u: URL) -> Int { (try? u.resourceValues(forKeys: [.fileSizeKey]))?.fileSize ?? 0 }
    /// Only the bare name is used, so a peer cannot choose another folder.
    static func safe(_ name: String) -> String {
        let last = name.replacingOccurrences(of: "\\", with: "/").components(separatedBy: "/").last ?? ""
        let n = String(last.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) && $0 != ":" }.map { Character($0) })
        if n.isEmpty || n.hasPrefix(".") { return "file_" + n }
        return n.count > 80 ? String(n.prefix(50) + n.suffix(30)) : n
    }
    /// A free name in the folder; nothing is ever overwritten.
    static func free(_ dir: URL, _ name: String) -> URL {
        var u = dir.appendingPathComponent(name), i = 2
        while FileManager.default.fileExists(atPath: u.path) { u = dir.appendingPathComponent("(\(i)) " + name); i += 1 }
        return u
    }
}

func addresses() -> [String] {
    var list: UnsafeMutablePointer<ifaddrs>?
    guard getifaddrs(&list) == 0 else { return [] }
    defer { freeifaddrs(list) }
    var found: [String] = []
    var at = list
    while let i = at {
        at = i.pointee.ifa_next
        guard let a = i.pointee.ifa_addr, a.pointee.sa_family == UInt8(AF_INET) else { continue }
        let name = String(cString: i.pointee.ifa_name)
        guard name.hasPrefix("en") || name.hasPrefix("utun") else { continue } // Wi-Fi and private networks
        var text = [CChar](repeating: 0, count: Int(NI_MAXHOST))
        if getnameinfo(a, socklen_t(a.pointee.sa_len), &text, socklen_t(text.count), nil, 0, NI_NUMERICHOST) == 0 { found.append(String(cString: text)) }
    }
    return found
}
