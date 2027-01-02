import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// What a link holds, from its name, its answer's headers and its first bytes. Foundation only, so that
/// tools/test-ios-probe.py runs it against a real server on any machine with Swift.
enum MediaKind: String {
    case hls, mp4
    /// Something Apple's player does not open (MKV, MPEG-TS, AVI…).
    case other
    /// No answer, a refusal, or bytes that say nothing. Never guessed.
    case unknown

    private static let apple: Set<String> = ["mp4", "m4v", "mov"]
    private static let never: Set<String> = ["mkv", "webm", "avi", "ts", "m2ts", "mts", "flv", "wmv", "asf", "mpg", "mpeg", "vob",
                                             "iso", "mpd", "ogm", "ogv", "rmvb", "rm", "divx", "3gp", "mp3", "aac", "flac"]

    /// The name can be in the path or, on some debrid links, in the query. nil: the name does not say.
    static func named(_ url: URL) -> MediaKind? {
        func of(_ name: String) -> MediaKind? {
            let ext = (name as NSString).pathExtension.lowercased()
            if ext == "m3u8" { return .hls }
            if apple.contains(ext) { return .mp4 }
            return never.contains(ext) ? .other : nil
        }
        if let kind = of(url.path) { return kind }
        for item in URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? [] {
            if let kind = of(item.value ?? "") { return kind }
        }
        return nil
    }

    /// A portal's play link works once (Stalker): a look at it would leave nothing for the player.
    static func worksOnce(_ url: URL) -> Bool {
        (URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []).contains { $0.name.lowercased() == "play_token" }
    }

    /// The bytes decide. Servers often send a film as plain "octet-stream", or a playlist as text.
    static func read(_ data: Data) -> MediaKind {
        let b = [UInt8](data.prefix(1024))
        guard b.count >= 12 else { return .unknown }
        if b.starts(with: [0x1A, 0x45, 0xDF, 0xA3]) { return .other }                                    // MKV, WebM
        if let box = String(bytes: b[4..<8], encoding: .ascii), ["ftyp", "moov"].contains(box) { return .mp4 }
        if b[0] == 0x47, b.count > 376, b[188] == 0x47, b[376] == 0x47 { return .other }                 // MPEG-TS
        if HLSMaster.isPlaylist(data) { return .hls }
        if b.starts(with: Array("RIFF".utf8)) || b.starts(with: [0x00, 0x00, 0x01, 0xBA]) || b.starts(with: Array("FLV".utf8)) { return .other }
        return .unknown
    }

    static func answered(mime: String?, filename: String?) -> MediaKind {
        if let filename, let url = URL(string: "x:/" + (filename.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? "")),
           let kind = named(url) { return kind }
        switch (mime ?? "").lowercased() {
        case "application/vnd.apple.mpegurl", "application/x-mpegurl", "audio/mpegurl", "audio/x-mpegurl": return .hls
        case "video/mp4", "video/x-m4v", "video/quicktime": return .mp4
        case "video/x-matroska", "video/webm", "video/mp2t", "video/x-msvideo": return .other
        default: return .unknown
        }
    }
}

/// A master playlist, as far as it was read. The playlists it names are never opened here: Apple's player resolves
/// them against the address that answered last, and reads them itself.
enum HLSMaster {
    static func isPlaylist(_ data: Data) -> Bool {
        var bytes = data.prefix(64)
        if bytes.starts(with: [0xEF, 0xBB, 0xBF]) { bytes = bytes.dropFirst(3) }
        while let first = bytes.first, first <= 0x20 { bytes = bytes.dropFirst() }
        return bytes.starts(with: Array("#EXTM3U".utf8))
    }

    /// Dolby Digital Plus in a variant whose picture Apple's player can show. `complete`: the whole file was read;
    /// otherwise its last line may be cut and is left out.
    static func offersDolbyPlus(_ data: Data, complete: Bool) -> Bool {
        guard isPlaylist(data) else { return false }
        var lines = String(decoding: data, as: UTF8.self).components(separatedBy: .newlines)
        if !complete { lines.removeLast() }
        return lines.contains { line in
            guard line.trimmingCharacters(in: .whitespaces).uppercased().hasPrefix("#EXT-X-STREAM-INF:"),
                  let at = line.range(of: "CODECS=\"", options: .caseInsensitive) else { return false }
            let codecs = line[at.upperBound...].prefix { $0 != "\"" }.lowercased()
                .split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }
            guard codecs.contains(where: { $0.hasPrefix("ec-3") || $0.hasPrefix("ec+3") }) else { return false }
            let picture = codecs.filter { codec in !["ec-3", "ec+3", "ac-3", "mp4a", "stpp", "wvtt"].contains { codec.hasPrefix($0) } }
            return picture.allSatisfy { codec in ["avc1", "avc3", "hvc1", "hev1", "dvh1", "dvhe"].contains { codec.hasPrefix($0) } }
        }
    }
}

/// The start of a file: read as it arrives and dropped at the limit, at the deadline or when the caller is cancelled.
/// A server that ignores Range sends the whole film; the connection is closed after the first part of it.
final class BoundedFetch: NSObject, URLSessionDataDelegate {
    struct Answer {
        let url: URL
        let mime: String?
        let filename: String?
        let data: Data
        /// The file ended before the limit.
        let complete: Bool
    }

    private let lock = NSLock()
    private let limit: Int
    private let enough: (Data) -> Bool
    private let origin: URL
    private var waiting: CheckedContinuation<Answer?, Never>?
    private var session: URLSession?
    private var response: HTTPURLResponse?
    private var data = Data()
    private var done = false
    private var hops = 0

    private init(origin: URL, limit: Int, enough: @escaping (Data) -> Bool) {
        self.origin = origin
        self.limit = limit
        self.enough = enough
    }

    /// nil: refused, cut, too slow or cancelled. `enough` ends the reading early.
    static func start(_ url: URL, headers: [String: String], limit: Int, seconds: TimeInterval, range: Bool,
                      enough: @escaping (Data) -> Bool = { _ in false }) async -> Answer? {
        let fetch = BoundedFetch(origin: url, limit: limit, enough: enough)
        return await withTaskCancellationHandler {
            await withCheckedContinuation { fetch.run($0, url: url, headers: headers, seconds: seconds, range: range) }
        } onCancel: {
            fetch.finish(nil)
        }
    }

    private func run(_ continuation: CheckedContinuation<Answer?, Never>, url: URL, headers: [String: String],
                     seconds: TimeInterval, range: Bool) {
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: seconds)
        for (name, value) in headers { request.setValue(value, forHTTPHeaderField: name) }
        if range { request.setValue("bytes=0-\(limit - 1)", forHTTPHeaderField: "Range") }
        // Compressed bytes would say nothing about the file.
        request.setValue("identity", forHTTPHeaderField: "Accept-Encoding")
        lock.lock()
        if done { lock.unlock(); continuation.resume(returning: nil); return }      // cancelled before it began
        waiting = continuation
        let session = URLSession(configuration: .ephemeral, delegate: self, delegateQueue: nil)
        self.session = session
        lock.unlock()
        session.dataTask(with: request).resume()
        DispatchQueue.global().asyncAfter(deadline: .now() + seconds) { [weak self] in self?.finish(nil) }
    }

    private func finish(_ answer: Answer?) {
        lock.lock()
        let first = !done, continuation = waiting, session = session
        done = true
        waiting = nil
        self.session = nil
        lock.unlock()
        guard first else { return }
        session?.invalidateAndCancel()
        continuation?.resume(returning: answer)
    }

    private func answer(complete: Bool) -> Answer? {
        guard let response, let url = response.url else { return nil }
        return Answer(url: url, mime: response.mimeType, filename: response.suggestedFilename, data: data.prefix(limit), complete: complete)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        hops += 1
        guard hops <= 5, let url = request.url, url.scheme == "http" || url.scheme == "https" else {
            completionHandler(nil)
            finish(nil)
            return
        }
        var next = request
        let same = url.host?.lowercased() == origin.host?.lowercased() && (url.scheme == origin.scheme || url.scheme == "https")
        if !same {
            // Another server learns the player's name and which part is wanted, nothing that identifies the account.
            for name in (next.allHTTPHeaderFields ?? [:]).keys where !["user-agent", "range", "accept", "accept-encoding"].contains(name.lowercased()) {
                next.setValue(nil, forHTTPHeaderField: name)
            }
        }
        completionHandler(next)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        let http = response as? HTTPURLResponse
        let fromStart = http?.statusCode == 200 || (http?.statusCode == 206 && Self.startsAtZero(http))
        guard let http, fromStart else {
            completionHandler(.cancel)
            finish(nil)
            return
        }
        self.response = http
        completionHandler(.allow)
    }

    private static func startsAtZero(_ http: HTTPURLResponse?) -> Bool {
        guard let range = http?.value(forHTTPHeaderField: "Content-Range") else { return true }
        return range.replacingOccurrences(of: " ", with: "").lowercased().hasPrefix("bytes0-")
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive chunk: Data) {
        data.append(chunk)
        if data.count >= limit || enough(data) { finish(answer(complete: false)) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        finish(error == nil ? answer(complete: true) : nil)
    }
}
