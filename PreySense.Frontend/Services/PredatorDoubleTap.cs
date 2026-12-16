namespace PreySense.Frontend.Services;

/// <summary>
/// Tells a single Predator/Nitro key tap from a double tap. A first tap is held back for <see cref="WindowMs"/>; a second
/// tap inside that time makes it a double tap, and the held-back single tap is dropped.
/// </summary>
internal sealed class PredatorDoubleTap
{
    /// <summary>The longest gap between two taps that still counts as a double tap.</summary>
    internal const long WindowMs = 300;

    private long? _firstTapMs;

    /// <summary>
    /// Records a tap. Returns true when it completes a double tap; false when it is a first tap, which the caller acts on
    /// as a single tap unless <see cref="Register"/> returns true again within <see cref="WindowMs"/>.
    /// </summary>
    internal bool Register(long nowMs)
    {
        if (_firstTapMs is long first && nowMs - first <= WindowMs)
        {
            _firstTapMs = null;
            return true;
        }
        _firstTapMs = nowMs;
        return false;
    }

    /// <summary>Forgets a first tap once it has been acted on as a single tap.</summary>
    internal void Reset() => _firstTapMs = null;
}
