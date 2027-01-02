using System.Drawing;
using System.Text.Json;

namespace AuraTV;

/// <summary>The Mini-Player's places on made-up screens, and the reading of mpv's sound levels. Also run without Windows.</summary>
internal static class DesktopTests
{
    public static void Run(Action<bool, string> assert)
    {
        Rectangle main = new(0, 0, 1920, 1040), left = new(-2560, -200, 2560, 1400), small = new(0, 0, 800, 560);
        assert(WindowsMiniWindow.Picture(main, 96) == new Size(480, 270), "The Mini-Player is 480 x 270");
        assert(WindowsMiniWindow.Picture(new(0, 0, 3840, 2080), 192) == new Size(960, 540), "As large to the eye on a dense screen");
        assert(WindowsMiniWindow.Picture(small, 192) == new Size(400, 225), "At most half of a small screen");
        foreach (var area in new[] { main, left, small })
        {
            var window = new Size(WindowsMiniWindow.Picture(area, 96).Width + 16, WindowsMiniWindow.Picture(area, 96).Height + 39);
            assert(area.Contains(new Rectangle(WindowsMiniWindow.Corner(area, window), window)), "It is wholly on the screen it was on");
        }
        var saved = new Rectangle(-2000, 100, 1280, 720);
        assert(WindowsMiniWindow.Back(saved, [main, left], main) == saved, "The window goes back to its place and screen");
        var back = WindowsMiniWindow.Back(saved, [main], main);
        assert(main.Contains(back) && back.Size == saved.Size, "With that screen gone, it comes to one that is there");
        assert(small.Contains(WindowsMiniWindow.Back(saved, [small], small)), "And fits it");
        assert(WindowsMiniWindow.Back(new(100, -700, 1280, 720), [main], main).Y >= 0, "A title bar that cannot be reached does not count");

        var speech = new WindowsSpeech();
        void Level(double at, double level)
        {
            speech.Read(FormattableString.Invariant($"Parsed_ametadata_3: frame:1    pts:1   pts_time:{at}\n"));
            speech.Read(FormattableString.Invariant($"Parsed_ametadata_3: lavfi.astats.Overall.RMS_difference={level:F6}\n"));
        }
        Level(12.0021, 0.05); Level(12.0921, 0.02); Level(12.1, 0); Level(12.2, 9);
        speech.Read("Parsed_ametadata_3: lavfi.astats.Overall.RMS_difference=0.5");      // no time of its own
        speech.Read("something else pts_time:99");
        assert(speech.Json(false, 12345.6) == "{\"step\":100,\"passthrough\":false,\"posMs\":12345,\"bins\":[[12000,45],[12100,0],[12200,255]]}", "Sound levels by their time in the video: " + speech.Json(false, 12345.6));
        for (int i = 0; i < 3000; i++) Level(i / 10.0, 0.1);
        using var d = JsonDocument.Parse(speech.Json(true, 0));
        assert(d.RootElement.GetProperty("bins").GetArrayLength() == 1200 && d.RootElement.GetProperty("passthrough").GetBoolean(), "Two minutes are kept");
        speech.Clear();
        assert(speech.Json(false, 0).EndsWith("\"bins\":[]}"), "A jump in the video starts again");
    }
}
