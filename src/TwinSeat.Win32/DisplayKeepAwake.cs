using System.Runtime.InteropServices;

namespace TwinSeat.Win32;

/// <summary>
/// Keeps Windows displays and system awake while Seat 2 is active even when Seat 1 sits idle.
/// Technique documented in <c>cziberpv/second-seat/FINDINGS.md</c> (MIT License).
/// </summary>
public static partial class DisplayKeepAwake
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint esFlags);

    public static bool IsActive { get; private set; }

    public static void Enable()
    {
        try
        {
            if (SetThreadExecutionState(EsContinuous | EsDisplayRequired | EsSystemRequired) != 0)
                IsActive = true;
        }
        catch { }
    }

    public static void Disable()
    {
        try
        {
            SetThreadExecutionState(EsContinuous);
            IsActive = false;
        }
        catch { }
    }
}
