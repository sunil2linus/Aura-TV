import AVFoundation
import UIKit
import KSPlayer

/// The channels without sound in Multiview (js/multiview.js), each in a KSPlayer of its own below the page.
/// The channel with sound stays in KSPlayerEngine, which alone has the lock screen, picture-in-picture and resume.
@MainActor
final class MultiviewTiles: NSObject, MediaPlayerDelegate {
    private final class Tile {
        let url: String
        let player: KSMEPlayer
        let box = UIView()
        var rect: CGRect
        init(url: String, player: KSMEPlayer, rect: CGRect) {
            self.url = url
            self.player = player
            self.rect = rect
        }
    }

    private weak var stage: UIView?
    private weak var above: UIView?
    private let tell: (String) -> Void
    private let userAgent: () -> String
    private var tiles: [Int: Tile] = [:]

    /// - Parameter above: the main player's view. The tiles go right above it, so below the page.
    init(stage: UIView, above: UIView, userAgent: @escaping () -> String, tell: @escaping (String) -> Void) {
        self.stage = stage
        self.above = above
        self.userAgent = userAgent
        self.tell = tell
    }

    /// One beside the channel with sound: two tiles are the start on iPhone and iPad.
    nonisolated static let slots = 1...1
    /// Two hardware decoders and two FFmpeg readers want a device with 3 GB or more.
    nonisolated static var players: Int { ProcessInfo.processInfo.physicalMemory >= 2_800_000_000 ? 2 : 1 }
    var count: Int { tiles.count }

    func play(slot: Int, url: String, rect: CGRect) {
        guard Self.slots.contains(slot), Self.players > 1, let stage, let above else { return }
        stop(slot: slot)
        guard let address = URL(string: url), ["http", "https"].contains(address.scheme?.lowercased() ?? "") else {
            failed(slot, "stream", url)
            return
        }
        // A device this hot gets no second decoder: the channel with sound comes first.
        guard ProcessInfo.processInfo.thermalState != .critical else {
            failed(slot, "decoder", url)
            return
        }
        let options = KSOptions()
        options.hardwareDecode = true
        options.registerRemoteControll = false
        options.userAgent = userAgent()
        options.display = .plane
        options.canStartPictureInPictureAutomaticallyFromInline = false
        // The channel with sound alone may have the costly picture view
        KSOptions.videoPlayerType = MetalPlayView.self
        let player = KSMEPlayer(url: address, options: options)
        player.isMuted = true
        player.playbackVolume = 0
        player.delegate = self
        player.contentMode = .scaleAspectFit
        let tile = Tile(url: url, player: player, rect: rect)
        tile.box.backgroundColor = .black
        tile.box.clipsToBounds = true
        tile.box.isUserInteractionEnabled = false
        stage.insertSubview(tile.box, aboveSubview: above)
        if let view = player.view {
            view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            view.frame = tile.box.bounds
            tile.box.addSubview(view)
        }
        tiles[slot] = tile
        layout()
        VodTrace.log("MV", "tile \(slot) opens")
        player.prepareToPlay()
    }

    func move(slot: Int, rect: CGRect) {
        tiles[slot]?.rect = rect
        layout()
    }

    /// The page's 1920 x 1080 to this window; also after a rotation, before the page has moved its tiles.
    func layout() {
        guard let size = stage?.bounds.size, size.width > 0, size.height > 0 else { return }
        for tile in tiles.values {
            let r = tile.rect
            tile.box.frame = CGRect(x: r.minX * size.width / 1920, y: r.minY * size.height / 1080,
                                    width: r.width * size.width / 1920, height: r.height * size.height / 1080)
            tile.player.view?.frame = tile.box.bounds
        }
    }

    func stop(slot: Int) {
        guard let tile = tiles.removeValue(forKey: slot) else { return }
        tile.player.delegate = nil
        tile.player.pause()
        tile.player.shutdown()
        tile.player.view?.removeFromSuperview()
        tile.box.removeFromSuperview()
        VodTrace.log("MV", "tile \(slot) closed, \(tiles.count) left")
    }

    func stopAll() {
        for slot in Array(tiles.keys) { stop(slot: slot) }
    }

    /// The app goes away: the decoders go too, and the page closes Multiview as it does on Android.
    func suspend() {
        guard !tiles.isEmpty else { return }
        stopAll()
        tell("window.TV&&TV.multiview&&TV.multiview._onSuspend&&TV.multiview._onSuspend()")
    }

    private func slot(of player: some MediaPlayerProtocol) -> Int? {
        tiles.first { $0.value.player === player }?.key
    }

    private func failed(_ slot: Int, _ why: String, _ url: String) {
        VodTrace.log("MV", "tile \(slot) failed: \(why)")
        tell("window.TV&&TV.multiview&&TV.multiview._onTileError&&TV.multiview._onTileError(\(slot),'\(why)',\(VodTrace.quoted(url)))")
    }

    // MARK: - MediaPlayerDelegate

    func readyToPlay(player: some MediaPlayerProtocol) {
        guard let slot = slot(of: player), let tile = tiles[slot] else { return }
        // KSPlayer makes the picture's view again for some streams
        if let view = tile.player.view, view.superview !== tile.box {
            view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
            view.frame = tile.box.bounds
            tile.box.addSubview(view)
        }
        tile.player.isMuted = true
        tile.player.play()
        tell("window.TV&&TV.multiview&&TV.multiview._onTileReady&&TV.multiview._onTileReady(\(slot),\(VodTrace.quoted(tile.url)))")
    }

    func changeLoadState(player _: some MediaPlayerProtocol) {}
    func changeBuffering(player _: some MediaPlayerProtocol, progress _: Int) {}
    func playBack(player _: some MediaPlayerProtocol, loopCount _: Int) {}

    func finish(player: some MediaPlayerProtocol, error _: Error?) {
        guard let slot = slot(of: player), let tile = tiles[slot] else { return }
        stop(slot: slot)
        failed(slot, "stream", tile.url)
    }
}
