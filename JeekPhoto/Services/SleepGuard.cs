using System.Runtime.InteropServices;

namespace JeekPhoto.Services;

/// <summary>
/// Keeps the computer awake while a phone is browsing or background work is pending; when both
/// stop, Windows' own sleep settings apply again.
/// </summary>
public static class SleepGuard
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    public static bool IsHolding { get; private set; }

    /// <summary>Must be called from the same thread every time (the UI timer): the state is per thread.</summary>
    public static void Update(bool keepAwake)
    {
        if (keepAwake == IsHolding)
            return;
        SetThreadExecutionState(keepAwake ? EsContinuous | EsSystemRequired : EsContinuous);
        IsHolding = keepAwake;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
