namespace AuraTV;

/// <summary>Runs in the Windows self-tests and, without Windows, in tools/qa/windows/portable.</summary>
internal static class ObjectEvidenceTests
{
    internal static void Run(Action<bool, string> assert)
    {
        const string objects = "Dolby TrueHD + Dolby Atmos · LFE+15 objects", bed = "Dolby TrueHD + Dolby Atmos · 0 objects";
        var e = new WindowsObjectEvidence();
        void Film(string? profile, string track = "1", int session = 7) => e.Observe(session, track, "truehd", "orender", profile, 2);

        // unknown, zero, positive, zero, positive, another track
        Film(null);
        assert(e is { RendererReady: true, Confirmed: false, Count: null } && e.Bass(6) == 0, "Nothing measured is not support");
        Film(bed);
        assert(!e.Confirmed && e.Count == 0 && e.Bass(6) == 0, "Zero objects do not confirm a track");
        Film(objects);
        assert(e.Confirmed && e.Count == 15 && e.Bass(6) == 6, "The first objects confirm the track and start the bass");
        Film(bed);
        assert(e.Confirmed && e.Count == 0 && e.Bass(6) == 6, "A scene without objects keeps controls and bass");
        Film(objects);
        assert(e.Confirmed && e.Count == 15 && e.Bass(3) == 3, "Objects again change nothing");
        e.Observe(7, "1", "", "", "", 0);
        assert(e.Confirmed && e.Bass(6) == 6, "Empty answers around a seek keep what is known");
        Film(null, "2");
        assert(!e.Confirmed && e.Count == null && e.Bass(6) == 0, "Another track starts again");
        Film(objects);
        Film(null, session: 8);
        assert(!e.Confirmed, "Another file starts again");
        Film(objects, session: 8);
        e.Observe(8, "1", "truehd", "truehd", objects, 8);
        assert(!e.Confirmed && !e.RendererReady && e.Bass(6) == 0, "The ordinary decoder ends it: no bass on speakers");
        Film(objects, session: 8);
        e.Observe(8, "", "", "", "", 0);
        assert(!e.Confirmed && e.Bass(6) == 0, "Sound off ends it");

        // An ordinary 7.1 TrueHD track in a file named Atmos: names never reach the evidence, its profile says TrueHD only
        for (int i = 0; i < 100; i++) e.Observe(9, "1", "truehd", "orender", "Dolby TrueHD", 2);
        assert(e is { Confirmed: false, Count: 0 } && e.Bass(6) == 0, "Ordinary 7.1 TrueHD never qualifies");
        e.Observe(9, "1", "truehd", "orender", "Dolby Atmos", 2);
        assert(!e.Confirmed, "An Atmos label does not qualify");
        e.Observe(9, "1", "truehd", "orender", objects, 12);
        assert(!e.Confirmed, "A speaker layout does not qualify");

        foreach (string name in new[] { "Speakers (RIG-900 MAX HX)", "AirPods Pro", "Speakers (Galaxy Buds2 Pro)", "Soundcore Earbuds",
                     "Speakers (WH-1000XM5)", "LE_WF-1000XM5", "Speakers (Audeze Maxwell)", "Speakers (Arctis Nova Pro)",
                     "Speakers (INZONE H9)", "Sonos Ace", "Marshall Major V", "Headphones (AKG N700NC M2)" })
            assert(WindowsHeadphones.Is(1, name), "Headphones: " + name);
        foreach (string name in new[] { "JBL Charge 5", "Headphones (JBL Charge 5)", "Marshall Emberton II", "Headphones (EMBERTON III)" })
            assert(!WindowsHeadphones.Is(3, name), "A speaker, even where Windows says headphones: " + name);
        foreach (string name in new[] { "Speakers (Realtek(R) Audio)", "USB Audio Device", "Studio Monitors", "", "Soundbuds speaker dock" })
            assert(!WindowsHeadphones.Is(1, name), "Unknown outputs are not headphones: " + name);
        assert(WindowsHeadphones.Is(3, "") && WindowsHeadphones.Is(5, null), "The type is enough");
        assert(!WindowsHeadphones.Is(9, "INZONE M9") && !WindowsHeadphones.Is(8, "Headphones"), "HDMI and SPDIF stay receivers");
    }
}
