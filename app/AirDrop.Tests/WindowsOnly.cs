// Tests that exercise Windows APIs (CommandLineToArgvW, named pipes with SIDs, DPAPI, Authenticode) run only on
// Windows; on Linux (AngoraOS build of angora-drop) they are reported as skipped instead of failing.

namespace AirDrop.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}
