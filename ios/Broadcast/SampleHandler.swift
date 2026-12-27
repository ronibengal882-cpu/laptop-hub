import CoreImage
import CoreMedia
import ImageIO
import Network
import ReplayKit
import UIKit

/// iOS runs this while the person shares the screen. It answers the main computer with the same protocol as the other programs.
final class SampleHandler: RPBroadcastSampleHandler {
    private let screen = Screen()
    private var server: Server?
    private var clock: DispatchSourceTimer?

    override func broadcastStarted(withSetupInfo setupInfo: [String: NSObject]?) {
        do {
            Store.newCode()
            let s = try Server(screen) { [weak self] in self?.fail("לא הצלחתי להתחיל. כדאי לכבות ולהדליק את ה-Wi-Fi ולנסות שוב.") }
            server = s
            let t = DispatchSource.makeTimerSource(queue: .global())
            t.schedule(deadline: .now(), repeating: 1)
            t.setEventHandler { Store.sharing = true; Store.viewers = s.viewers }
            t.resume()
            clock = t
        } catch { fail("לא הצלחתי להתחיל: \(error)") }
    }
    private func fail(_ text: String) { finishBroadcastWithError(NSError(domain: "LaptopHub", code: 1, userInfo: [NSLocalizedDescriptionKey: text])) }
    override func broadcastPaused() { screen.clear() }
    override func broadcastFinished() {
        clock?.cancel()
        server?.stop()
        Store.viewers = []
        Store.sharing = false
    }
    override func processSampleBuffer(_ b: CMSampleBuffer, with type: RPSampleBufferType) { if type == .video { screen.keep(b) } }
}

/// The newest picture of the screen. iOS sends one only when something changes, so it is kept.
final class Screen {
    private let lock = NSLock(), context = CIContext(options: [.cacheIntermediates: false]) // the extension may use only 50 MB
    private var last: CMSampleBuffer?
    func keep(_ b: CMSampleBuffer) { lock.lock(); last = b; lock.unlock() }
    func clear() { lock.lock(); last = nil; lock.unlock() }

    func grab(_ width: Int, _ quality: Int) -> Data? {
        lock.lock()
        defer { lock.unlock() }
        guard let b = last, let pixels = CMSampleBufferGetImageBuffer(b) else { return nil }
        return autoreleasepool {
            var im = CIImage(cvPixelBuffer: pixels)
            if let o = CMGetAttachment(b, key: RPVideoSampleOrientationKey as CFString, attachmentModeOut: nil) as? NSNumber { im = im.oriented(forExifOrientation: o.int32Value) }
            let k = min(1, CGFloat(width) / im.extent.width, 1920 / max(im.extent.width, im.extent.height))
            if k < 1 { im = im.transformed(by: CGAffineTransform(scaleX: k, y: k)) }
            let q = CIImageRepresentationOption(rawValue: kCGImageDestinationLossyCompressionQuality as String)
            return context.jpegRepresentation(of: im, colorSpace: CGColorSpaceCreateDeviceRGB(), options: [q: CGFloat(quality) / 100])
        }
    }
}

struct Out {
    var d = Data()
    func raw(_ v: Data) -> Out { Out(d: d + v) }
    func bool(_ v: Bool) -> Out { raw(Data([v ? 1 : 0])) }
    func i32(_ v: Int) -> Out { raw(withUnsafeBytes(of: Int32(v).littleEndian) { Data($0) }) }
    func i64(_ v: Int) -> Out { raw(withUnsafeBytes(of: Int64(v).littleEndian) { Data($0) }) }
    func text(_ s: String) -> Out {
        let b = Data(s.utf8)
        var n = b.count, size = Data()
        while n >= 0x80 { size.append(UInt8(n & 0x7F | 0x80)); n >>= 7 }
        size.append(UInt8(n))
        return raw(size + b)
    }
}

struct In {
    let d: [UInt8]
    var at = 0
    init(_ v: Data) { d = [UInt8](v) }
    mutating func raw(_ n: Int) throws -> Data {
        guard n >= 0, n <= d.count - at else { throw Broken.message }
        defer { at += n }
        return Data(d[at..<at + n])
    }
    mutating func bool() throws -> Bool { try raw(1)[0] != 0 }
    mutating func i32() throws -> Int { Int(Int32(bitPattern: try raw(4).reversed().reduce(UInt32(0)) { $0 << 8 | UInt32($1) })) }
    mutating func i64() throws -> Int { Int(Int64(bitPattern: try raw(8).reversed().reduce(UInt64(0)) { $0 << 8 | UInt64($1) })) }
    mutating func text() throws -> String {
        var n = 0, shift = 0
        while true {
            guard shift <= 28 else { throw Broken.message }
            let c = Int(try raw(1)[0])
            n |= (c & 0x7F) << shift
            shift += 7
            if c < 0x80 { break }
        }
        guard let s = String(data: try raw(n), encoding: .utf8) else { throw Broken.message }
        return s
    }
}

/// One connection, read and written from its own thread.
final class Channel {
    let c: NWConnection
    var limit = 4096 // enough for everything except files
    init(_ c: NWConnection) { self.c = c }

    private func exact(_ n: Int) throws -> Data {
        if n == 0 { return Data() }
        let done = DispatchSemaphore(value: 0)
        var got: Data?
        c.receive(minimumIncompleteLength: n, maximumLength: n) { d, _, _, _ in got = d; done.signal() }
        done.wait()
        guard let d = got, d.count == n else { throw Broken.closed }
        return d
    }
    func read() throws -> (Int, In) {
        var h = In(try exact(5))
        let n = try h.i32(), kind = Int(try h.raw(1)[0])
        guard n >= 0, n <= limit else { throw Broken.message }
        return (kind, In(try exact(n)))
    }
    func part() throws -> (Int, Data) {
        var h = In(try exact(5))
        let n = try h.i32(), kind = Int(try h.raw(1)[0])
        guard n >= 0, n <= limit else { throw Broken.message }
        return (kind, try exact(n))
    }
    func expect(_ kind: Int) throws -> In {
        let (k, r) = try read()
        guard k == kind else { throw Broken.message }
        return r
    }
    func send(_ kind: Int, _ body: Data = Data()) throws {
        let done = DispatchSemaphore(value: 0)
        var bad = false
        c.send(content: Out().i32(body.count).raw(Data([UInt8(kind)])).raw(body).d, completion: .contentProcessed { bad = $0 != nil; done.signal() })
        done.wait()
        if bad { throw Broken.closed }
    }
}

final class Server {
    private enum Kind { static let hello = 1, challenge = 2, proof = 3, accept = 4, reject = 5, frame = 20, frameRequest = 21, frameSame = 22, unavailable = 23, list = 40, listResult = 41, get = 42, put = 43, ok = 44, data = 45, end = 46, error = 47, note = 48 }
    private let screen: Screen, id: String, listener: NWListener
    private let queue = DispatchQueue(label: "network"), lock = NSLock()
    private var live: [ObjectIdentifier: (Channel, String)] = [:]

    init(_ screen: Screen, failed: @escaping () -> Void) throws {
        self.screen = screen
        let (identity, id) = try Identity.load()
        self.id = id
        let tls = NWProtocolTLS.Options(), o = tls.securityProtocolOptions
        guard let mine = sec_identity_create(identity) else { throw Broken.setup("identity") }
        sec_protocol_options_set_local_identity(o, mine)
        if #available(iOS 13, *) {
            sec_protocol_options_set_min_tls_protocol_version(o, .TLSv12)
            sec_protocol_options_set_max_tls_protocol_version(o, .TLSv12)
        } else {
            sec_protocol_options_set_tls_min_version(o, .tlsProtocol12)
            sec_protocol_options_set_tls_max_version(o, .tlsProtocol12)
        }
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.enableKeepalive = true // a viewer that vanished is noticed
        tcp.keepaliveIdle = 10
        tcp.keepaliveInterval = 5
        tcp.keepaliveCount = 4
        let p = NWParameters(tls: tls, tcp: tcp)
        p.allowLocalEndpointReuse = true
        listener = try NWListener(using: p, on: 47801)
        listener.stateUpdateHandler = { if case .failed = $0 { failed() } }
        listener.newConnectionHandler = { [weak self] c in self?.accept(c) }
        listener.start(queue: queue)
    }

    var viewers: [String] {
        lock.lock()
        defer { lock.unlock() }
        return live.values.map { $0.1 }.filter { !$0.isEmpty }
    }
    func stop() {
        listener.cancel()
        lock.lock()
        let all = live.values.map { $0.0 }
        lock.unlock()
        all.forEach { $0.c.cancel() }
    }

    private func accept(_ c: NWConnection) {
        let ch = Channel(c), key = ObjectIdentifier(ch)
        lock.lock()
        let full = live.count >= 8
        if !full { live[key] = (ch, "") }
        lock.unlock()
        if full { c.cancel(); return }
        c.start(queue: queue)
        // a peer that stalls during login is cut off
        let cut = DispatchWorkItem { c.cancel() }
        queue.asyncAfter(deadline: .now() + 25, execute: cut)
        Thread.detachNewThread { [self] in
            defer {
                cut.cancel()
                c.cancel()
                lock.lock()
                live[key] = nil
                lock.unlock()
            }
            do {
                guard let (purpose, computer, name) = try login(ch) else { return }
                cut.cancel()
                if purpose == "screen" {
                    lock.lock()
                    live[key] = (ch, name)
                    lock.unlock()
                    try show(ch, computer)
                } else if purpose == "files" { try files(ch, computer) }
            } catch { /* a dropped connection ends this viewer only */ }
        }
    }

    private func login(_ ch: Channel) throws -> (String, String, String)? {
        var r = try ch.expect(Kind.hello)
        let pair = try r.bool(), purpose = try r.text(), computer = try r.text(), name = try r.text(), cn = try r.raw(32)
        guard computer.utf8.count == 32 else { return nil }
        let sn = try randomBytes(32), salt = try randomBytes(16)
        try ch.send(Kind.challenge, sn + salt)
        let tr = Out().text("LaptopHub1").bool(pair).text(purpose).text(computer).text(name).raw(cn).raw(sn).raw(salt).text(id).d
        lock.lock()
        let used = Store.code, known = Store.controllers[computer].flatMap { Data(base64Encoded: $0) }
        lock.unlock()
        // an unknown computer is checked against a random key, and always fails
        let key = pair ? codeKey(used, salt) : try known ?? randomBytes(32)
        var p = try ch.expect(Kind.proof)
        var ok = same(try p.raw(32), hmac(key, Data("client|".utf8) + tr)) && (pair || known != nil)
        var token = Data()
        if pair {
            let made = try randomBytes(32)
            lock.lock() // the code works once, and five wrong guesses replace it
            if Store.expired || Store.code != used { ok = false }
            if ok { token = made; Store.controllers[computer] = made.base64EncodedString() }
            if !ok { Store.wrong += 1 }
            if ok || Store.wrong >= 5 { Store.newCode() }
            lock.unlock()
        }
        guard ok else {
            try ch.send(Kind.reject, Out().text(pair ? "הקוד לא נכון או שפג תוקפו. בדוק את הקוד שמופיע במכשיר." : "המכשיר לא מזהה את המחשב הזה. הסר אותו והוסף מחדש עם קוד.").d)
            return nil
        }
        let remote = addresses().first { a in // the Tailscale address, 100.64.0.0/10
            let n = a.split(separator: ".").compactMap { Int($0) }
            return n.count == 4 && n[0] == 100 && n[1] & 0xC0 == 64
        } ?? ""
        try ch.send(Kind.accept, Out().raw(hmac(key, Data("server|".utf8) + tr)).text(String(UIDevice.current.name.prefix(40))).i32(token.count).raw(token).text(remote).d)
        let shown = String(name.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) }.map { Character($0) }.prefix(40))
        return (purpose, computer, shown.isEmpty ? "?" : shown)
    }

    private func show(_ ch: Channel, _ computer: String) throws {
        var last: Data?
        while true {
            var (kind, r) = try ch.read()
            guard Store.controllers[computer] != nil else { return } // access was revoked in the app
            guard kind == Kind.frameRequest else { continue } // iOS lets no app press or type for the person
            let width = max(160, min(7680, try r.i32())), quality = max(20, min(95, try r.i32())), fresh = try r.bool()
            guard let j = screen.grab(width, quality) else { last = nil; try ch.send(Kind.unavailable); continue }
            if j == last && !fresh { try ch.send(Kind.frameSame) } else { try ch.send(Kind.frame, j); last = j }
        }
    }

    private func files(_ ch: Channel, _ computer: String) throws {
        ch.limit = 1024 * 1024
        while true {
            var (kind, r) = try ch.read()
            guard Store.controllers[computer] != nil else { return }
            switch kind {
            case Kind.list:
                let l = Box.files("shared")
                var o = Out().i32(l.count)
                for u in l { o = o.text(u.lastPathComponent).text(u.lastPathComponent).bool(false).i64(Box.size(u)) }
                try ch.send(Kind.listResult, o.d)
            case Kind.get: try give(ch, Box.safe(try r.text()))
            case Kind.put:
                let name = Box.safe(try r.text())
                try take(ch, name, try r.i64())
            case Kind.note: try ch.send(Kind.error, Out().text("ב-iPhone וב-iPad אין קבלת הודעות.").d)
            default: return
            }
        }
    }
    private func give(_ ch: Channel, _ name: String) throws {
        guard let u = Box.files("shared").first(where: { $0.lastPathComponent == name }), let f = try? FileHandle(forReadingFrom: u) else {
            try ch.send(Kind.error, Out().text("הקובץ לא נמצא.").d)
            return
        }
        defer { f.closeFile() }
        var left = Box.size(u)
        try ch.send(Kind.ok, Out().i64(left).d)
        while left > 0 {
            let d = autoreleasepool { f.readData(ofLength: min(256 * 1024, left)) }
            guard !d.isEmpty else { throw Broken.closed }
            try ch.send(Kind.data, d)
            left -= d.count
        }
        try ch.send(Kind.end)
    }
    private func take(_ ch: Channel, _ name: String, _ size: Int) throws {
        let m = FileManager.default, part = Box.folder("incoming").appendingPathComponent(UUID().uuidString)
        let free = (try? m.attributesOfFileSystem(forPath: part.deletingLastPathComponent().path))?[.systemFreeSize] as? NSNumber
        guard size >= 0, let room = free?.intValue, room - 50 * 1024 * 1024 > size, m.createFile(atPath: part.path, contents: nil), let f = try? FileHandle(forWritingTo: part) else {
            try ch.send(Kind.error, Out().text("אין מספיק מקום פנוי במכשיר.").d)
            return
        }
        defer { try? m.removeItem(at: part) }
        do {
            defer { f.closeFile() }
            try ch.send(Kind.ok)
            var done = 0
            while true {
                let (kind, d) = try ch.part()
                if kind == Kind.end { break }
                done += d.count
                guard kind == Kind.data, done <= size else { throw Broken.message }
                f.write(d)
            }
            guard done == size else { throw Broken.message }
        }
        let final = Box.free(Box.folder("received"), name)
        try m.moveItem(at: part, to: final)
        try ch.send(Kind.ok, Out().text(final.lastPathComponent).d)
    }
}
