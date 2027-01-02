import Foundation

/// The picture controls for SDR films on iPhone and iPad: what was asked for, whether a frame may have it, and the curve
/// itself. No Apple framework here, so tools/test-ios-picture.py checks it against the same reference tables as Android
/// (RgbToneMap.java) and Windows (WindowsSdrShader.cs). The Metal version is in SdrPictureMetal.swift.
struct SdrPicture: Equatable {
    /// 0 to 1
    var contrast = 0.0
    var vibrance = 0.0
    var brightness = 0.0

    var changes: Bool { contrast > 0 || vibrance > 0 || brightness > 0 }

    /// "contrast,vibrance,brightness" in percent from the page. Anything else, "off" too, is no change to the picture.
    init(_ text: String = "") {
        let parts = text.split(separator: ",", omittingEmptySubsequences: false).map { Int($0) }
        guard parts.count == 3, parts.allSatisfy({ $0.map { (0...100).contains($0) } ?? false }) else { return }
        contrast = Double(parts[0]!) / 100
        vibrance = Double(parts[1]!) / 100
        brightness = Double(parts[2]!) / 100
    }

    /// What a decoded frame says about itself
    struct Frame: Equatable {
        enum Transfer { case sdr, hdr, unknown }
        var transfer = Transfer.unknown
        var dolbyVision = false
        /// Two planes of 8 or 10 bits that Metal can read without a copy
        var readable = true
    }

    /// The device and where the picture goes
    struct Conditions: Equatable {
        var metal = true
        var floating = false            // picture-in-picture shows the player's own layer
        var lowPower = false
        var hot = false
        var tooSlow = false             // measured on this film
    }

    /// Why the film's own picture is shown, in a word the page translates. Empty: the controls are running.
    func reason(_ frame: Frame, _ now: Conditions) -> String {
        if !changes { return "off" }
        if frame.dolbyVision || frame.transfer == .hdr { return "hdr" }
        if !now.metal || !frame.readable { return "format" }
        if now.floating { return "pip" }
        if now.hot { return "hot" }
        if now.lowPower { return "power" }
        if now.tooSlow { return "slow" }
        return ""
    }

    // MARK: - The curve, as in tools/sdr-reference.csv and tools/sdr-color-reference.csv

    private static func step(_ a: Double, _ b: Double, _ x: Double) -> Double {
        let t = min(1, max(0, (x - a) / (b - a)))
        return t * t * (3 - 2 * t)
    }

    /// One color: gamma-encoded RGB from 0 to 1 in, linear light out
    func linear(_ rgb: [Double]) -> [Double] {
        var c = rgb.map { $0 > 1e-6 ? pow(min(1, $0), 2.2) : 0 }
        var y = 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]
        func scale(_ gain: Double) { c = c.map { $0 * gain }; y *= gain }
        if contrast > 0.001, y > 1e-5 {
            scale(1 + contrast * (1 - c.max()!) * (0.20 + 0.42 * Self.step(0.28, 0.82, y)))
        }
        if brightness > 0 { scale(1 + 0.8 * brightness * (1 - c.max()!)) }
        if vibrance > 0.001 {
            let top = c.max()!, low = c.min()!
            let sat = top > 1e-4 ? (top - low) / top : 0
            let skin = Self.step(0, 0.12, c[0] - c[1]) * Self.step(0, 0.08, c[1] - c[2]) * (1 - Self.step(0.45, 0.80, sat))
            var boost = vibrance * 0.38 * Self.step(0.012, 0.085, y) * (1 - sat * 0.75) * (1 - 0.72 * skin)
            boost = min(boost, max(0, min((1 - top) / max(top - y, 0.0001), low / max(y - low, 0.0001))))
            c = c.map { min(1, max(0, y + ($0 - y) * (1 + boost))) }
        }
        return c
    }

    func encoded(_ rgb: [Double]) -> [Double] { linear(rgb).map { $0 > 1e-6 ? pow($0, 1 / 2.2) : 0 } }

    // MARK: - Y'CbCr

    /// Kr and Kb of a matrix
    enum Matrix { case bt709, bt601, bt2020
        var k: (r: Double, b: Double) {
            switch self {
            case .bt709: return (0.2126, 0.0722)
            case .bt601: return (0.299, 0.114)
            case .bt2020: return (0.2627, 0.0593)
            }
        }
    }

    /// Black and the length of each range as Metal reads them, for 8 bits and for 10 bits in the upper part of 16
    struct Levels: Equatable {
        var yBlack, yRange, cMid, cRange: Double
        init(tenBit: Bool, full: Bool) {
            let one = tenBit ? 64.0 / 65535 : 1.0 / 255, k = tenBit ? 4.0 : 1
            yBlack = full ? 0 : 16 * k * one
            yRange = full ? (tenBit ? 1023 : 255) * one : 219 * k * one
            cMid = 128 * k * one
            cRange = full ? (tenBit ? 1023 : 255) * one : 224 * k * one
        }
    }
}
