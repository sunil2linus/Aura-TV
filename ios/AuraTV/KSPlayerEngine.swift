import UIKit
import AVFoundation
import AVKit
import MediaPlayer
import KSPlayer

/// Native video engine wrapping KSPlayer (FFmpeg / KSMEPlayer + VideoToolbox hardware decoding)
/// behind Aura TV's AVPlay-compatible JS event contract (__aplEvent / __aplSync).
/// Movies with Dolby Digital Plus in MP4 or HLS start in Apple's player instead (see ApplePlayback).
final class KSPlayerEngine: NSObject, KSPlayerLayerDelegate, AVPlayerItemLegibleOutputPushDelegate,
                            AVPictureInPictureControllerDelegate {
    private let container: UIView
    private let eventHandler: (String, String?) -> Void
    private let statePusher: ([String: Any]) -> Void

    private var playerLayer: KSPlayerLayer?
    private var currentURL: URL?
    private var pendingURL: String?
    private var pendingUserAgent: String?
    private var pendingStartMs: Int64 = 0
    private var pendingOneUse = false
    private var wantPlay = false
    private var prepared = false
    private var suspended = false
    private var isFullScreenRect = true
    private var lastRect: (x: Double, y: Double, w: Double, h: Double) = (0, 0, 1920, 1080)
    private var fillMode = false
    private var audioDelayMs = 0
    private var subtitlesEnabled = false
    private var lastSubtitleIndex = 0
    private let captions = SubtitleModel()
    private let captionImage = UIImageView()
    private var terminal = false
    private var throughputSample: (time: TimeInterval, bytes: Int64)?
    private var safeBottomInset: CGFloat = 0

    private var durationMs: Double = 0
    private var positionMs: Double = 0
    private var lastSummary = ""
    private var currentTitle = "Aura TV"

    private var audioTracks: [MediaPlayerTrack] = []
    private var textTracks: [MediaPlayerTrack] = []
    private var videoTracks: [MediaPlayerTrack] = []
    private var videoOverride = -1

    private var tracksJson = "[]"
    private var currentJson = "[]"
    private var videoJson = "{}"
    private var statsJson = "{}"

    private var statsTimer: Timer?

    // Apple's player
    private var isLive = false
    private var openToken = 0
    private var plan: ApplePlayback.Plan?
    private var appleFailed = Set<URL>()
    private var appleTry: (url: URL, at: TimeInterval, moved: Bool)?
    private var appleAudio: [AVMediaSelectionOption] = []
    private var appleText: [AVMediaSelectionOption] = []
    private var captionOutput: AVPlayerItemLegibleOutput?
    private var lastAudioIndex = -1
    private var replaced = false
    private var probeTask: Task<Void, Never>?
    /// What the link of this title was found to hold: the same link opened again is not looked at twice.
    private var probed: (url: URL, plan: ApplePlayback.Plan?)?
    private var leftFor = ""
    private var toldPageAt: TimeInterval = 0

    // Picture-in-picture
    private var autoPip = false
    private weak var pipController: AVPictureInPictureController?
    private(set) var pipActive = false {
        didSet { SdrPictureStatus.shared.floating = pipActive }
    }
    private var pipRestoring = false
    /// true when the floating window opens, false when it closes.
    var onPip: ((Bool) -> Void)?

    /// What the user had chosen when iOS threw the audio system away (mediaServicesWereReset).
    private struct Kept { let wantPlay, suspended, subtitles: Bool; let audio, text: Int; let positionMs: Double }
    private var kept: Kept?
    private var currentUserAgent: String?
    /// What the channel with sound introduces itself as; the silent Multiview tiles do the same.
    var agent: String { currentUserAgent ?? "Aura TV (iOS)" }

    init(container: UIView,
         onEvent: @escaping (String, String?) -> Void,
         onSyncState: @escaping ([String: Any]) -> Void) {
        self.container = container
        self.eventHandler = onEvent
        self.statePusher = onSyncState
        super.init()
        configureAudioSession()
        setupRemoteCommands()
        observeAudioSession()
    }

    deinit {
        NotificationCenter.default.removeObserver(self)
    }

    private var preferStereo = false
    private var allowApplePlayer = true
    private var preferSpatial = false

    private func applyOutputPreference() {
        let session = AVAudioSession.sharedInstance()
        let maximum = session.maximumOutputNumberOfChannels
        guard maximum > 0 else { return }
        let requested = min(maximum, preferStereo ? 2 : 8)
        if session.preferredOutputNumberOfChannels != requested {
            try? session.setPreferredOutputNumberOfChannels(requested)
        }
    }

    private func configureAudioSession() {
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(.playback, mode: .moviePlayback, options: [.allowAirPlay, .allowBluetoothA2DP])
            try? session.setSupportsMultichannelContent(!preferStereo)
            try session.setActive(true)
            applyOutputPreference()
        } catch {
            VodTrace.log("AUDIO", "session setup err: \(error.localizedDescription)")
        }
    }

    private func observeAudioSession() {
        let nc = NotificationCenter.default
        nc.addObserver(self, selector: #selector(handleAudioInterruption(_:)),
                       name: AVAudioSession.interruptionNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleAudioRouteChange(_:)),
                       name: AVAudioSession.routeChangeNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleMediaReset),
                       name: AVAudioSession.mediaServicesWereResetNotification, object: nil)
    }

    /// iOS restarted its media service: every player and the audio session of before are dead. The same title is opened
    /// again where it was, playing or paused as it was, with its tracks. The page is not told, nothing changed for it.
    @objc private func handleMediaReset() {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            VodTrace.log("AUDIO", "media services were reset")
            self.configureAudioSession()
            guard let url = self.currentURL, !self.terminal, self.playerLayer != nil else { return }
            // Not ready yet: the page still waits for "prepared", so this is an ordinary open.
            let keep = self.prepared ? Kept(wantPlay: self.wantPlay, suspended: self.suspended, subtitles: self.subtitlesEnabled,
                                            audio: self.lastAudioIndex, text: self.lastSubtitleIndex, positionMs: self.positionMs) : nil
            let start = self.isLive ? 0 : max(self.positionMs, (self.playerLayer?.options.startPlayTime ?? 0) * 1000)
            self.openInternal(url: url, startMs: Int64(start), userAgent: self.currentUserAgent, keep: keep)
        }
    }

    @objc private func handleAudioInterruption(_ note: Notification) {
        guard let info = note.userInfo,
              let typeVal = info[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: typeVal) else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            if type == .began {
                VodTrace.log("AUDIO", "interrupted")
                self.playerLayer?.pause()
                self.emit("focussuppressed", "true")
                self.updateNowPlaying()
            } else if type == .ended {
                self.emit("focussuppressed", "false")
                let optVal = (info[AVAudioSessionInterruptionOptionKey] as? UInt) ?? 0
                let opts = AVAudioSession.InterruptionOptions(rawValue: optVal)
                if opts.contains(.shouldResume) && self.wantPlay && !self.suspended {
                    try? AVAudioSession.sharedInstance().setActive(true)
                    self.playerLayer?.play()
                } else {
                    // KSPlayer resumes by itself after every interruption, also a film the user had paused before it.
                    self.playerLayer?.pause()
                    if !self.suspended && self.wantPlay {
                        // iOS does not allow an automatic return: the page shows Play.
                        self.wantPlay = false
                        self.emit("focuslost", nil)
                    }
                }
                self.updateNowPlaying()
            }
        }
    }

    @objc private func handleAudioRouteChange(_ note: Notification) {
        guard let info = note.userInfo,
              let reasonVal = info[AVAudioSessionRouteChangeReasonKey] as? UInt,
              let reason = AVAudioSession.RouteChangeReason(rawValue: reasonVal),
              reason == .oldDeviceUnavailable || reason == .newDeviceAvailable || reason == .routeConfigurationChange else { return }
        DispatchQueue.main.async { [weak self] in self?.applyOutputPreference() }
        guard reason == .oldDeviceUnavailable else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self, self.wantPlay else { return }
            self.wantPlay = false
            self.playerLayer?.pause()
            self.setIdleDisabled(false)
            self.emit("focuslost", nil)
            self.updateNowPlaying()
        }
    }

    func setSafeBottomInset(_ inset: CGFloat) {
        safeBottomInset = max(0, inset)
    }

    private func attachPlayerView(of layer: KSPlayerLayer) {
        layer.player.contentMode = fillMode ? .scaleAspectFill : .scaleAspectFit
        for sub in container.subviews where sub !== captionImage {
            sub.removeFromSuperview()
        }
        if let pView = layer.player.view {
            pView.translatesAutoresizingMaskIntoConstraints = true
            pView.frame = container.bounds
            pView.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            pView.contentMode = fillMode ? .scaleAspectFill : .scaleAspectFit
            container.insertSubview(pView, at: 0)
        }
        if captionImage.superview !== container {
            captionImage.contentMode = .scaleAspectFit
            captionImage.isUserInteractionEnabled = false
            container.addSubview(captionImage)
        } else {
            container.bringSubviewToFront(captionImage)
        }
    }

    // MARK: - AVPlay Bridge Commands

    func setPendingURL(_ urlStr: String) {
        // Stop callbacks from the previous item before the next prepare request.
        playerLayer?.delegate = nil
        openToken += 1
        probeTask?.cancel()
        pendingURL = urlStr
        isLive = false
        pendingOneUse = false
        pendingUserAgent = nil
        pendingStartMs = 0
    }

    func prepare() {
        guard let urlStr = pendingURL, let url = URL(string: urlStr) else {
            emit("error", "\"INVALID_URL\"")
            return
        }
        pendingURL = nil
        openInternal(url: url, startMs: pendingStartMs, userAgent: pendingUserAgent)
    }

    private func openInternal(url: URL, startMs: Int64, userAgent: String?, keep: Kept? = nil) {
        let oneUse = pendingOneUse
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.probeTask?.cancel()
            self.teardownLayer()
            self.configureAudioSession()

            // A stream that Apple's player opened but never moved goes straight to FFmpeg on the next try.
            if let last = self.appleTry, last.url == url, !last.moved,
               ProcessInfo.processInfo.systemUptime - last.at > 10 { self.appleFailed.insert(url) }
            self.appleTry = nil
            self.terminal = false
            self.currentURL = url
            self.currentUserAgent = userAgent
            self.leftFor = ""
            self.prepared = false
            self.kept = keep
            self.wantPlay = true
            self.durationMs = 0
            self.positionMs = 0
            self.lastSummary = ""
            self.videoOverride = -1
            self.audioTracks = []
            self.textTracks = []
            self.videoTracks = []
            self.tracksJson = "[]"
            self.currentJson = "[]"
            self.videoJson = "{}"
            self.statsJson = "{}"
            self.pushMirror()

            self.setIdleDisabled(true)

            let options = KSOptions()
            options.hardwareDecode = true
            options.registerRemoteControll = false
            options.videoDelay = -Double(self.audioDelayMs) / 1000.0
            options.startPlayTime = startMs > 0 ? Double(startMs) / 1000.0 : 0
            options.userAgent = userAgent ?? "Aura TV (iOS)"
            options.display = .plane
            if let ua = userAgent, !ua.isEmpty {
                options.appendHeader(["User-Agent": ua])
            }

            self.openToken += 1
            let token = self.openToken
            guard self.allowApplePlayer, !self.preferStereo, !self.isLive, !oneUse, self.audioDelayMs == 0,
                  !self.appleFailed.contains(url), ApplePlayback.worthProbing(url) else {
                self.start(url: url, options: options, plan: nil)
                return
            }
            if let known = self.probed, known.url == url {
                self.start(url: url, options: options, plan: known.plan)
                return
            }
            self.probed = nil
            var decided = false
            let decide: @MainActor (ApplePlayback.Plan?) -> Void = { [weak self] plan in
                guard let self, !decided, token == self.openToken else { return }
                decided = true
                self.probeTask?.cancel()
                self.start(url: url, options: options, plan: plan)
            }
            let avOptions = options.avOptions
            self.probeTask = Task { @MainActor [weak self] in
                let plan = await ApplePlayback.probe(url, avOptions: avOptions)
                guard !Task.isCancelled else { return }
                if let self, token == self.openToken { self.probed = (url, plan) }
                decide(plan)
            }
            Task { @MainActor in
                try? await Task.sleep(nanoseconds: 5_000_000_000)
                decide(nil)
            }
        }
    }

    @MainActor
    private func start(url: URL, options: KSOptions, plan: ApplePlayback.Plan?) {
        self.plan = plan
        if plan != nil {
            KSOptions.firstPlayerType = KSAVPlayer.self
            KSOptions.secondPlayerType = KSMEPlayer.self
            options.isAccurateSeek = true
            options.avOptions = ApplePlayback.options(options.avOptions, mime: plan?.mime)
            appleTry = (url, ProcessInfo.processInfo.systemUptime, false)
        } else {
            KSOptions.firstPlayerType = KSMEPlayer.self
            KSOptions.secondPlayerType = KSAVPlayer.self
        }
        // iOS only spatializes surround sound (with head tracking) that reaches it through this renderer.
        // KSPlayer reads the type when it creates the FFmpeg engine, also when that takes over from Apple's player.
        if preferSpatial && !isLive {
            KSOptions.audioPlayerType = AudioRendererPlayer.self
        } else {
            KSOptions.audioPlayerType = AudioEnginePlayer.self
        }
        // The picture controls sit in the FFmpeg player's view, which KSPlayer makes with that player, also when it takes
        // over from Apple's. Off, or for a channel, its own view is used, as before 1.5.0.200.
        KSOptions.videoPlayerType = !isLive && SdrPictureStatus.shared.wanted.changes ? AuraVideoOutput.self : MetalPlayView.self
        KSOptions.isAutoPlay = false
        // Picture-in-picture is armed here (armPip), by the page's setting, not by KSPlayer.
        KSOptions.canStartPictureInPictureAutomaticallyFromInline = false

        VodTrace.log("KSP", "open engine=\(plan == nil ? "ffmpeg" : "apple") atmosTracks=\(plan?.atmosTrackIDs.count ?? 0) startMs=\(Int(options.startPlayTime * 1000))")
        let layer = KSPlayerLayer(url: url, isAutoPlay: false, options: options, delegate: self)
        playerLayer = layer
        container.isHidden = false
        attachPlayerView(of: layer)
        applyLayout(viewportW: container.superview?.bounds.width ?? 1920,
                    viewportH: container.superview?.bounds.height ?? 1080)
        setupRemoteCommands()
        layer.prepareToPlay()
        if plan != nil, let apple = layer.player as? KSAVPlayer {
            // KSAVPlayer sets its own audio session category when it is created.
            try? AVAudioSession.sharedInstance().setSupportsMultichannelContent(true)
            apple.player.appliesMediaSelectionCriteriaAutomatically = false
            let token = openToken
            Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: 12_000_000_000)
                guard let self, token == self.openToken, !self.prepared else { return }
                self.leaveApplePlayer("start_timeout")
            }
        }
        startStatsTimer()
        updateNowPlaying()
    }

    /// Continues the same film in the FFmpeg engine from the current position.
    @MainActor
    private func leaveApplePlayer(_ reason: String) {
        guard let layer = playerLayer, let url = currentURL, !terminal, layer.player is KSAVPlayer, plan != nil else { return }
        VodTrace.log("KSP", "apple->ffmpeg \(reason)")
        leftFor = reason
        if positionMs > 0 { layer.options.startPlayTime = positionMs / 1000.0 }
        let old = layer.player
        old.delegate = nil
        old.shutdown()
        layer.player = KSMEPlayer(url: url, options: layer.options)
    }

    /// `fromPage`: the page asks as soon as a video is ready, also when the app was left while it loaded. It then
    /// starts when the app is back (restore). The lock screen's own play button starts it at once.
    func play(fromPage: Bool = false) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.wantPlay = true
            if fromPage && self.suspended { return }
            self.suspended = false
            self.playerLayer?.play()
            self.setIdleDisabled(true)
            self.updateNowPlaying()
        }
    }

    func pause() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.wantPlay = false
            self.playerLayer?.pause()
            self.setIdleDisabled(false)
            self.updateNowPlaying()
        }
    }

    func stop() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.wantPlay = false
            self.playerLayer?.pause()
            self.setIdleDisabled(false)
            self.updateNowPlaying()
        }
    }

    func close() {
        openToken += 1
        pendingURL = nil
        probeTask?.cancel()
        playerLayer?.delegate = nil
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.wantPlay = false
            self.prepared = false
            self.currentURL = nil
            self.kept = nil
            self.probed = nil
            self.teardownLayer()
            self.container.isHidden = true
            self.durationMs = 0
            self.positionMs = 0
            self.tracksJson = "[]"
            self.currentJson = "[]"
            self.videoJson = "{}"
            self.statsJson = "{}"
            self.pushMirror()
            self.setIdleDisabled(false)
            MPNowPlayingInfoCenter.default().nowPlayingInfo = nil
        }
    }

    func seek(ms: Double, id: Int) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let layer = self.playerLayer else { return }
            let clampedSec = max(0, ms / 1000.0)
            let selected = self.captions.selectedSubtitleInfo
            self.clearCues()
            self.captions.selectedSubtitleInfo = selected
            self.positionMs = clampedSec * 1000.0
            self.pushMirror()
            layer.seek(time: clampedSec, autoPlay: self.wantPlay && !self.suspended) { [weak self, weak layer] finished in
                DispatchQueue.main.async {
                    guard let self, let layer, layer === self.playerLayer, !self.terminal else { return }
                    if !finished { VodTrace.log("KSP", "seek interrupted at \(Int(clampedSec))s") }
                    if id != 0 { self.emit("seeked", String(id)) }
                    self.updateNowPlaying()
                }
            }
        }
    }

    func setRect(x: Double, y: Double, w: Double, h: Double) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.lastRect = (x, y, w, h)
            self.isFullScreenRect = (x <= 1 && y <= 1 && w >= 1919 && h >= 1079)
            let parentBounds = self.container.superview?.bounds ?? .zero
            self.applyLayout(viewportW: parentBounds.width, viewportH: parentBounds.height)
        }
    }

    func applyLayout(viewportW: CGFloat, viewportH: CGFloat) {
        guard viewportW > 0 && viewportH > 0 else { return }
        if isFullScreenRect {
            container.frame = CGRect(x: 0, y: 0, width: viewportW, height: viewportH)
        } else {
            let sx = viewportW / 1920.0
            let sy = viewportH / 1080.0
            container.frame = CGRect(
                x: CGFloat(lastRect.x) * sx,
                y: CGFloat(lastRect.y) * sy,
                width: CGFloat(lastRect.w) * sx,
                height: CGFloat(lastRect.h) * sy
            )
        }
        playerLayer?.player.view?.frame = container.bounds
        let bounds = container.bounds
        let capH = bounds.height * 0.24
        let capY = max(bounds.height * 0.56, bounds.height - capH - max(bounds.height * 0.08, safeBottomInset + 18))
        captionImage.frame = CGRect(x: bounds.width * 0.05, y: capY,
                                    width: bounds.width * 0.9, height: capH)
    }

    func setDisplayMethod(_ method: String) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.fillMode = method.contains("FULL_SCREEN")
            self.playerLayer?.player.contentMode = self.fillMode ? .scaleAspectFill : .scaleAspectFit
            self.playerLayer?.player.view?.contentMode = self.fillMode ? .scaleAspectFill : .scaleAspectFit
        }
    }

    func setProperty(key: String, value: String) {
        switch key {
        case "AURA_AUDIO_MODE":
            preferStereo = value == "stereo"
            allowApplePlayer = value != "compat"
            preferSpatial = value == "spatial"
        case "AURA_IS_LIVE":
            isLive = value == "1"
        case "AURA_SDR_PICTURE":
            let picture = SdrPicture(value)
            DispatchQueue.main.async { SdrPictureStatus.shared.wanted = picture }
        case "AURA_ONE_USE":
            pendingOneUse = value == "1"
        case "AURA_START_MS":
            pendingStartMs = max(0, Int64(value.trimmingCharacters(in: .whitespaces)) ?? 0)
        case "USER_AGENT":
            pendingUserAgent = value.isEmpty ? nil : value
        case "AURA_TITLE":
            let t = value.trimmingCharacters(in: .whitespacesAndNewlines)
            currentTitle = t.isEmpty ? "Aura TV" : t
            DispatchQueue.main.async { [weak self] in self?.updateNowPlaying() }
        default:
            break
        }
    }

    func selectTrack(type: String, index: Int) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let player = self.playerLayer?.player else { return }
            if type == "AUDIO" { self.lastAudioIndex = index }
            if type == "AUDIO", self.appleAudio.indices.contains(index) {
                self.selectApple(self.appleAudio[index], for: .audible)
            } else if type == "TEXT", self.appleText.indices.contains(index) {
                self.subtitlesEnabled = true
                self.lastSubtitleIndex = index
                self.clearCues()
                self.selectApple(self.appleText[index], for: .legible)
            } else if type == "AUDIO", index >= 0 && index < self.audioTracks.count {
                let track = self.audioTracks[index]
                track.selectOn(player)
            } else if type == "TEXT", index >= 0 && index < self.textTracks.count {
                self.subtitlesEnabled = true
                self.lastSubtitleIndex = index
                let track = self.textTracks[index]
                self.clearCues()
                track.selectOn(player)
                self.captions.selectedSubtitleInfo = track as? (any SubtitleInfo)
                self.renderCues(at: player.currentPlaybackTime)
            }
            self.refreshTracks()
        }
    }

    func selectVideo(index: Int) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let player = self.playerLayer?.player else { return }
            if index >= 0 && index < self.videoTracks.count {
                self.videoOverride = index
                let track = self.videoTracks[index]
                track.selectOn(player)
            } else {
                self.videoOverride = -1
            }
            self.refreshTracks()
        }
    }

    private func clearCues() {
        captions.selectedSubtitleInfo = nil
        _ = captions.subtitle(currentTime: 0)
        captionImage.image = nil
        emit("subtitle", "\"\"")
    }

    private func renderCues(at time: TimeInterval) {
        guard plan == nil, subtitlesEnabled, time.isFinite, captions.subtitle(currentTime: time) else { return }
        captionImage.image = captions.parts.compactMap { $0.image }.first
        emitCue(captions.parts.compactMap { $0.text?.string }.joined(separator: "\n"))
    }

    private func emitCue(_ text: String) {
        let json = VodTrace.jsonString([text])
        emit("subtitle", String(json.dropFirst().dropLast()))
    }

    func setSubtitles(on: Bool) {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.subtitlesEnabled = on
            if !on {
                self.clearCues()
                if self.plan != nil { self.selectApple(nil, for: .legible) }
                for track in self.textTracks where track.isEnabled { track.isEnabled = false }
                self.refreshTracks()
            } else if !self.appleText.isEmpty {
                let idx = self.appleText.indices.contains(self.lastSubtitleIndex) ? self.lastSubtitleIndex : 0
                self.lastSubtitleIndex = idx
                self.selectApple(self.appleText[idx], for: .legible)
                self.refreshTracks()
            } else if let player = self.playerLayer?.player, !self.textTracks.isEmpty {
                let idx = (self.lastSubtitleIndex >= 0 && self.lastSubtitleIndex < self.textTracks.count) ? self.lastSubtitleIndex : 0
                let track = self.textTracks[idx]
                track.selectOn(player)
                self.captions.selectedSubtitleInfo = track as? (any SubtitleInfo)
                self.renderCues(at: player.currentPlaybackTime)
                self.refreshTracks()
            }
        }
    }

    func setAudioDelay(ms: Int) {
        let clamped = max(-2000, min(2000, ms))
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.audioDelayMs = clamped
            self.playerLayer?.options.videoDelay = -Double(clamped) / 1000.0
            // Apple's player has no audio delay.
            if clamped != 0 { self.leaveApplePlayer("audio_delay") }
        }
    }

    /// Plays on without the app's own screen: in the floating window, or on a television over AirPlay.
    @MainActor
    var playsElsewhere: Bool { pipActive || (playerLayer?.player.isExternalPlaybackActive ?? false) }

    func suspend() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let layer = self.playerLayer, !self.suspended, !self.playsElsewhere else { return }
            self.suspended = true
            layer.pause()
        }
    }

    func restore() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self, let layer = self.playerLayer, self.suspended else { return }
            self.suspended = false
            // What the user wants now, not when the app was left: paused meanwhile from the lock screen stays paused.
            if self.wantPlay { layer.play() }
        }
    }

    func release() {
        if Thread.isMainThread {
            teardownLayer()
        } else {
            DispatchQueue.main.async { [weak self] in
                self?.teardownLayer()
            }
        }
        setIdleDisabled(false)
    }

    // MARK: - Apple's player: audio and subtitle choices

    @MainActor
    private var appleItem: AVPlayerItem? {
        plan == nil ? nil : (playerLayer?.player as? KSAVPlayer)?.player.currentItem
    }

    @MainActor
    private func readAppleChoices() {
        guard let plan, let item = appleItem else { return }
        // In a file every audio track is listed by KSPlayer. HLS only lists the one that is playing.
        if plan.hls, let group = item.asset.mediaSelectionGroup(forMediaCharacteristic: .audible), group.options.count > 1 {
            appleAudio = group.options
        }
        if let group = item.asset.mediaSelectionGroup(forMediaCharacteristic: .legible) {
            appleText = AVMediaSelectionGroup.mediaSelectionOptions(from: group.options, withoutMediaCharacteristics: [.containsOnlyForcedSubtitles])
            // The page draws the lines, so the player must not.
            let output = AVPlayerItemLegibleOutput()
            output.suppressesPlayerRendering = true
            output.setDelegate(self, queue: .main)
            item.add(output)
            captionOutput = output
            item.select(nil, in: group)
        }
    }

    @MainActor
    private func selectApple(_ option: AVMediaSelectionOption?, for characteristic: AVMediaCharacteristic) {
        guard let item = appleItem, let group = item.asset.mediaSelectionGroup(forMediaCharacteristic: characteristic) else { return }
        item.select(option, in: group)
    }

    func legibleOutput(_ output: AVPlayerItemLegibleOutput, didOutputAttributedStrings strings: [NSAttributedString],
                       nativeSampleBuffers nativeSamples: [Any], forItemTime itemTime: CMTime) {
        guard output === captionOutput, subtitlesEnabled else { return }
        emitCue(strings.map { $0.string }.joined(separator: "\n"))
    }

    // MARK: - KSPlayerLayerDelegate

    @MainActor
    func player(layer: KSPlayerLayer, state: KSPlayerState) {
        guard layer === self.playerLayer else { return }
        guard !terminal else { return }
        switch state {
        case .initialized:
            // KSPlayer 2.3.4 only auto-prepares a replacement when autoplay is on.
            // Its delegate runs in willSet, so inspect the final state on the next turn,
            // and reattach the replacement KSAVPlayer view so fallback never renders black.
            DispatchQueue.main.async { [weak self, weak layer] in
                guard let self, let layer, layer === self.playerLayer, !self.terminal else { return }
                if layer.player is KSMEPlayer, self.plan != nil {
                    VodTrace.log("KSP", "now in ffmpeg")
                    // A sound delay is the user's choice, not a fault: at 0 the link may use Apple's player again.
                    if let url = self.currentURL, self.leftFor != "audio_delay" { self.appleFailed.insert(url) }
                    layer.options.isAccurateSeek = false
                    self.forgetApple()
                } else if layer.state != .initialized {
                    return
                }
                self.attachPlayerView(of: layer)
                if layer.state == .initialized { layer.prepareToPlay() }
            }
        case .buffering:
            self.emit("buffering", "true")
        case .readyToPlay:
            let dur = layer.player.duration
            self.durationMs = (dur.isFinite && dur > 0) ? dur * 1000.0 : 0
            if self.plan != nil, self.appleText.isEmpty, self.captionOutput == nil { self.readAppleChoices() }
            self.refreshTracks()
            self.armPip()
            if !self.prepared {
                self.prepared = true
                // Apple's player has no start position of its own.
                if self.plan != nil, layer.options.startPlayTime > 0 {
                    layer.player.seek(time: layer.options.startPlayTime) { _ in }
                }
                VodTrace.log("KSP", "ready durMs=\(Int(self.durationMs))")
                self.pushMirror()
                if let kept = self.kept {
                    self.kept = nil
                    self.wantPlay = kept.wantPlay
                    self.suspended = kept.suspended
                    if kept.audio >= 0 { self.selectTrack(type: "AUDIO", index: kept.audio) }
                    self.lastSubtitleIndex = kept.text
                    if kept.subtitles { self.setSubtitles(on: true) }
                    if kept.wantPlay && !kept.suspended { layer.play() }
                    self.setIdleDisabled(kept.wantPlay)
                } else {
                    self.emit("prepared", nil)
                }
            } else if self.replaced {
                self.replaced = false
                if self.lastAudioIndex >= 0 { self.selectTrack(type: "AUDIO", index: self.lastAudioIndex) }
                if self.subtitlesEnabled { self.setSubtitles(on: true) }
            }
            self.emit("buffering", "false")
            self.updateNowPlaying()
        case .bufferFinished:
            self.emit("buffering", "false")
        case .paused:
            self.updateNowPlaying()
        case .playedToTheEnd, .error:
            // The finish delegate below is the single terminal event source.
            break
        default:
            break
        }
    }

    @MainActor
    func player(layer: KSPlayerLayer, currentTime: TimeInterval, totalTime: TimeInterval) {
        guard layer === self.playerLayer else { return }
        guard !terminal else { return }
        if totalTime.isFinite && totalTime > 0 {
            self.durationMs = totalTime * 1000.0
        }
        if currentTime.isFinite && currentTime >= 0 {
            self.renderCues(at: currentTime)
            if self.plan != nil, self.prepared {
                if layer.player.isPlaying, currentTime > layer.options.startPlayTime { self.appleTry?.moved = true }
                // Where FFmpeg continues if Apple's player fails.
                if currentTime > 0 { layer.options.startPlayTime = currentTime }
            }
            self.positionMs = currentTime * 1000.0
            guard self.pageListens() else { return }
            self.pushMirror()
            self.emit("time", String(Int64(self.positionMs)))
        }
    }

    @MainActor
    func player(layer: KSPlayerLayer, finish error: Error?) {
        guard layer === self.playerLayer, !terminal else { return }
        terminal = true
        wantPlay = false
        clearCues()
        statsTimer?.invalidate()
        updateNowPlaying()
        if let error = error {
            VodTrace.log("KSP", "finish error: \(error.localizedDescription)")
            let quoted = VodTrace.jsonString([error.localizedDescription])
            let inner = String(quoted.dropFirst().dropLast())
            self.emit("error", inner)
        } else {
            self.emit("ended", nil)
        }
        self.setIdleDisabled(false)
    }

    @MainActor
    func player(layer: KSPlayerLayer, bufferedCount: Int, consumeTime: TimeInterval) {
        // Required KSPlayerLayerDelegate conformance (no-op)
    }

    // MARK: - Track & Stats Serialization (AVPlay Schema)

    @MainActor
    private func selectedApple(_ characteristic: AVMediaCharacteristic) -> AVMediaSelectionOption? {
        guard let item = appleItem, let group = item.asset.mediaSelectionGroup(forMediaCharacteristic: characteristic) else { return nil }
        return item.currentMediaSelection.selectedMediaOption(in: group)
    }

    @MainActor
    private func refreshTracks() {
        guard let player = playerLayer?.player else { return }
        audioTracks = player.tracks(mediaType: .audio)
        textTracks = player.tracks(mediaType: .subtitle)
        videoTracks = player.tracks(mediaType: .video)

        var all: [[String: Any]] = []
        var cur: [[String: Any]] = []
        var vids: [[String: Any]] = []
        var summaryParts: [String] = []

        for (i, t) in videoTracks.enumerated() {
            let sz = t.naturalSize
            vids.append([
                "index": i,
                "w": Int(sz.width),
                "h": Int(sz.height),
                "bitrate": Int(t.bitRate)
            ])
            summaryParts.append("video \(Int(sz.width))x\(Int(sz.height)) \(t.name)")
            if t.isEnabled {
                let extra: [String: Any] = [
                    "Width": Int(sz.width),
                    "Height": Int(sz.height),
                    "FrameRate": t.nominalFrameRate > 0 ? String(Int(t.nominalFrameRate.rounded())) : "",
                    "Bit_rate": t.bitRate > 0 ? String(Int(t.bitRate)) : "",
                    "fourCC": t.name
                ]
                cur.append(["index": 0, "type": "VIDEO", "extra_info": VodTrace.jsonString(extra)])
            }
        }

        func add(_ type: String, _ i: Int, _ option: AVMediaSelectionOption, codec: String, on: Bool) {
            let lang = option.extendedLanguageTag ?? ""
            let extra: [String: Any] = ["language": lang, "fourCC": codec, "label": option.displayName]
            let entry: [String: Any] = ["index": i, "type": type, "extra_info": VodTrace.jsonString(extra)]
            all.append(entry)
            if on { cur.append(entry) }
            summaryParts.append("\(type == "AUDIO" ? "audio" : "text") \(lang) \(option.displayName)")
        }
        if !appleAudio.isEmpty {
            let playing = selectedApple(.audible)
            for (i, option) in appleAudio.enumerated() { add("AUDIO", i, option, codec: "", on: option == playing) }
        }
        for (i, option) in appleText.enumerated() {
            add("TEXT", i, option, codec: "sub", on: subtitlesEnabled && i == lastSubtitleIndex)
        }

        for (i, t) in audioTracks.enumerated() where appleAudio.isEmpty {
            let lang = t.languageCode ?? t.language ?? ""
            let ch = t.audioStreamBasicDescription.map { $0.mChannelsPerFrame > 0 ? String(Int($0.mChannelsPerFrame)) : "" } ?? ""
            let extra: [String: Any] = [
                "language": lang,
                "fourCC": t.name,
                "label": t.name,
                "channels": ch
            ]
            let entry: [String: Any] = ["index": i, "type": "AUDIO", "extra_info": VodTrace.jsonString(extra)]
            all.append(entry)
            if t.isEnabled { cur.append(entry) }
            summaryParts.append("audio \(lang) \(t.name)")
        }

        for (i, t) in textTracks.enumerated() where plan == nil {
            let lang = t.languageCode ?? t.language ?? ""
            let extra: [String: Any] = [
                "language": lang,
                "label": t.name,
                "fourCC": "sub"
            ]
            let entry: [String: Any] = ["index": i, "type": "TEXT", "extra_info": VodTrace.jsonString(extra)]
            all.append(entry)
            if t.isEnabled { cur.append(entry) }
            summaryParts.append("text \(lang) \(t.name)")
        }

        tracksJson = VodTrace.jsonString(all)
        currentJson = VodTrace.jsonString(cur)
        videoJson = VodTrace.jsonString(["override": videoOverride, "list": vids])
        pushMirror()

        let sum = summaryParts.joined(separator: ", ")
        if !sum.isEmpty && sum != lastSummary {
            lastSummary = sum
            let infoPayload = VodTrace.jsonString(["tracks": String(sum.prefix(600)), "noAudio": ""])
            emit("info", infoPayload)
        }
    }

    private static func fourCCString(_ code: UInt32) -> String {
        guard code != 0 else { return "" }
        let bytes: [UInt8] = [
            UInt8((code >> 24) & 0xff),
            UInt8((code >> 16) & 0xff),
            UInt8((code >> 8) & 0xff),
            UInt8(code & 0xff)
        ]
        guard bytes.allSatisfy({ $0 >= 32 && $0 <= 126 }) else { return "" }
        return String(bytes: bytes, encoding: .ascii)?.trimmingCharacters(in: .whitespaces) ?? ""
    }

    @MainActor
    private func refreshStats() {
        guard let layer = playerLayer else { return }
        let player = layer.player
        var s: [String: Any] = [:]
        if let v = videoTracks.first(where: { $0.isEnabled }) ?? videoTracks.first {
            s["w"] = Int(v.naturalSize.width)
            s["h"] = Int(v.naturalSize.height)
            if v.nominalFrameRate > 0 { s["fps"] = Double(v.nominalFrameRate) }
            s["vcodec"] = v.name
            if v.bitRate > 0 { s["vbitrate"] = Int(v.bitRate) }
            if let dovi = v.dovi {
                s["hdr"] = "Dolby Vision P\(dovi.dv_profile)"
            } else if let dr = v.dynamicRange {
                switch dr {
                case .dolbyVision: s["hdr"] = "Dolby Vision"
                case .hdr10: s["hdr"] = "HDR10"
                case .hlg: s["hdr"] = "HLG"
                default: break
                }
            }
        }
        s["engine"] = plan == nil ? "FFmpeg" : "Apple player"
        if let a = audioTracks.first(where: { $0.isEnabled }) ?? audioTracks.first {
            var acodec = a.name
            if let asbd = a.audioStreamBasicDescription {
                let fcc = Self.fourCCString(asbd.mFormatID)
                if !fcc.isEmpty { acodec = fcc }
                if asbd.mChannelsPerFrame > 0 { s["channels"] = Int(asbd.mChannelsPerFrame) }
                if asbd.mSampleRate > 0 {
                    let hz = Int(asbd.mSampleRate.rounded())
                    s["rate"] = hz
                    s["sampleRate"] = hz
                }
            }
            s["acodec"] = acodec
            let session = AVAudioSession.sharedInstance()
            let outputs = session.currentRoute.outputs
            let routes = outputs.map { $0.portName }.joined(separator: ", ")
            if !routes.isEmpty { s["audioEndpoint"] = routes }
            if let first = outputs.first { s["audioRoute"] = Self.routeKind(first.portType) }
            s["audioProcessing"] = preferStereo ? "Manual · Stereo requested" : "Automatic · iOS"
            if plan == nil, KSOptions.audioPlayerType == AudioRendererPlayer.self {
                let ready = outputs.contains { $0.isSpatialAudioEnabled }
                s["audioProcessing"] = "Apple Spatial Audio · " + (ready ? "Requested" : "Off on this output")
            }
            if session.outputNumberOfChannels > 0 {
                s["audioOutput"] = "\(session.outputNumberOfChannels) ch · \(Int(session.sampleRate)) Hz"
            }
            // Three separate facts. iOS has no call that says whether it is placing this sound around the listener now.
            let spatialPath = plan != nil || KSOptions.audioPlayerType == AudioRendererPlayer.self
            s["spatial"] = ["path": spatialPath, "output": outputs.contains { $0.isSpatialAudioEnabled }]
            s["audioDelivery"] = "System managed · Receiver unverified"
            if let plan {
                if !preferStereo { s["audioProcessing"] = "Automatic · Apple player" }
                if let item = appleItem, ApplePlayback.selectedHasAtmos(plan, item: item) {
                    s["audioAtmos"] = true
                    s["audioMetadata"] = "Sent to Apple player · Output unverified"
                }
            } else if a.isEnabled && (a.name.localizedCaseInsensitiveContains("atmos") || acodec.lowercased() == "ec+3") {
                s["audioAtmos"] = true
                s["audioMetadata"] = "Output unverified"
            }
            if a.bitRate > 0 { s["abitrate"] = Int(a.bitRate) }
        }
        let bufSec = max(0, player.playableTime - player.currentPlaybackTime)
        s["buffered"] = bufSec
        if let bytes = player.dynamicInfo?.bytesRead ?? (player as? KSAVPlayer)?.numberOfBytesTransferred {
            let now = ProcessInfo.processInfo.systemUptime
            if let last = throughputSample, now > last.time, bytes > last.bytes {
                s["bandwidth"] = Double(bytes - last.bytes) * 8.0 / (now - last.time)
            }
            throughputSample = (now, bytes)
            if let dropped = player.dynamicInfo?.droppedVideoFrameCount, dropped > 0 { s["dropped"] = Int(dropped) }
        }
        if !leftFor.isEmpty { s["appleLeft"] = leftFor }
        let picture = SdrPictureStatus.shared
        if picture.wanted.changes {
            let why = plan != nil ? "apple" : isLive ? "live" : player.view is AuraVideoOutput ? picture.reason : "next"
            s["picture"] = ["why": why, "ms": (picture.milliseconds * 10).rounded() / 10]
        }
        statsJson = VodTrace.jsonString(s)
        if UIApplication.shared.applicationState != .background { pushMirror() }
        followPip()
    }

    /// Behind a floating window iOS may hold the page still, and ten messages a second would pile up for it.
    /// Every ten seconds is enough there to keep where the film is.
    @MainActor
    private func pageListens() -> Bool {
        guard UIApplication.shared.applicationState == .background else { return true }
        let now = ProcessInfo.processInfo.systemUptime
        guard now - toldPageAt >= 10 else { return false }
        toldPageAt = now
        return true
    }

    private static func routeKind(_ port: AVAudioSession.Port) -> String {
        switch port {
        case .headphones, .usbAudio: return "headphones"
        case .bluetoothA2DP, .bluetoothLE, .bluetoothHFP: return "bluetooth"
        case .builtInSpeaker, .builtInReceiver: return "speaker"
        case .HDMI, .displayPort: return "hdmi"
        case .airPlay: return "airplay"
        default: return "other"
        }
    }

    private func startStatsTimer() {
        statsTimer?.invalidate()
        statsTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.refreshStats() }
        }
    }

    private func forgetApple() {
        replaced = prepared
        plan = nil
        appleAudio = []
        appleText = []
        captionOutput = nil
    }

    private func teardownLayer() {
        statsTimer?.invalidate()
        statsTimer = nil
        suspended = false
        throughputSample = nil
        subtitlesEnabled = false
        forgetApple()
        endPip()
        replaced = false
        lastAudioIndex = -1
        clearCues()
        captionImage.removeFromSuperview()
        if let layer = playerLayer {
            layer.delegate = nil
            layer.pause()
            layer.player.view?.removeFromSuperview()
            layer.stop()
            playerLayer = nil
        }
    }

    // MARK: - Picture-in-picture

    /// The page's setting. iOS opens the window by itself when the user leaves the app during full-screen playback.
    func setAutoPip(_ on: Bool) {
        DispatchQueue.main.async { [weak self] in
            guard let self, self.autoPip != on else { return }
            self.autoPip = on
            self.armPip()
        }
    }

    /// KSPlayer makes a new controller with each picture surface (another engine, another picture format).
    @MainActor
    private func armPip() {
        guard AVPictureInPictureController.isPictureInPictureSupported(), prepared || autoPip,
              let controller = playerLayer?.player.pipController else { return }
        if controller !== pipController {
            if pipActive { return }
            pipController?.delegate = nil
            pipController = controller
        }
        controller.delegate = self
        controller.canStartPictureInPictureAutomaticallyFromInline = autoPip && !terminal
    }

    /// The window's own Play and Pause act on the player below KSPlayerLayer. Once a second the app follows them.
    @MainActor
    private func followPip() {
        armPip()
        guard pipActive, prepared, let layer = playerLayer, layer.player.loadState == .playable else { return }
        let paused: Bool
        if let apple = layer.player as? KSAVPlayer { paused = apple.player.timeControlStatus == .paused } else { paused = layer.player.playbackState == .paused }
        guard paused == wantPlay else { return }
        wantPlay = !paused
        if paused { layer.pause() } else { layer.play() }
        emit("remotestate", paused ? "\"pause\"" : "\"play\"")
        updateNowPlaying()
    }

    @MainActor
    private func endPip() {
        let wasActive = pipActive
        pipController?.delegate = nil
        if wasActive { pipController?.stopPictureInPicture() }
        pipController = nil
        pipActive = false
        pipRestoring = false
        if wasActive { onPip?(false) }
    }

    func pictureInPictureControllerWillStartPictureInPicture(_ controller: AVPictureInPictureController) {
        MainActor.assumeIsolated {
            guard controller === pipController else { return }
            VodTrace.log("PIP", "start")
            pipActive = true
            pipRestoring = false
            // The page can't draw in the window. Apple's player shows its own subtitles there; FFmpeg's stay behind.
            captionOutput?.suppressesPlayerRendering = false
            onPip?(true)
        }
    }

    func pictureInPictureControllerDidStartPictureInPicture(_ controller: AVPictureInPictureController) {
        MainActor.assumeIsolated {
            // KSPlayer pauses on leaving the app when the window was not up yet.
            guard controller === pipController, wantPlay else { return }
            suspended = false
            playerLayer?.play()
        }
    }

    func pictureInPictureController(_ controller: AVPictureInPictureController, failedToStartPictureInPictureWithError error: Error) {
        MainActor.assumeIsolated {
            guard controller === pipController else { return }
            VodTrace.log("PIP", "failed: \(error.localizedDescription)")
            leavePip()
        }
    }

    func pictureInPictureController(_ controller: AVPictureInPictureController,
                                    restoreUserInterfaceForPictureInPictureStopWithCompletionHandler completionHandler: @escaping (Bool) -> Void) {
        MainActor.assumeIsolated { pipRestoring = true }
        completionHandler(true)
    }

    func pictureInPictureControllerDidStopPictureInPicture(_ controller: AVPictureInPictureController) {
        MainActor.assumeIsolated {
            guard controller === pipController else { return }
            VodTrace.log("PIP", "stop restored=\(pipRestoring)")
            if !pipRestoring, wantPlay, UIApplication.shared.applicationState == .background {
                // Closed with its X: paused, so that coming back to the app does not start the film by itself.
                wantPlay = false
                playerLayer?.pause()
                setIdleDisabled(false)
                emit("remotestate", "\"pause\"")
                updateNowPlaying()
            }
            leavePip()
        }
    }

    @MainActor
    private func leavePip() {
        pipActive = false
        pipRestoring = false
        captionOutput?.suppressesPlayerRendering = true
        onPip?(false)
        armPip()
    }

    // MARK: - Lock Screen / Control Center (MPNowPlayingInfoCenter)

    private func setupRemoteCommands() {
        let cc = MPRemoteCommandCenter.shared()
        cc.playCommand.removeTarget(nil)
        cc.pauseCommand.removeTarget(nil)
        cc.togglePlayPauseCommand.removeTarget(nil)
        cc.skipForwardCommand.removeTarget(nil)
        cc.skipBackwardCommand.removeTarget(nil)
        cc.changePlaybackPositionCommand.removeTarget(nil)
        cc.playCommand.addTarget { [weak self] _ in
            guard let self = self else { return .commandFailed }
            self.play()
            self.emit("remotestate", "\"play\"")
            return .success
        }
        cc.pauseCommand.addTarget { [weak self] _ in
            guard let self = self else { return .commandFailed }
            self.pause()
            self.emit("remotestate", "\"pause\"")
            return .success
        }
        cc.togglePlayPauseCommand.addTarget { [weak self] _ in
            guard let self = self else { return .commandFailed }
            if self.wantPlay {
                self.pause()
                self.emit("remotestate", "\"pause\"")
            } else {
                self.play()
                self.emit("remotestate", "\"play\"")
            }
            return .success
        }
        cc.skipForwardCommand.preferredIntervals = [10]
        cc.skipForwardCommand.addTarget { [weak self] _ in
            guard let self = self else { return .commandFailed }
            self.seek(ms: self.positionMs + 10_000, id: 0)
            return .success
        }
        cc.skipBackwardCommand.preferredIntervals = [10]
        cc.skipBackwardCommand.addTarget { [weak self] _ in
            guard let self = self else { return .commandFailed }
            self.seek(ms: max(0, self.positionMs - 10_000), id: 0)
            return .success
        }
        cc.changePlaybackPositionCommand.addTarget { [weak self] event in
            guard let self = self, let posEv = event as? MPChangePlaybackPositionCommandEvent else { return .commandFailed }
            self.seek(ms: posEv.positionTime * 1000.0, id: 0)
            return .success
        }
    }

    private func updateNowPlaying() {
        guard currentURL != nil else { return }
        var info: [String: Any] = [
            MPMediaItemPropertyTitle: currentTitle,
            MPNowPlayingInfoPropertyElapsedPlaybackTime: positionMs / 1000.0,
            MPNowPlayingInfoPropertyPlaybackRate: wantPlay ? 1.0 : 0.0
        ]
        if durationMs > 0 {
            info[MPMediaItemPropertyPlaybackDuration] = durationMs / 1000.0
        }
        MPNowPlayingInfoCenter.default().nowPlayingInfo = info
    }

    private func setIdleDisabled(_ on: Bool) {
        DispatchQueue.main.async {
            UIApplication.shared.isIdleTimerDisabled = on
        }
    }

    private func pushMirror() {
        statePusher([
            "duration": durationMs,
            "position": positionMs,
            "tracks": tracksJson,
            "current": currentJson,
            "videoTracks": videoJson,
            "stats": statsJson
        ])
    }

    private func emit(_ name: String, _ arg: String?) {
        eventHandler(name, arg)
    }
}

private extension MediaPlayerTrack {
    @MainActor
    func selectOn(_ player: MediaPlayerProtocol) {
        if let me = player as? KSMEPlayer {
            me.select(track: self)
        } else if let av = player as? KSAVPlayer {
            av.select(track: self)
        }
    }
}
