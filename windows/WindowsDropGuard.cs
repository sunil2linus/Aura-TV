namespace AuraTV;

// Uses the output drop counter, not the decoder or estimated delayed-frame
// counters. Short stalls, startup and user interaction must not change color.
internal sealed class WindowsDropGuard
{
    internal enum Stage { Original, WideLut, Rec709, Efficient, Neutral }
    internal enum SdrStage { Original, High, Performance, ColorOnly, Paused }
    internal SdrStage Sdr { get; private set; }
    private long _smoothMs;
    private bool _retried;

    // A single retry per video avoids cycling between a smooth and an overloaded mode.
    internal bool TryRecover()
    {
        if (_retried || _smoothMs < 30000 ||
            (Current == Stage.Original && Sdr == SdrStage.Original)) return false;
        Reset();
        _retried = true;
        return true;
    }

    public void RestoreSdr()
    {
        Sdr = SdrStage.Original;
        _retried = false;
        RestartSampling();
    }

    public bool AdvanceSdr(int tier, bool spatialFilters, bool color, bool adaptive = false)
    {
        if (Sdr == SdrStage.Paused || (!spatialFilters && !color)) return false;
        // One step at a time: the wide 9-sample passes first, then the meter with the rest of the full shader.
        if (Sdr == SdrStage.Original && tier > WindowsSdrShader.TierHigh)
            Sdr = SdrStage.High;
        else if (Sdr <= SdrStage.High && (adaptive || tier > WindowsSdrShader.TierPerformance))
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
        _smoothMs = _lastTicks = _start = 0;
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
            _smoothMs = 0;
            _start = now + 3000;
            _badWindows = _slowWindows = 0;
        }
        _lastTicks = now;
        _lastPosition = position;
        if (now <= _start) { _drops = drops; return false; }
        if (now - _start < 2000) return false;
        _smoothMs = drops == _drops ? _smoothMs + now - _start : 0;
        _slowWindows = drops > _drops ? _slowWindows + 1 : 0;
        _badWindows = drops - _drops >= 2 ? _badWindows + 1 : 0;
        _drops = drops;
        _start = now;
        // Also catch a persistent single loss per interval after fallback.
        return _badWindows >= 2 || _slowWindows >= 3;
    }

    public bool Advance(bool canUseLut, bool allowRec709, bool canSimplify = false, bool canSkipTrim = false)
    {

        // Keep the actual gamut independent of later changes to the renderer.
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
