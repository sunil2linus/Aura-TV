using System.Globalization;

namespace AuraTV;

/// <summary>SDR picture decisions and colors. Needs no Windows: also runs in tools/qa/windows/portable.</summary>
internal static class SdrTests
{
    private static readonly WindowsSdrPlan.Source Film = new(1920, 1080, 23.976, "bt.1886", "bt.709");
    private static WindowsSdrPlan.Request Want(int contrast = 50, string quality = "auto", bool fixedScene = false,
        int detail = 50, int vibrance = 40, int deband = 60, int brightness = 0) =>
        new(detail, contrast, vibrance, deband, brightness, quality, fixedScene);
    private static WindowsSdrPlan Plan(WindowsSdrPlan.Request want, WindowsSdrPlan.Source? source = null,
        WindowsDropGuard.SdrStage stage = WindowsDropGuard.SdrStage.Original, bool weak = false, bool meter = true) =>
        WindowsSdrPlan.Decide(want, source ?? Film, stage, weak, meter);

    internal static void Run(Action<bool, string> assert)
    {
        Scene(assert);
        Tiers(assert);
        Shaders(assert);
        Colors(assert);
    }

    private static void Scene(Action<bool, string> assert)
    {
        // Saved tuples from 1.5.0.195 and older: SDR kept adapting whatever the HDR choice in front said.
        foreach (string old in new[] { "fixed,75,0,22,0,0,50,50,40,60", "auto,75,0,22,0,0,50,50,40,60,pro", "fixed,75,0,22,0,0,90,0,20,0,perf,60" })
            assert(!WindowsSdrPlan.IsFixedScene(old.Split(',')), "Older settings keep SDR scene adaptation: " + old);
        assert(WindowsSdrPlan.IsFixedScene("auto,75,0,22,0,0,50,50,40,60,auto,0,fixed".Split(',')) &&
            !WindowsSdrPlan.IsFixedScene("auto,75,0,22,0,0,50,50,40,60,auto,0,auto".Split(',')), "The 13th value is the SDR scene choice");

        assert(Plan(Want()) is { Meter: true, SceneReason: "" }, "Auto measures when contrast uses it");
        assert(Plan(Want(fixedScene: true)) is { Meter: false, SceneReason: WindowsSdrPlan.SceneFixed }, "Fixed measures nothing");
        assert(Plan(Want(contrast: 0)) is { Meter: false, SceneReason: WindowsSdrPlan.NoConsumer }, "No meter without contrast");
        assert(Plan(Want(0, detail: 0, vibrance: 0, deband: 0)) is { Enhance: false, Meter: false, Tier: 0 }, "Zero effects means no shader");
        assert(Plan(Want(), Film with { Gamma = "linear" }).SceneReason == WindowsSdrPlan.UnknownTransfer &&
            Plan(Want(), Film with { Gamma = "" }).SceneReason == WindowsSdrPlan.UnknownTransfer, "An unknown transfer is not measured");
        assert(Plan(Want(), meter: false).SceneReason == WindowsSdrPlan.Unsupported, "A GPU that refused the meter uses the fixed curve");
        assert(Plan(Want(), weak: true).SceneReason == WindowsSdrPlan.LightGpu &&
            Plan(Want(quality: "high"), weak: true).Meter && Plan(Want(quality: "perf")).Meter, "Weak GPUs start light unless a quality was chosen");
        assert(Plan(Want(), stage: WindowsDropGuard.SdrStage.High).Meter &&
            Plan(Want(), stage: WindowsDropGuard.SdrStage.Performance).SceneReason == WindowsSdrPlan.SmoothPlayback, "The meter goes with the second step down");
        assert(Plan(Want()).MeterGamma == "2.4" && Plan(Want(), Film with { Gamma = "srgb" }).MeterGamma == "2.2", "The meter decodes the source's transfer");
        foreach (string primaries in new[] { "bt.709", "bt.601-525", "bt.601-625", "bt.2020", "display-p3" })
            assert(Math.Abs(WindowsSdrPlan.LumaWeights(primaries).Split(',').Sum(x => double.Parse(x, CultureInfo.InvariantCulture)) - 1) < 2e-4,
                "Luminance weights add up: " + primaries);
    }

    private static void Tiers(Action<bool, string> assert)
    {
        WindowsSdrPlan.Source Uhd(double fps) => new(3840, 2160, fps, "bt.1886", "bt.709");
        assert(Plan(Want(), Uhd(23.976)) is { Tier: 3, Structure: false }, "4K film keeps Cinema Pro without the wide structure samples");
        assert(Plan(Want()) is { Tier: 3, Structure: true }, "1080p keeps local structure");
        assert(Plan(Want(), Uhd(35)).Tier == 3 && Plan(Want(), Uhd(36)) is { Tier: 2, TierReason: WindowsSdrPlan.Uhd60 } &&
            Plan(Want(), Uhd(59.94)).Tier == 2, "Auto uses High for 4K above 35 fps");
        assert(Plan(Want(), new(3832, 1596, 60, "bt.1886", "bt.709")).Tier == 2 && Plan(Want(), new(1920, 1080, 60, "bt.1886", "bt.709")).Tier == 3,
            "Cropped 4K counts as 4K, 1080p60 does not");
        assert(Plan(Want(quality: "pro"), Uhd(60)) is { Tier: 3, TierReason: WindowsSdrPlan.Chosen }, "A chosen quality wins");
        assert(Plan(Want(), Uhd(60), weak: true).Tier == 1, "Weak GPUs stay on Performance");
        assert(Plan(Want(quality: "pro"), stage: WindowsDropGuard.SdrStage.High) is { RequestedTier: 3, Tier: 2, TierReason: WindowsSdrPlan.SmoothPlayback },
            "Drop protection reports the quality asked for and the one running");
        assert(Plan(Want(quality: "perf"), stage: WindowsDropGuard.SdrStage.High).Tier == 1, "Protection never raises quality");

        var guard = new WindowsDropGuard();
        var stages = new List<WindowsDropGuard.SdrStage>();
        var want = Want();
        for (var plan = Plan(want); guard.AdvanceSdr(plan.Tier, plan.Spatial, plan.Color, plan.Meter); plan = Plan(want, stage: guard.Sdr)) stages.Add(guard.Sdr);
        assert(stages.SequenceEqual(new[] { WindowsDropGuard.SdrStage.High, WindowsDropGuard.SdrStage.Performance,
            WindowsDropGuard.SdrStage.ColorOnly, WindowsDropGuard.SdrStage.Paused }), "One step at a time: " + string.Join(" ", stages));
    }

    private static void Shaders(Action<bool, string> assert)
    {
        string uhd = WindowsSdrShader.BuildSdrEnhanceGlsl(50, 50, 40, 60, 3, structurePass: false);
        string hd = WindowsSdrShader.BuildSdrEnhanceGlsl(50, 50, 40, 60, 3);
        assert(!uhd.Contains("3.5 * px.x") && hd.Contains("3.5 * px.x") && uhd.Contains("float structure = 0.0;"), "No structure samples at 4K");
        foreach (int tier in new[] { 1, 2, 3 })
            assert(WindowsSdrShader.BuildSdrEnhanceGlsl(0, 0, 100, 0, tier).Contains("min(headV, toeV)"), "Vibrance limit on tier " + tier);
        string fixedScene = WindowsSdrShader.BuildSdrEnhanceGlsl(0, 50, 0, 0, 1, adaptive: false);
        assert(!fixedScene.Contains("AURASCENE") && !fixedScene.Contains("//!COMPUTE") && fixedScene.Contains("float scene = 0.0;"), "Fixed adds no metering pass");
        string srgb = WindowsSdrShader.BuildSdrEnhanceGlsl(0, 50, 0, 0, 1, meterGamma: "2.2");
        assert(srgb.Contains("pow(c, vec3(2.2))") && hd.Contains("pow(c, vec3(2.4))"), "Meter transfer reaches the shader");
    }

    private static void Colors(Action<bool, string> assert)
    {
        int colors = 0;
        foreach (string row in Rows("AuraTV.SdrColorReference.csv"))
        {
            var v = row.Split(',').Skip(1).Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            if (v[6] != 0) continue;  // Cinema Pro's extra lift exists in the shaders only
            var got = WindowsHdrLut.SdrColor(new(MathF.Pow(v[0], 2.2f), MathF.Pow(v[1], 2.2f), MathF.Pow(v[2], 2.2f)), (int)v[3], (int)v[5], (int)v[4]);
            assert(Math.Abs(got.X - v[7]) < .001 && Math.Abs(got.Y - v[8]) < .001 && Math.Abs(got.Z - v[9]) < .001, $"Shared SDR color {row} got {got}");
            colors++;
        }
        assert(colors == 52, "Shared SDR colors complete");
    }

    internal static IEnumerable<string> Rows(string resource)
    {
        using var reader = new StreamReader(typeof(SdrTests).Assembly.GetManifestResourceStream(resource)!);
        reader.ReadLine();
        while (reader.ReadLine() is string row) yield return row;
    }
}
