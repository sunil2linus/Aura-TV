import Foundation
#if canImport(Metal)
import CoreVideo
import Metal
#endif

/// Run by tools/test-ios-picture.py with SdrPicture.swift, and on a Mac with SdrPictureMetal.swift too.
@main
enum Checks {
    static var count = 0
    static func check(_ ok: Bool, _ what: String) {
        count += 1
        if !ok { print("FAIL: " + what); exit(1) }
    }

    static func rows(_ path: String) -> [[String: String]] {
        let lines = try! String(contentsOfFile: path, encoding: .utf8).split(whereSeparator: \.isNewline).map(String.init)
        let names = lines[0].split(separator: ",").map(String.init)
        return lines.dropFirst().map { Dictionary(uniqueKeysWithValues: zip(names, $0.split(separator: ",").map(String.init))) }
    }

    static func picture(_ contrast: String, _ vibrance: String, _ brightness: String) -> SdrPicture { SdrPicture("\(contrast),\(vibrance),\(brightness)") }

    static func main() {
        let gray = CommandLine.arguments[1], color = CommandLine.arguments[2]
        for text in ["", "off", "1,2", "1,2,3,4", "101,0,0", "-1,0,0", "a,b,c", "50,,0", "5.5,0,0"] { check(!SdrPicture(text).changes, "no change from '\(text)'") }
        check(SdrPicture("50,30,0").contrast == 0.5 && SdrPicture("50,30,0").vibrance == 0.3, "the page's three numbers")

        // Why the film's own picture stays, in this order
        let on = SdrPicture("50,0,0"), sdr = SdrPicture.Frame(transfer: .sdr), fine = SdrPicture.Conditions()
        check(on.reason(sdr, fine).isEmpty, "an SDR film runs")
        check(SdrPicture().reason(sdr, fine) == "off", "off")
        check(on.reason(.init(transfer: .hdr), fine) == "hdr" && on.reason(.init(transfer: .sdr, dolbyVision: true), fine) == "hdr", "HDR stays as it is")
        check(on.reason(.init(transfer: .sdr, readable: false), fine) == "format" && on.reason(sdr, .init(metal: false)) == "format", "a frame it cannot read")
        for (state, name) in [(SdrPicture.Conditions(floating: true), "pip"), (.init(lowPower: true), "power"), (.init(hot: true), "hot"), (.init(tooSlow: true), "slow")] {
            check(on.reason(sdr, state) == name, name)
        }

        for row in rows(gray) {
            let g = Double(row["gray"]!)!, want = Double(row["linearOutput"]!)!
            let out = picture(row["contrast"]!, "0", row["brightness"]!).linear([Double](repeating: g > 0 ? pow(g, 1 / 2.2) : 0, count: 3))
            check(out.allSatisfy { abs($0 - want) < 1e-6 }, "gray \(row)")
        }
        let colors = rows(color).filter { $0["pro"] == "0" }
        for row in colors {
            let out = picture(row["contrast"]!, row["vibrance"]!, row["brightness"]!).encoded(["r", "g", "b"].map { Double(row[$0]!)! })
            for (a, b) in zip(out, ["outR", "outG", "outB"]) { check(abs(a - Double(row[b]!)!) < 2e-6, "color \(row)") }
        }
        // Every step keeps black and white, and never turns a brighter gray into a darker one
        for c in stride(from: 0, through: 100, by: 10) { for b in stride(from: 0, through: 100, by: 10) {
            let p = picture(String(c), "0", String(b))
            var last = -1.0
            for i in 0...512 {
                let v = p.linear([Double](repeating: Double(i) / 512, count: 3))[0]
                check(v > last && v <= 1 + 1e-12, "rising \(c) \(b) \(i)")
                last = v
            }
            check(p.linear([0, 0, 0]) == [0, 0, 0] && abs(last - 1) < 1e-12, "black and white")
        } }
        #if canImport(Metal)
        gpu(colors)
        #else
        print("iOS picture: no Metal here, the GPU part runs on a Mac")
        #endif
        print("iOS picture controls passed (\(count) checks)")
    }

    #if canImport(Metal)
    static func frame(_ format: OSType, _ matrix: CFString, _ fill: (Int, Int) -> (Double, Double, Double)) -> CVPixelBuffer {
        var made: CVPixelBuffer?
        CVPixelBufferCreate(nil, 64, 48, format, [kCVPixelBufferIOSurfacePropertiesKey: [CFString: Any](), kCVPixelBufferMetalCompatibilityKey: true] as CFDictionary, &made)
        let buffer = made!
        for (key, value) in [(kCVImageBufferYCbCrMatrixKey, matrix), (kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2),
                             (kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2)] { CVBufferSetAttachment(buffer, key, value, .shouldPropagate) }
        write(buffer) { x, y in let v = fill(x, y); return (v.0, v.1, v.2) }
        return buffer
    }
    static func ten(_ b: CVPixelBuffer) -> Bool {
        let f = CVPixelBufferGetPixelFormatType(b)
        return f == kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange || f == kCVPixelFormatType_420YpCbCr10BiPlanarFullRange
    }
    /// Values are codes of the format's own depth
    static func write(_ b: CVPixelBuffer, _ value: (Int, Int) -> (Double, Double, Double)) {
        CVPixelBufferLockBaseAddress(b, [])
        defer { CVPixelBufferUnlockBaseAddress(b, []) }
        for plane in 0..<2 {
            let base = CVPixelBufferGetBaseAddressOfPlane(b, plane)!, row = CVPixelBufferGetBytesPerRowOfPlane(b, plane)
            for y in 0..<CVPixelBufferGetHeightOfPlane(b, plane) { for x in 0..<CVPixelBufferGetWidthOfPlane(b, plane) {
                let v = value(x << plane, y << plane), codes = plane == 0 ? [v.0] : [v.1, v.2]
                for (i, c) in codes.enumerated() {
                    if ten(b) { (base + y * row).assumingMemoryBound(to: UInt16.self)[x * codes.count + i] = UInt16(c.rounded()) << 6 }
                    else { (base + y * row).assumingMemoryBound(to: UInt8.self)[x * codes.count + i] = UInt8(c.rounded()) }
                }
            } }
        }
    }
    static func read(_ b: CVPixelBuffer, _ x: Int, _ y: Int) -> [Double] {
        CVPixelBufferLockBaseAddress(b, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(b, .readOnly) }
        func at(_ plane: Int, _ x: Int, _ y: Int) -> Double {
            let p = CVPixelBufferGetBaseAddressOfPlane(b, plane)! + y * CVPixelBufferGetBytesPerRowOfPlane(b, plane)
            return ten(b) ? Double(p.assumingMemoryBound(to: UInt16.self)[x]) / 64 : Double(p.assumingMemoryBound(to: UInt8.self)[x])
        }
        return [at(0, x, y), at(1, x / 2 * 2, y / 2), at(1, x / 2 * 2 + 1, y / 2)]
    }
    static func run(_ metal: SdrPictureMetal, _ input: CVPixelBuffer, _ p: SdrPicture) -> CVPixelBuffer {
        let wait = DispatchSemaphore(value: 0)
        var out: CVPixelBuffer?
        check(metal.run(input, p) { made, _ in out = made; wait.signal() }, "the GPU takes the frame")
        check(wait.wait(timeout: .now() + 20) == .success && out != nil, "and gives one back")
        return out!
    }

    static func gpu(_ colors: [[String: String]]) {
        guard MTLCreateSystemDefaultDevice() != nil else { print("iOS picture: this Mac has no Metal device, GPU part skipped"); return }
        guard let metal = SdrPictureMetal() else { check(false, "the Metal program compiles"); return }
        let formats: [(OSType, Double, Bool)] = [(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange, 1, false), (kCVPixelFormatType_420YpCbCr8BiPlanarFullRange, 1, true),
                                                 (kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange, 4, false), (kCVPixelFormatType_420YpCbCr10BiPlanarFullRange, 4, true)]
        for (format, k, full) in formats {
            // Identity: every code comes back as it went in, also the ones below black and above white
            let most = k == 4 ? 1023.0 : 255.0
            let input = frame(format, kCVImageBufferYCbCrMatrix_ITU_R_709_2) { x, y in
                (Double((x * 13 + y * 7) % Int(most + 1)), Double((x * 5 + y) % Int(most + 1)), Double((x + y * 11) % Int(most + 1)))
            }
            let same = run(metal, input, SdrPicture())
            let scale = k == 4 ? 1.0 : full ? 1023.0 / 255 : 4
            for (x, y) in [(0, 0), (1, 1), (17, 9), (40, 30), (63, 47)] {
                for (a, b) in zip(read(input, x, y), read(same, x, y)) { check(abs(a * scale - b) <= (full && k == 1 ? 2.1 : 0.5), "identity \(format) \(x),\(y): \(a * scale) \(b)") }
            }
            check(CVPixelBufferGetPixelFormatType(same) == (full ? kCVPixelFormatType_420YpCbCr10BiPlanarFullRange : kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange), "10 bits, the same range")
            for key in [kCVImageBufferYCbCrMatrixKey, kCVImageBufferColorPrimariesKey, kCVImageBufferTransferFunctionKey] {
                check(CVBufferCopyAttachment(same, key, nil) as? String == CVBufferCopyAttachment(input, key, nil) as? String, "the same tags")
            }
            guard k == 4 else { continue }
            for (tag, matrix) in [(kCVImageBufferYCbCrMatrix_ITU_R_709_2, SdrPicture.Matrix.bt709), (kCVImageBufferYCbCrMatrix_ITU_R_601_4, .bt601)] {
                for row in colors {
                    let rgb = ["r", "g", "b"].map { Double(row[$0]!)! }, (kr, kb) = matrix.k
                    let luma = kr * rgb[0] + (1 - kr - kb) * rgb[1] + kb * rgb[2]
                    let yr = full ? 1023.0 : 876, yb = full ? 0.0 : 64, cr = full ? 1023.0 : 896
                    let flat = (luma * yr + yb, (rgb[2] - luma) / (2 * (1 - kb)) * cr + 512, (rgb[0] - luma) / (2 * (1 - kr)) * cr + 512)
                    if flat.1 > 1023 || flat.2 > 1023 { continue }       // full-range blue and red at their very end
                    let out = read(run(metal, frame(format, tag) { _, _ in flat }, SdrPicture("\(row["contrast"]!),\(row["vibrance"]!),\(row["brightness"]!)")), 20, 20)
                    let y = (out[0] - yb) / yr, b = y + 2 * (1 - kb) * (out[1] - 512) / cr, r = y + 2 * (1 - kr) * (out[2] - 512) / cr
                    let made = [r, (y - kr * r - kb * b) / (1 - kr - kb), b]
                    for (a, name) in zip(made, ["outR", "outG", "outB"]) { check(abs(a - Double(row[name]!)!) < 0.008, "GPU \(row) gave \(made)") }
                }
            }
        }
        let hdr = frame(kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange, kCVImageBufferYCbCrMatrix_ITU_R_2020) { _, _ in (500, 512, 512) }
        for tag in [kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ, kCVImageBufferTransferFunction_ITU_R_2100_HLG] {
            CVBufferSetAttachment(hdr, kCVImageBufferTransferFunctionKey, tag, .shouldPropagate)
            check(SdrPictureMetal.look(at: hdr).transfer == .hdr, "HDR is known by its tag")
        }
        CVBufferRemoveAttachment(hdr, kCVImageBufferTransferFunctionKey)
        CVBufferSetAttachment(hdr, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_2020, .shouldPropagate)
        check(SdrPictureMetal.look(at: hdr).transfer == .hdr, "wide colors without a transfer are left alone")
        print("iOS picture: GPU agrees with the reference")
    }
    #endif
}
