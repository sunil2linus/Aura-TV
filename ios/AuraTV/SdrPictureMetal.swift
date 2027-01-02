import CoreMedia
import CoreVideo
import Foundation
import Metal

/// SdrPicture on the GPU. A decoded 4:2:0 frame goes in without a copy, and a 10-bit frame with the same matrix, range,
/// primaries and transfer comes out, so the screen treats both alike. Only the difference that the controls make is added
/// to the film's own values: with every control at 0 a frame leaves as it came, also below black and above white.
final class SdrPictureMetal {
    static let source = """
    #include <metal_stdlib>
    using namespace metal;

    struct Settings {
        float contrast, vibrance, brightness;
        float kr, kb;
        float yBlack, yRange, cMid, cRange;              // read
        float outBlack, outRange, outMid, outSpan;       // written
    };

    static float3 controls(float3 rgb, constant Settings &s) {
        float3 lin = select(float3(0.0), pow(max(rgb, 1e-6), 2.2), rgb > 1e-6);
        float y = dot(lin, float3(0.2126, 0.7152, 0.0722));
        if (s.contrast > 0.001 && y > 1e-5) {
            float peak = max3(lin.r, lin.g, lin.b);
            float gain = 1.0 + s.contrast * (1.0 - peak) * (0.20 + 0.42 * smoothstep(0.28, 0.82, y));
            lin *= gain; y *= gain;
        }
        if (s.brightness > 0.0) {
            float gain = 1.0 + 0.8 * s.brightness * (1.0 - max3(lin.r, lin.g, lin.b));
            lin *= gain; y *= gain;
        }
        if (s.vibrance > 0.001) {
            float top = max3(lin.r, lin.g, lin.b), low = min3(lin.r, lin.g, lin.b);
            float sat = top > 1e-4 ? (top - low) / top : 0.0;
            float skin = smoothstep(0.0, 0.12, lin.r - lin.g) * smoothstep(0.0, 0.08, lin.g - lin.b)
                       * (1.0 - smoothstep(0.45, 0.80, sat));
            float boost = s.vibrance * 0.38 * smoothstep(0.012, 0.085, y) * (1.0 - sat * 0.75) * (1.0 - 0.72 * skin);
            boost = min(boost, max(0.0, min((1.0 - top) / max(top - y, 0.0001), low / max(y - low, 0.0001))));
            lin = clamp(mix(float3(y), lin, 1.0 + boost), 0.0, 1.0);
        }
        return select(float3(0.0), pow(max(lin, 1e-6), 1.0 / 2.2), lin > 1e-6);
    }

    // Y from 0 to 1, Cb and Cr from -0.5 to 0.5: what the controls add to each
    static float3 difference(float y, float2 c, constant Settings &s) {
        float kg = 1.0 - s.kr - s.kb;
        float r = y + 2.0 * (1.0 - s.kr) * c.y, b = y + 2.0 * (1.0 - s.kb) * c.x;
        float3 was = clamp(float3(r, (y - s.kr * r - s.kb * b) / kg, b), 0.0, 1.0);
        float3 d = controls(was, s) - was;
        float dy = s.kr * d.r + kg * d.g + s.kb * d.b;
        return float3(dy, (d.b - dy) / (2.0 * (1.0 - s.kb)), (d.r - dy) / (2.0 * (1.0 - s.kr)));
    }
    static float code10(float v) { return floor(clamp(v, 0.0, 1023.0 * 64.0 / 65535.0) * 65535.0 / 64.0 + 0.5) * 64.0 / 65535.0; }

    constexpr sampler smooth(coord::normalized, filter::linear, address::clamp_to_edge);

    // Chroma samples sit on every second column and between two rows
    kernel void luma(texture2d<float, access::read> yIn [[texture(0)]], texture2d<float, access::sample> cIn [[texture(1)]],
                     texture2d<float, access::write> yOut [[texture(2)]], constant Settings &s [[buffer(0)]],
                     uint2 at [[thread_position_in_grid]]) {
        if (at.x >= yOut.get_width() || at.y >= yOut.get_height()) return;
        float y = (yIn.read(at).r - s.yBlack) / s.yRange;
        float2 spot = float2(float(at.x) * 0.5 + 0.5, (float(at.y) + 0.5) * 0.5) / float2(cIn.get_width(), cIn.get_height());
        float2 c = (cIn.sample(smooth, spot).rg - s.cMid) / s.cRange;
        y += difference(y, c, s).x;
        yOut.write(float4(code10(y * s.outRange + s.outBlack)), at);
    }
    kernel void chroma(texture2d<float, access::read> yIn [[texture(0)]], texture2d<float, access::read> cIn [[texture(1)]],
                       texture2d<float, access::write> cOut [[texture(2)]], constant Settings &s [[buffer(0)]],
                       uint2 at [[thread_position_in_grid]]) {
        if (at.x >= cOut.get_width() || at.y >= cOut.get_height()) return;
        uint2 last = uint2(yIn.get_width() - 1, yIn.get_height() - 1);
        float y = (yIn.read(min(at * 2, last)).r + yIn.read(min(at * 2 + uint2(0, 1), last)).r) * 0.5;
        float2 c = (cIn.read(at).rg - s.cMid) / s.cRange;
        c += difference((y - s.yBlack) / s.yRange, c, s).yz;
        cOut.write(float4(code10(c.x * s.outSpan + s.outMid), code10(c.y * s.outSpan + s.outMid), 0.0, 0.0), at);
    }
    """

    private let device: MTLDevice
    private let queue: MTLCommandQueue
    private let luma: MTLComputePipelineState
    private let chroma: MTLComputePipelineState
    private var cache: CVMetalTextureCache?
    private var pool: CVPixelBufferPool?
    private var poolShape = (width: 0, height: 0, format: OSType(0))

    init?(device: MTLDevice? = MTLCreateSystemDefaultDevice()) {
        guard let device, let queue = device.makeCommandQueue(),
              let library = try? device.makeLibrary(source: Self.source, options: nil),
              let y = library.makeFunction(name: "luma"), let c = library.makeFunction(name: "chroma"),
              let luma = try? device.makeComputePipelineState(function: y),
              let chroma = try? device.makeComputePipelineState(function: c),
              CVMetalTextureCacheCreate(nil, nil, device, nil, &cache) == kCVReturnSuccess else { return nil }
        self.device = device
        self.queue = queue
        self.luma = luma
        self.chroma = chroma
    }

    private static func shape(_ format: OSType) -> (tenBit: Bool, full: Bool)? {
        switch format {
        case kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange: return (false, false)
        case kCVPixelFormatType_420YpCbCr8BiPlanarFullRange: return (false, true)
        case kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange: return (true, false)
        case kCVPixelFormatType_420YpCbCr10BiPlanarFullRange: return (true, true)
        default: return nil
        }
    }

    private static func tag(_ buffer: CVPixelBuffer, _ key: CFString) -> String {
        (CVBufferCopyAttachment(buffer, key, nil) as? String) ?? ""
    }

    /// Read from the frame, never guessed from the film's name. A frame without a transfer is SDR only as Rec. 709 or
    /// 601 video: with the wide BT.2020 colors it may be HDR that lost its tag.
    static func look(at buffer: CVPixelBuffer) -> SdrPicture.Frame {
        var frame = SdrPicture.Frame()
        frame.readable = shape(CVPixelBufferGetPixelFormatType(buffer)) != nil && CVPixelBufferGetIOSurface(buffer) != nil
        let transfer = tag(buffer, kCVImageBufferTransferFunctionKey), primaries = tag(buffer, kCVImageBufferColorPrimariesKey)
        if [kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ, kCVImageBufferTransferFunction_ITU_R_2100_HLG].contains(where: { $0 as String == transfer }) {
            frame.transfer = .hdr
        } else if transfer.isEmpty {
            frame.transfer = primaries == kCVImageBufferColorPrimaries_ITU_R_2020 as String ? .hdr : .sdr
        } else { frame.transfer = .sdr }
        return frame
    }

    private func texture(_ buffer: CVPixelBuffer, plane: Int, _ format: MTLPixelFormat, write: Bool) -> (CVMetalTexture, MTLTexture)? {
        guard let cache else { return nil }
        var made: CVMetalTexture?
        let usage: MTLTextureUsage = write ? [.shaderWrite] : [.shaderRead]
        CVMetalTextureCacheCreateTextureFromImage(nil, cache, buffer, [kCVMetalTextureUsage: usage.rawValue] as CFDictionary, format,
                                                  CVPixelBufferGetWidthOfPlane(buffer, plane), CVPixelBufferGetHeightOfPlane(buffer, plane), plane, &made)
        guard let made, let texture = CVMetalTextureGetTexture(made) else { return nil }
        return (made, texture)
    }

    private func makeOutput(width: Int, height: Int, full: Bool) -> CVPixelBuffer? {
        let format = full ? kCVPixelFormatType_420YpCbCr10BiPlanarFullRange : kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange
        if pool == nil || poolShape != (width, height, format) {
            pool = nil
            let wanted: [CFString: Any] = [kCVPixelBufferWidthKey: width, kCVPixelBufferHeightKey: height,
                                           kCVPixelBufferPixelFormatTypeKey: format, kCVPixelBufferMetalCompatibilityKey: true,
                                           kCVPixelBufferIOSurfacePropertiesKey: [CFString: Any]()]
            CVPixelBufferPoolCreate(nil, nil, wanted as CFDictionary, &pool)
            poolShape = (width, height, format)
        }
        guard let pool else { return nil }
        var made: CVPixelBuffer?
        // Six frames at most are on their way: a screen that holds on to more gets none, not the phone's memory
        CVPixelBufferPoolCreatePixelBufferWithAuxAttributes(nil, pool, [kCVPixelBufferPoolAllocationThresholdKey: 6] as CFDictionary, &made)
        return made
    }

    /// Calls done on a queue of its own with the new frame and the seconds the GPU took. False: not started.
    @discardableResult
    func run(_ input: CVPixelBuffer, _ want: SdrPicture, done: @escaping (CVPixelBuffer?, Double) -> Void) -> Bool {
        guard let shape = Self.shape(CVPixelBufferGetPixelFormatType(input)),
              let output = makeOutput(width: CVPixelBufferGetWidth(input), height: CVPixelBufferGetHeight(input), full: shape.full),
              let yIn = texture(input, plane: 0, shape.tenBit ? .r16Unorm : .r8Unorm, write: false),
              let cIn = texture(input, plane: 1, shape.tenBit ? .rg16Unorm : .rg8Unorm, write: false),
              let yOut = texture(output, plane: 0, .r16Unorm, write: true),
              let cOut = texture(output, plane: 1, .rg16Unorm, write: true),
              let commands = queue.makeCommandBuffer(), let encoder = commands.makeComputeCommandEncoder() else { return false }
        for key in [kCVImageBufferYCbCrMatrixKey, kCVImageBufferColorPrimariesKey, kCVImageBufferTransferFunctionKey,
                    kCVImageBufferPixelAspectRatioKey, kCVImageBufferCleanApertureKey, kCVImageBufferChromaLocationTopFieldKey] {
            if let value = CVBufferCopyAttachment(input, key, nil) { CVBufferSetAttachment(output, key, value, .shouldPropagate) }
            else { CVBufferRemoveAttachment(output, key) }      // the buffer was used before
        }
        let name = Self.tag(input, kCVImageBufferYCbCrMatrixKey)
        let matrix: SdrPicture.Matrix
        if name == kCVImageBufferYCbCrMatrix_ITU_R_601_4 as String { matrix = .bt601 }
        else if name == kCVImageBufferYCbCrMatrix_ITU_R_2020 as String { matrix = .bt2020 }
        else if name.isEmpty, CVPixelBufferGetHeight(input) < 720 { matrix = .bt601 }
        else { matrix = .bt709 }
        let from = SdrPicture.Levels(tenBit: shape.tenBit, full: shape.full), to = SdrPicture.Levels(tenBit: true, full: shape.full)
        var settings = [want.contrast, want.vibrance, want.brightness, matrix.k.r, matrix.k.b,
                        from.yBlack, from.yRange, from.cMid, from.cRange, to.yBlack, to.yRange, to.cMid, to.cRange].map { Float($0) }
        for (state, out) in [(luma, yOut.1), (chroma, cOut.1)] {
            encoder.setComputePipelineState(state)
            encoder.setTexture(yIn.1, index: 0)
            encoder.setTexture(cIn.1, index: 1)
            encoder.setTexture(out, index: 2)
            encoder.setBytes(&settings, length: settings.count * MemoryLayout<Float>.stride, index: 0)
            let w = state.threadExecutionWidth, h = max(1, state.maxTotalThreadsPerThreadgroup / w)
            encoder.dispatchThreadgroups(MTLSize(width: (out.width + w - 1) / w, height: (out.height + h - 1) / h, depth: 1),
                                         threadsPerThreadgroup: MTLSize(width: w, height: h, depth: 1))
        }
        encoder.endEncoding()
        commands.addCompletedHandler { finished in
            // The textures and the film's frame are held until the GPU is through with them
            withExtendedLifetime((input, yIn, cIn, yOut, cOut)) {
                done(finished.status == .completed ? output : nil, finished.gpuEndTime - finished.gpuStartTime)
            }
        }
        commands.commit()
        return true
    }

    func clear() {
        if let cache { CVMetalTextureCacheFlush(cache, 0) }
        pool = nil
    }
}
