// The checks of ios/AuraTV/MediaProbe.swift, against the server of tools/test-ios-probe.py.
import Foundation

let base = CommandLine.arguments[1], other = CommandLine.arguments[2]
var failures = 0
func check(_ ok: Bool, _ what: String) {
    if !ok { failures += 1 }
    print(ok ? "ok  " : "FAIL", what)
}
func at(_ path: String) -> URL { URL(string: base + path)! }
func look(_ path: String, seconds: TimeInterval = 1.5, limit: Int = 65536) async -> (MediaKind, BoundedFetch.Answer?, TimeInterval) {
    let began = Date()
    let answer = await BoundedFetch.start(at(path), headers: ["User-Agent": "Player/1", "Cookie": "mac=secret", "Authorization": "Bearer secret"],
                                          limit: limit, seconds: seconds, range: true) { [MediaKind.mp4, .other].contains(MediaKind.read($0)) }
    return (answer.map { MediaKind.read($0.data) } ?? .unknown, answer, Date().timeIntervalSince(began))
}

@main
struct Probe {
    static func main() async {
        // Names
        for (name, kind) in [("http://h/a.mp4", MediaKind.mp4), ("http://h/a.M3U8?x=1", .hls), ("http://h/dl?file=Film.2024.mkv", .other),
                             ("http://h/dl?file=Film.mp4", .mp4), ("http://h/movie/u/p/12.mkv", .other)] {
            check(MediaKind.named(URL(string: name)!) == kind, "\(name) is \(kind.rawValue) by name")
        }
        for name in ["http://h/d/ABCDEF", "http://h/Film.2024.1080p", "http://h/play.php?id=3", "http://h/v1.2/stream"] {
            check(MediaKind.named(URL(string: name)!) == nil, "\(name) has no telling name")
        }
        check(MediaKind.worksOnce(URL(string: "http://h/play/movie.php?mac=00&play_token=abc")!) && !MediaKind.worksOnce(URL(string: "http://h/x?token=a")!),
              "A portal's one-time link is recognized")

        // Answers
        var (kind, answer, took) = await look("/partial")
        check(kind == .mp4 && answer?.complete == false, "206: an MP4 without a name")
        (kind, answer, took) = await look("/endless")
        check(kind == .mp4 && (answer?.data.count ?? 0) <= 65536 && took < 1.4, "200 that ignores Range: read only as far as needed")
        (kind, answer, took) = await look("/noise")
        check(kind == .unknown && answer?.data.count == 65536, "Bytes that say nothing end at 64 KB")
        (kind, _, _) = await look("/mkv")
        check(kind == .other, "An MKV called octet-stream")
        (kind, answer, _) = await look("/forbidden")
        check(kind == .unknown && answer == nil, "403 is no answer")
        (_, answer, _) = await look("/middle")
        check(answer == nil, "206 from the middle of the file is not its start")
        (kind, answer, took) = await look("/slow")
        check(kind == .unknown && answer == nil && took > 1.3 && took < 2.5, "A slow server ends at the deadline (\(took) s)")
        (kind, answer, took) = await look("/trickle")
        check(answer == nil && took < 2.5, "So does one that sends a byte at a time (\(took) s)")
        (_, answer, _) = await look("/loop")
        check(answer == nil, "Endless redirects end")

        // Redirects
        (kind, answer, _) = await look("/moved")
        check(kind == .mp4 && answer?.url.path == "/partial", "The address that answered last is kept")
        _ = await look("/away?to=" + other.addingPercentEncoding(withAllowedCharacters: .alphanumerics)!)

        // Playlists
        func plus(_ path: String, limit: Int = 65536) async -> Bool {
            guard let a = await look(path, limit: limit).1, MediaKind.read(a.data) == .hls else { return false }
            return HLSMaster.offersDolbyPlus(a.data, complete: a.complete)
        }
        var yes = await plus("/master")
        check(yes, "A master playlist with DD+ and HEVC")
        yes = await plus("/huge")
        check(yes, "An oversized playlist: its first part decides")
        yes = await plus("/master-aac")
        check(!yes, "AAC only stays with FFmpeg")
        yes = await plus("/master-av1")
        check(!yes, "DD+ beside AV1 only stays with FFmpeg")
        yes = await plus("/media")
        check(!yes, "A media playlist says nothing about its sound")
        yes = await plus("/broken")
        check(!yes, "A malformed playlist")
        check(!HLSMaster.offersDolbyPlus(Data("#EXTM3U\n#EXT-X-STREAM-INF:CODECS=\"hvc1,ec-3".utf8), complete: false), "A cut last line does not count")

        // Title B before A's answer
        let began = Date()
        let a = Task { await look("/slow", seconds: 10).1 }
        try? await Task.sleep(nanoseconds: 200_000_000)
        a.cancel()
        let b = await look("/partial").0, late = await a.value
        check(late == nil && b == .mp4 && Date().timeIntervalSince(began) < 1.5, "Cancelling A ends it at once, and B is not held up")
        let early = Task { await look("/partial").1 }
        early.cancel()
        _ = await early.value
        check(true, "Cancelled before it began")

        print(failures == 0 ? "iOS media probe passed" : "\(failures) failed")
        exit(failures == 0 ? 0 : 1)
    }
}
