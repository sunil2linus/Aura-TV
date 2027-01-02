import AVFoundation
import KSPlayer
import UIKit

/// What the page asked for and what is running, for the engine and Stream Info
@MainActor
final class SdrPictureStatus {
    static let shared = SdrPictureStatus()
    var wanted = SdrPicture() { didSet { if wanted != oldValue { view?.again() } } }
    /// Empty: running. See SdrPicture.reason.
    fileprivate(set) var reason = "off"
    fileprivate(set) var milliseconds = 0.0
    fileprivate weak var view: AuraVideoOutput?
    var floating = false { didSet { if floating != oldValue { view?.again() } } }
}

/// KSPlayer's own picture view with the picture controls over it. KSPlayer still decodes, keeps time and draws every frame;
/// this view takes the frame it has just drawn and shows a changed copy on top, one screen refresh later. Whenever that is
/// not possible the copy is taken away and the film's own picture is there at once. Only made while the controls are on.
/// Picture-in-picture uses the player's own layer. A film that Apple's player opens never comes here, so nothing
/// protected is ever read.
final class AuraVideoOutput: UIView, VideoOutput, OutputRenderSourceDelegate {
    private final class Screen: UIView {
        override class var layerClass: AnyClass { AVSampleBufferDisplayLayer.self }
        var display: AVSampleBufferDisplayLayer { layer as! AVSampleBufferDisplayLayer }
    }

    private let inner: MetalPlayView
    private let screen = Screen()
    private let metal = SdrPictureMetal()
    private var format: CMVideoFormatDescription?
    private var generation = 0
    private var busy = 0
    private var missed = 0
    private var times: [Double] = []
    private var fps = 24.0
    private var dolbyVision = false
    private var tooSlow = false

    weak var renderSource: OutputRenderSourceDelegate?
    var displayLayerDelegate: DisplayLayerDelegate? {
        get { inner.displayLayerDelegate }
        set { inner.displayLayerDelegate = newValue }
    }
    var options: KSOptions {
        get { inner.options }
        set { inner.options = newValue; restart() }
    }
    var displayLayer: AVSampleBufferDisplayLayer { inner.displayLayer }
    var pixelBuffer: PixelBufferProtocol? { inner.pixelBuffer }

    init(options: KSOptions) {
        inner = MetalPlayView(options: options)
        super.init(frame: .zero)
        inner.renderSource = self
        for view in [inner, screen] as [UIView] {
            view.frame = bounds
            view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            addSubview(view)
        }
        screen.isHidden = true
        screen.isUserInteractionEnabled = false
        screen.display.videoGravity = .resizeAspect
        SdrPictureStatus.shared.view = self
        SdrPictureStatus.shared.reason = metal == nil ? "format" : "off"
    }

    @available(*, unavailable)
    required init?(coder _: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override var contentMode: UIView.ContentMode {
        didSet {
            inner.contentMode = contentMode
            switch contentMode {
            case .scaleToFill: screen.display.videoGravity = .resize
            case .scaleAspectFill: screen.display.videoGravity = .resizeAspectFill
            default: screen.display.videoGravity = .resizeAspect
            }
        }
    }

    func play() { inner.play() }
    func pause() { inner.pause() }
    func readNextFrame() { inner.readNextFrame() }
    func flush() {
        hide()
        inner.flush()
    }
    func invalidate() {
        inner.invalidate()
        hide()
        metal?.clear()
    }

    private func restart() {
        hide()
        tooSlow = false
        times = []
        missed = 0
    }

    private func hide() {
        generation += 1
        format = nil
        guard !screen.isHidden else { return }
        screen.isHidden = true
        screen.display.flushAndRemoveImage()
    }

    // MARK: - OutputRenderSourceDelegate: between the player and its view

    func getVideoOutputRender(force: Bool) -> VideoVTBFrame? {
        guard let frame = renderSource?.getVideoOutputRender(force: force) else { return nil }
        dolbyVision = frame.isDovi
        fps = frame.fps > 0 ? Double(frame.fps) : 24
        return frame
    }
    func getAudioOutputRender() -> AudioFrame? { renderSource?.getAudioOutputRender() }
    func setAudio(time: CMTime, position: Int64) { renderSource?.setAudio(time: time, position: position) }
    func setVideo(time: CMTime, position: Int64) {
        renderSource?.setVideo(time: time, position: position)
        change()
    }

    // MARK: -

    /// The same frame once more: a control moved while the film is paused
    func again() { change() }

    private func change() {
        let status = SdrPictureStatus.shared
        guard let metal, let buffer = inner.pixelBuffer?.cvPixelBuffer else {
            if inner.pixelBuffer != nil { status.reason = status.wanted.changes ? "format" : "off"; hide() }
            return
        }
        var frame = SdrPictureMetal.look(at: buffer)
        frame.dolbyVision = dolbyVision
        let device = ProcessInfo.processInfo
        let now = SdrPicture.Conditions(metal: true, floating: status.floating, lowPower: device.isLowPowerModeEnabled,
                                        hot: device.thermalState == .serious || device.thermalState == .critical, tooSlow: tooSlow)
        let reason = status.wanted.reason(frame, now)
        if reason != status.reason {
            VodTrace.log("SDR", "picture controls " + (reason.isEmpty ? "run" : "rest: " + reason))
            status.reason = reason
        }
        guard reason.isEmpty else { hide(); return }
        guard busy < 2 else { late(); return }
        let asked = generation
        busy += 1
        let started = metal.run(buffer, status.wanted) { [weak self] made, seconds in
            DispatchQueue.main.async { self?.finished(made, seconds, asked) }
        }
        if !started { busy -= 1; late() }
    }

    private func late() {
        missed += 1
        if missed >= 24 { giveUp() }
    }

    private func finished(_ made: CVPixelBuffer?, _ seconds: Double, _ asked: Int) {
        busy -= 1
        guard asked == generation else { return }
        guard let made else { late(); return }
        times.append(seconds)
        if times.count >= 48 {
            let mean = times.reduce(0, +) / Double(times.count)
            SdrPictureStatus.shared.milliseconds = mean * 1000
            times = []
            missed = 0
            // Half of a frame's time belongs to everything else that the GPU draws
            if mean > 0.5 / max(fps, 24) { giveUp(); return }
        }
        show(made)
    }

    private func giveUp() {
        tooSlow = true
        SdrPictureStatus.shared.reason = "slow"
        VodTrace.log("SDR", "picture controls rest: slow")
        hide()
    }

    private func show(_ buffer: CVPixelBuffer) {
        if format.map({ !CMVideoFormatDescriptionMatchesImageBuffer($0, imageBuffer: buffer) }) ?? true {
            format = nil
            CMVideoFormatDescriptionCreateForImageBuffer(allocator: nil, imageBuffer: buffer, formatDescriptionOut: &format)
        }
        guard let format else { return }
        var timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: .zero, decodeTimeStamp: .invalid)
        var sample: CMSampleBuffer?
        CMSampleBufferCreateReadyWithImageBuffer(allocator: nil, imageBuffer: buffer, formatDescription: format,
                                                 sampleTiming: &timing, sampleBufferOut: &sample)
        guard let sample else { return }
        if let all = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: true) as? [NSMutableDictionary], let first = all.first {
            first[kCMSampleAttachmentKey_DisplayImmediately] = true
        }
        if screen.display.status == .failed || screen.display.requiresFlushToResumeDecoding { screen.display.flush() }
        screen.display.enqueue(sample)
        screen.isHidden = false
    }
}
