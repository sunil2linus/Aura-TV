namespace AuraTV;

/// <summary>
/// One decision for an SDR picture: what was asked for, what runs and why they differ. Pure, so the portable checks,
/// the shader, the player and Stream Info all read the same answer. Android's counterpart is SdrPlan.java.
/// </summary>
internal readonly record struct WindowsSdrPlan(
    int RequestedTier, int Tier, string TierReason,
    bool Enhance, bool Spatial, bool Color,
    bool Structure, bool Meter, string SceneReason, string MeterGamma, string MeterLuma)
{
    internal const string Off = "off", SceneFixed = "fixed", NoConsumer = "no_consumer", LightGpu = "light_gpu",
        SmoothPlayback = "smooth_playback", UnknownTransfer = "unknown_transfer", Unsupported = "unsupported";
    internal const string Uhd60 = "uhd_over_35fps", Chosen = "chosen", Gpu = "gpu";

    internal readonly record struct Request(
        int Detail, int Contrast, int Vibrance, int Deband, int Brightness, string Quality, bool FixedScene);

    internal readonly record struct Source(int Width, int Height, double Fps, string Gamma, string Primaries);

    /// <summary>The optional 13th tone value. Anything but "fixed", so also every older tuple, keeps the scene meter on.</summary>
    internal static bool IsFixedScene(string[] tone) =>
        tone.Length >= 13 && tone[12].Equals("fixed", StringComparison.OrdinalIgnoreCase);

    internal static WindowsSdrPlan Decide(Request want, Source source, WindowsDropGuard.SdrStage stage,
        bool lowPowerGpu, bool meterSupported = true)
    {
        int requested = WindowsSdrShader.ResolveTier(want.Quality, lowPowerGpu, source.Width, source.Height, source.Fps);
        bool chosen = WindowsSdrShader.IsManualTier(want.Quality);
        int tier = stage switch
        {
            WindowsDropGuard.SdrStage.Original => requested,
            WindowsDropGuard.SdrStage.High => Math.Min(requested, WindowsSdrShader.TierHigh),
            _ => WindowsSdrShader.TierPerformance
        };
        string why = tier < requested ? SmoothPlayback : chosen ? Chosen :
            lowPowerGpu ? Gpu : requested == WindowsSdrShader.TierHigh ? Uhd60 : Gpu;
        bool spatial = (want.Detail > 0 || want.Deband > 0) &&
            stage is not (WindowsDropGuard.SdrStage.ColorOnly or WindowsDropGuard.SdrStage.Paused);
        bool color = (want.Vibrance > 0 || want.Contrast > 0 || want.Brightness > 0) &&
            stage != WindowsDropGuard.SdrStage.Paused;
        bool uhd = WindowsSdrShader.IsUhd(source.Width, source.Height);

        // Only Contrast reads the scene level. Weak integrated GPUs start Performance on the color LUT, and the meter
        // would force the full shader there.
        string? gamma = DisplayGamma(source.Gamma);
        string scene = want.Contrast <= 0 || !color ? NoConsumer
            : want.FixedScene ? SceneFixed
            : stage > WindowsDropGuard.SdrStage.High ? SmoothPlayback
            : lowPowerGpu && tier == WindowsSdrShader.TierPerformance ? LightGpu
            : gamma == null ? UnknownTransfer
            : !meterSupported ? Unsupported : "";
        return new(requested, spatial || color ? tier : 0, why, spatial || color, spatial, color,
            tier == WindowsSdrShader.TierCinemaPro && !uhd, scene.Length == 0, scene,
            gamma ?? "2.4", LumaWeights(source.Primaries));
    }

    // At MAIN mpv hands over full-range RGB in the source's own transfer, so the meter decodes it once with that
    // transfer. Before the first frame mpv reports none: wait for it instead of guessing.
    internal static string? DisplayGamma(string? gamma) => gamma switch
    {
        "bt.1886" => "2.4",
        "gamma2.2" or "srgb" => "2.2",
        _ => null
    };

    // Luminance of linear RGB in the source's primaries (the Y row of each RGB to XYZ matrix, D65).
    internal static string LumaWeights(string? primaries) => primaries switch
    {
        "bt.601-525" or "smpte-170m" => "0.2124, 0.7011, 0.0865",
        "bt.601-625" or "bt.470bg" => "0.2220, 0.7067, 0.0713",
        "bt.2020" => "0.2627, 0.6780, 0.0593",
        "display-p3" => "0.2290, 0.6917, 0.0793",
        _ => "0.2126, 0.7152, 0.0722"
    };

    internal string SceneLabel => !Enhance ? "" : SceneReason switch
    {
        "" => "Auto · running",
        SceneFixed => "Fixed",
        NoConsumer => "Not used by these settings",
        LightGpu => "Fixed · light path on this GPU",
        SmoothPlayback => "Fixed · paused for smooth playback",
        UnknownTransfer => "Fixed · source transfer not known",
        _ => "Fixed · not supported by this GPU"
    };

    internal string TierReasonLabel => !Enhance ? "" : TierReason switch
    {
        Uhd60 => "4K above 35 fps",
        SmoothPlayback => "lowered after dropped frames",
        Chosen => "your choice",
        _ => "for this GPU"
    };
}
