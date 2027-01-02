import AVFoundation
import KSPlayer

/// Finds MP4 and HLS movies with Dolby Digital Plus audio. Apple's player keeps their Atmos objects;
/// FFmpeg only decodes them to ordinary channels. MKV and TS files never qualify: AVPlayer can't open them.
enum ApplePlayback {
    struct Plan {
        let atmos: Bool
        let hls: Bool
        /// Set when the HDR picture has to be converted to Rec.709.
        let sdr: AVVideoComposition?
    }

    private static let files: Set<String> = ["mp4", "m4v", "mov"]

    static func isHLS(_ url: URL) -> Bool { kind(url) == "m3u8" }

    /// The name can be in the path or, on some debrid links, in the query.
    private static func kind(_ url: URL) -> String {
        let ext = url.pathExtension.lowercased()
        if !ext.isEmpty && ext.count <= 4 { return ext }
        for item in URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? [] {
            let ext = ((item.value ?? "") as NSString).pathExtension.lowercased()
            if files.contains(ext) || ext == "m3u8" { return ext }
        }
        return ""
    }

    static func worthProbing(_ url: URL) -> Bool {
        guard url.scheme == "http" || url.scheme == "https" else { return false }
        let ext = kind(url)
        return files.contains(ext) || ext == "m3u8"
    }

    static func probe(_ url: URL, avOptions: [String: Any], toSDR: Bool) async -> Plan? {
        // A video composition can't be applied to HLS, so a requested SDR picture wins there.
        if isHLS(url) { return toSDR ? nil : await probeHLS(url, avOptions: avOptions) }
        let asset = AVURLAsset(url: url, options: avOptions)
        defer { asset.cancelLoading() }
        do {
            let tracks = try await asset.load(.tracks)
            guard let video = tracks.first(where: { $0.mediaType == .video }),
                  try await video.load(.isPlayable) else { return nil }
            var dolby = false
            var atmos = false
            for track in tracks where track.mediaType == .audio {
                let formats = try await track.load(.formatDescriptions)
                guard let format = formats.first(where: { isDolbyDigitalPlus($0) }),
                      try await track.load(.isPlayable) else { continue }
                dolby = true
                if hasAtmos(format) { atmos = true }
            }
            guard dolby else { return nil }
            var sdr: AVVideoComposition?
            if toSDR, try await video.load(.formatDescriptions).contains(where: { isHDR($0) }) {
                let composition = AVMutableVideoComposition(propertiesOf: asset)
                composition.colorPrimaries = AVVideoColorPrimaries_ITU_R_709_2
                composition.colorTransferFunction = AVVideoTransferFunction_ITU_R_709_2
                composition.colorYCbCrMatrix = AVVideoYCbCrMatrix_ITU_R_709_2
                sdr = composition
            }
            return Plan(atmos: atmos, hls: false, sdr: sdr)
        } catch {
            return nil
        }
    }

    private static func probeHLS(_ url: URL, avOptions: [String: Any]) async -> Plan? {
        var request = URLRequest(url: url, timeoutInterval: 4)
        for (name, value) in avOptions["AVURLAssetHTTPHeaderFieldsKey"] as? [String: String] ?? [:] {
            request.setValue(value, forHTTPHeaderField: name)
        }
        guard let (data, response) = try? await URLSession.shared.data(for: request),
              (response as? HTTPURLResponse)?.statusCode == 200,
              let text = String(data: data.prefix(1_000_000), encoding: .utf8),
              text.contains("#EXT-X-STREAM-INF"),
              text.range(of: "CODECS=\"[^\"]*ec-3", options: [.regularExpression, .caseInsensitive]) != nil
        else { return nil }
        return Plan(atmos: text.range(of: "CHANNELS=\"[0-9]+/JOC", options: .regularExpression) != nil, hls: true, sdr: nil)
    }

    private static func isDolbyDigitalPlus(_ format: CMFormatDescription) -> Bool {
        let type = CMFormatDescriptionGetMediaSubType(format)
        return type == kAudioFormatEnhancedAC3 || type == 0x6563_2B33 // 'ec+3'
    }

    static func isHDR(_ format: CMFormatDescription) -> Bool {
        let type = CMFormatDescriptionGetMediaSubType(format)
        if type == kCMVideoCodecType_DolbyVisionHEVC { return true }
        let transfer = CMFormatDescriptionGetExtension(format, extensionKey: kCMFormatDescriptionExtension_TransferFunction) as? String
        return transfer == kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ as String
            || transfer == kCVImageBufferTransferFunction_ITU_R_2100_HLG as String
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

/// KSPlayer only honours destinationDynamicRange in its own VideoToolbox decoder, which is off by default.
/// Turn both on for HEVC HDR10, HLG and Dolby Vision with such a base layer. Everything else plays as before.
final class AuraPlayerOptions: KSOptions {
    var convertToSDR = false
    private(set) var convertingToSDR = false

    override func process(assetTrack: some MediaPlayerTrack) {
        super.process(assetTrack: assetTrack)
        guard assetTrack.mediaType == .video else { return }
        convertingToSDR = false
        // Profile 5 has no HDR10 or HLG base layer to convert.
        guard convertToSDR, hardwareDecode, videoFilters.isEmpty, assetTrack.dovi?.dv_profile != 5,
              let format = assetTrack.formatDescription,
              CMFormatDescriptionGetMediaSubType(format) == kCMVideoCodecType_HEVC,
              ApplePlayback.isHDR(format) else { return }
        asynchronousDecompression = true
        destinationDynamicRange = .sdr
        convertingToSDR = true
    }
}
