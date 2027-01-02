using System.Drawing;

namespace AuraTV;

/// <summary>Where the Mini-Player goes, and where the window goes back to. Pure, so that screens can be made up in tests.</summary>
internal static class WindowsMiniWindow
{
    /// <summary>The size of the picture: 480 x 270, larger on a dense screen, never more than half of a small one.</summary>
    internal static Size Picture(Rectangle area, int dpi)
    {
        double scale = Math.Clamp(dpi, 96, 480) / 96.0;
        int w = (int)Math.Round(Math.Min(480 * scale, Math.Max(320, area.Width / 2.0)));
        return new Size(w, w * 9 / 16);
    }

    /// <summary>The bottom right corner of the screen it is on, which can be left of or above the main one.</summary>
    internal static Point Corner(Rectangle area, Size window)
        => new(Math.Max(area.Left, area.Right - window.Width - 20), Math.Max(area.Top, area.Bottom - window.Height - 20));

    /// <summary>The window as it was. When its screen has gone since, in the middle of the one that is used now.</summary>
    internal static Rectangle Back(Rectangle saved, IEnumerable<Rectangle> screens, Rectangle now)
    {
        // Enough of the title bar to take hold of
        var bar = new Rectangle(saved.X, saved.Y, saved.Width, 32);
        if (screens.Any(s => Rectangle.Intersect(s, bar) is { Width: >= 120, Height: >= 16 })) return saved;
        int w = Math.Min(saved.Width, now.Width), h = Math.Min(saved.Height, now.Height);
        return new(now.X + (now.Width - w) / 2, now.Y + (now.Height - h) / 2, w, h);
    }
}
