import CommonCrypto
import Foundation
import Security

func sha256(_ d: Data) -> Data {
    var o = [UInt8](repeating: 0, count: 32)
    d.withUnsafeBytes { _ = CC_SHA256($0.baseAddress, CC_LONG(d.count), &o) }
    return Data(o)
}
func hmac(_ key: Data, _ d: Data) -> Data {
    var o = [UInt8](repeating: 0, count: 32)
    key.withUnsafeBytes { k in d.withUnsafeBytes { CCHmac(CCHmacAlgorithm(kCCHmacAlgSHA256), k.baseAddress, key.count, $0.baseAddress, d.count, &o) } }
    return Data(o)
}
func codeKey(_ code: String, _ salt: Data) -> Data {
    var o = [UInt8](repeating: 0, count: 32)
    let s = [UInt8](salt)
    CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), code, code.utf8.count, s, s.count, CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), 200_000, &o, 32)
    return Data(o)
}
func randomBytes(_ n: Int) throws -> Data {
    var o = [UInt8](repeating: 0, count: n)
    guard SecRandomCopyBytes(kSecRandomDefault, n, &o) == errSecSuccess else { throw Broken.setup("random") }
    return Data(o)
}
func same(_ a: Data, _ b: Data) -> Bool {
    guard a.count == b.count else { return false }
    return zip(a, b).reduce(UInt8(0)) { $0 | ($1.0 ^ $1.1) } == 0
}

enum Broken: Error { case closed, message, setup(String) }

/// The device's own key and self-signed certificate, made once and kept in its keychain.
enum Identity {
    static func load() throws -> (SecIdentity, String) {
        if let i = try find() { return i }
        let label = "LaptopHub"
        var error: Unmanaged<CFError>?
        let attributes: [CFString: Any] = [
            kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeySizeInBits: 2048,
            kSecPrivateKeyAttrs: [kSecAttrIsPermanent: true, kSecAttrLabel: label, kSecAttrApplicationTag: Data("laptophub.key".utf8),
                                  kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly] as [CFString: Any]
        ]
        guard let key = SecKeyCreateRandomKey(attributes as CFDictionary, &error), let pub = SecKeyCopyPublicKey(key),
              let raw = SecKeyCopyExternalRepresentation(pub, &error) as Data? else { throw Broken.setup("key") }
        let der = try certificate(key, raw)
        guard let cert = SecCertificateCreateWithData(nil, der as CFData) else { throw Broken.setup("certificate") }
        let added = SecItemAdd([kSecClass: kSecClassCertificate, kSecValueRef: cert, kSecAttrLabel: label,
                                kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly] as CFDictionary, nil)
        guard added == errSecSuccess, let i = try find() else { throw Broken.setup("keychain \(added)") }
        return i
    }

    private static func find() throws -> (SecIdentity, String)? {
        var r: CFTypeRef?
        let s = SecItemCopyMatching([kSecClass: kSecClassIdentity, kSecAttrLabel: "LaptopHub", kSecReturnRef: true] as CFDictionary, &r)
        if s == errSecItemNotFound { return nil }
        guard s == errSecSuccess, let v = r else { throw Broken.setup("keychain \(s)") }
        let i = v as! SecIdentity
        var c: SecCertificate?
        guard SecIdentityCopyCertificate(i, &c) == errSecSuccess, let cert = c else { throw Broken.setup("certificate") }
        return (i, sha256(SecCertificateCopyData(cert) as Data).map { String(format: "%02X", $0) }.joined())
    }

    // iOS cannot make certificates, so the few fields of a plain one are written here (X.509 in DER)
    private static func der(_ tag: UInt8, _ body: Data) -> Data {
        var d = Data([tag])
        if body.count < 128 { d.append(UInt8(body.count)) } else {
            var n = body.count, bytes: [UInt8] = []
            while n > 0 { bytes.insert(UInt8(n & 255), at: 0); n >>= 8 }
            d.append(0x80 | UInt8(bytes.count))
            d.append(contentsOf: bytes)
        }
        return d + body
    }
    private static func oid(_ b: [UInt8]) -> Data { der(0x06, Data(b)) }

    private static func certificate(_ key: SecKey, _ pub: Data) throws -> Data {
        let null = Data([0x05, 0x00])
        let sha256rsa = der(0x30, oid([0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x0B]) + null)
        let rsa = der(0x30, oid([0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01]) + null)
        let name = der(0x30, der(0x31, der(0x30, oid([0x55, 0x04, 0x03]) + der(0x0C, Data("LaptopHub".utf8)))))
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(secondsFromGMT: 0)
        f.dateFormat = "yyMMddHHmmss'Z'"
        let day: TimeInterval = 86400
        let dates = der(0x30, der(0x17, Data(f.string(from: Date() - 2 * day).utf8)) + der(0x17, Data(f.string(from: Date() + 7300 * day).utf8)))
        var serial = try randomBytes(8)
        serial[serial.startIndex] = serial[serial.startIndex] & 0x7F | 0x40 // positive, no leading zero
        let body = der(0x30, der(0xA0, der(0x02, Data([2]))) + der(0x02, serial) + sha256rsa + name + dates + name + der(0x30, rsa + der(0x03, Data([0]) + pub)))
        var error: Unmanaged<CFError>?
        guard let sign = SecKeyCreateSignature(key, .rsaSignatureMessagePKCS1v15SHA256, body as CFData, &error) as Data? else { throw Broken.setup("signature") }
        return der(0x30, body + sha256rsa + der(0x03, Data([0]) + sign))
    }
}
