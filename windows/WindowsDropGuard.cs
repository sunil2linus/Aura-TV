namespace AuraTV;

// Uses the output drop counter, not the decoder or estimated delayed-frame
// counters. Short stalls, startup and user interaction must not change color.
internal sealed class WindowsDropGuard
{
    internal enum Stage { Original, WideLut, Rec709 }
    private long _lastTicks, _start, _drops;
    private double _lastPosition;
    private int _badWindows;
    internal Stage Current { get; private set; }

    public void Reset(Stage stage = Stage.Original)
    {
        Current = stage;
        RestartSampling();
    }

    public void RestartSampling()
    {
        _lastTicks = _start = 0;
        _badWindows = 0;
    }

    public bool Sample(long now, double position, long drops, bool canUseLut, bool allowRec709)
    {
        if (_lastTicks == 0 || now - _lastTicks > 1500 || position <= _lastPosition ||
            position - _lastPosition > 2 || drops < _drops)
        {
            _start = now + 3000;
            _badWindows = 0;
        }
        _lastTicks = now;
        _lastPosition = position;
        if (now <= _start) { _drops = drops; return false; }
        if (now - _start < 2000) return false;
        _badWindows = drops - _drops >= 2 ? _badWindows + 1 : 0;
        _drops = drops;
        _start = now;
        if (_badWindows < 2) return false;

        if (Current == Stage.Original && canUseLut) Reset(Stage.WideLut);
        else if (Current != Stage.Rec709 && allowRec709) Reset(Stage.Rec709);
        else return false;
        return true;
    }
}
