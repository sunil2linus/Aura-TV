namespace AuraTV;

// Uses the output drop counter, not the decoder or estimated delayed-frame
// counters. Short stalls, startup and user interaction must not change color.
internal sealed class WindowsDropGuard
{
    internal enum Stage { Original, WideLut, Rec709, Efficient, Neutral }
    internal enum SdrStage { Original, Performance, ColorOnly, Paused }
    internal SdrStage Sdr { get; private set; }

    public void RestoreSdr()
    {
        Sdr = SdrStage.Original;
        RestartSampling();
    }

    public bool AdvanceSdr(int tier, bool spatialFilters, bool color)
    {
        if (Sdr == SdrStage.Paused || (!spatialFilters && !color)) return false;
        if (Sdr == SdrStage.Original && tier > WindowsSdrShader.TierPerformance)
            Sdr = SdrStage.Performance;
        else if (Sdr != SdrStage.ColorOnly && spatialFilters && color)
            Sdr = SdrStage.ColorOnly;
        else
            Sdr = SdrStage.Paused;
        RestartSampling();
        return true;
    }

    private long _lastTicks, _start, _drops;
    private double _lastPosition;
    private int _badWindows, _slowWindows;
    internal Stage Current { get; private set; }

    internal bool Temporary709 { get; private set; }
    internal bool Efficient => Current is Stage.Efficient or Stage.Neutral;

    public void Reset()
    {
        Current = Stage.Original;
        Temporary709 = false;
        RestoreSdr();
    }

    public void RestartSampling()
    {
        _lastTicks = _start = 0;
        _badWindows = _slowWindows = 0;
    }

    public void ResumeTrims()
    {
        if (Current == Stage.Neutral) Current = Stage.Efficient;
        RestartSampling();
    }

    public bool SustainedDrops(long now, double position, long drops)
    {
        if (_lastTicks == 0 || now - _lastTicks > 1500 || position <= _lastPosition ||
            position - _lastPosition > 2 || drops < _drops)
        {
            _start = now + 3000;
            _badWindows = _slowWindows = 0;
        }
        _lastTicks = now;
        _lastPosition = position;
        if (now <= _start) { _drops = drops; return false; }
        if (now - _start < 2000) return false;
        _slowWindows = drops > _drops ? _slowWindows + 1 : 0;
        _badWindows = drops - _drops >= 2 ? _badWindows + 1 : 0;
        _drops = drops;
        _start = now;
        // Also catch a persistent single loss per interval after fallback.
        return _badWindows >= 2 || _slowWindows >= 3;
    }

    public bool Advance(bool canUseLut, bool allowRec709, bool canSimplify = false, bool canSkipTrim = false)
    {

        // Only move forward within a playback session. Keep the actual gamut
        // independent of later changes to the renderer.
        if (Current == Stage.Original && canUseLut) Current = Stage.WideLut;
        else if ((Current is Stage.Original or Stage.WideLut) && allowRec709)
        {
            Temporary709 = true;
            Current = Stage.Rec709;
        }
        else if (!Efficient && canSimplify) Current = Stage.Efficient;
        else if (Current == Stage.Efficient && canSkipTrim) Current = Stage.Neutral;
        else return false;
        RestartSampling();
        return true;
    }
}
