import AVFoundation
import KSPlayer

/// Finds MP4 and HLS movies with Dolby Digital Plus audio. Apple's player keeps their Atmos objects;
/// FFmpeg only decodes them to ordinary channels. MKV and TS files never qualify: AVPlayer can't open them.
/// Everything else about a link (its kind, its first bytes, its playlist) is read in MediaProbe.
enum ApplePlayback {
    struct Plan {
        // File-level availability cannot identify the selected language.
        let atmosTrackIDs: Set<CMPersistentTrackID>
        let hls: Bool
        /// For a link whose name and server do not tell Apple's player what it is (iOS 17 and later).
        var mime: String?
    }

    static let sniffBytes = 64 * 1024
    static let sniffSeconds: TimeInterval = 1.5

    /// A link is looked at when its name says MP4 or HLS, or says nothing. One that works only once never is.
    static func worthProbing(_ url: URL) -> Bool {
        guard url.scheme == "http" || url.scheme == "https", !MediaKind.worksOnce(url) else { return false }
        return MediaKind.named(url) != .other
    }

    static func probe(_ url: URL, avOptions: [String: Any]) async -> Plan? {
        let headers = avOptions["AVURLAssetHTTPHeaderFieldsKey"] as? [String: String] ?? [:]
        switch MediaKind.named(url) {
        case .hls?:
            guard let answer = await BoundedFetch.start(url, headers: headers, limit: 256 * 1024, seconds: 4, range: false) else { return nil }
            return plan(playlist: answer, mime: nil)
        case .mp4?:
            return await probeFile(url, avOptions: avOptions, mime: nil)
        case .other?, .unknown?:
            return nil
        case nil:
            guard let answer = await BoundedFetch.start(url, headers: headers, limit: sniffBytes, seconds: sniffSeconds, range: true, enough: {
                let kind = MediaKind.read($0)
                return kind == .mp4 || kind == .other
            }) else { return nil }
            let kind = MediaKind.read(answer.data)
            VodTrace.log("KSP", "unnamed link holds \(kind.rawValue)")
            guard kind == .hls || kind == .mp4 else { return nil }
            // Apple's player goes by the server's type or the name. Before iOS 17 it can't be told otherwise.
            var mime: String?
            if MediaKind.answered(mime: answer.mime, filename: nil) != kind {
                guard #available(iOS 17.0, *) else { return nil }
                mime = kind == .hls ? "application/vnd.apple.mpegurl" : "video/mp4"
            }
            return kind == .hls ? plan(playlist: answer, mime: mime) : await probeFile(url, avOptions: avOptions, mime: mime)
        }
    }

    /// The options Apple's player opens this plan with.
    static func options(_ avOptions: [String: Any], mime: String?) -> [String: Any] {
        guard #available(iOS 17.0, *), let mime else { return avOptions }
        return avOptions.merging([AVURLAssetOverrideMIMETypeKey: mime]) { _, new in new }
    }

    private static func plan(playlist: BoundedFetch.Answer, mime: String?) -> Plan? {
        guard HLSMaster.offersDolbyPlus(playlist.data, complete: playlist.complete) else { return nil }
        // A master playlist can offer JOC in one rendition and stereo in another.
        return Plan(atmosTrackIDs: [], hls: true, mime: mime)
    }

    private static func probeFile(_ url: URL, avOptions: [String: Any], mime: String?) async -> Plan? {
        let asset = AVURLAsset(url: url, options: options(avOptions, mime: mime))
        defer { asset.cancelLoading() }
        return await withTaskCancellationHandler {
            do {
                let tracks = try await asset.load(.tracks)
                guard let video = tracks.first(where: { $0.mediaType == .video }),
                      try await video.load(.isPlayable) else { return nil }
                var dolby = false
                var atmosTrackIDs = Set<CMPersistentTrackID>()
                for track in tracks where track.mediaType == .audio {
                    let formats = try await track.load(.formatDescriptions)
                    guard let format = formats.first(where: { isDolbyDigitalPlus($0) }),
                          try await track.load(.isPlayable) else { continue }
                    dolby = true
                    if hasAtmos(format) { atmosTrackIDs.insert(track.trackID) }
                }
                guard dolby else { return nil }
                return Plan(atmosTrackIDs: atmosTrackIDs, hls: false, mime: mime)
            } catch {
                return nil
            }
        } onCancel: {
            asset.cancelLoading()
        }
    }

    @MainActor
    static func selectedHasAtmos(_ plan: Plan, item: AVPlayerItem) -> Bool {
        let enabled = item.tracks.compactMap { track -> AVAssetTrack? in
            guard track.isEnabled, let asset = track.assetTrack, asset.mediaType == .audio else { return nil }
            return asset
        }
        guard enabled.count == 1, let track = enabled.first else { return false }
        if !plan.hls { return plan.atmosTrackIDs.contains(track.trackID) }
        // Some HLS variants expose no track metadata. Avoid guessing from the master.
        let descriptions = track.formatDescriptions as? [CMFormatDescription] ?? []
        return descriptions.contains { isDolbyDigitalPlus($0) && hasAtmos($0) }
    }

    private static func isDolbyDigitalPlus(_ format: CMFormatDescription) -> Bool {
        let type = CMFormatDescriptionGetMediaSubType(format)
        return type == kAudioFormatEnhancedAC3 || type == 0x6563_2B33 // 'ec+3'
    }

    private static func hasAtmos(_ format: CMFormatDescription) -> Bool {
        if CMFormatDescriptionGetMediaSubType(format) == 0x6563_2B33 { return true }
        let atoms = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms) as? [String: Any]
        if let box = atoms?["dec3"] as? Data { return atmosFlag(dec3: box) }
        var size = 0
        guard let cookie = CMAudioFormatDescriptionGetMagicCookie(format, sizeOut: &size), size > 0 else { return false }
        return atmosFlag(dec3: Data(bytes: cookie, count: size))
    }

    /// EC3SpecificBox (ETSI TS 102 366, annex F): flag_ec3_extension_type_a follows the substream list.
    static func atmosFlag(dec3 data: Data) -> Bool {
        var bytes = [UInt8](data)
        if bytes.count > 8, Array(bytes[4..<8]) == Array("dec3".utf8) { bytes.removeFirst(8) }
        var position = 0
        func read(_ count: Int) -> Int? {
            guard position + count <= bytes.count * 8 else { return nil }
            var value = 0
            for _ in 0..<count {
                value = value << 1 | Int(bytes[position / 8] >> (7 - position % 8) & 1)
                position += 1
            }
            return value
        }
        guard read(13) != nil, let last = read(3) else { return false }
        for _ in 0...last {
            guard read(19) != nil, let dependent = read(4), read(dependent > 0 ? 9 : 1) != nil else { return false }
        }
        guard read(7) != nil, let flag = read(1) else { return false }
        return flag == 1
    }
}
