using System.Runtime.InteropServices;

namespace ApocZ.Launcher;

/// <summary>
/// On Windows, double-clicking ApocZ-Native.exe opens a console window just for it. When this process is the only
/// one attached to its console (started from Explorer, not a terminal), detach from it so only the game shows.
/// Started from a terminal, the output stays there.
/// </summary>
static class WindowsConsole
{
    public static void DetachIfOwn()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var list = new uint[2];
            if (GetConsoleProcessList(list, 2) == 1) FreeConsole();
        }
        catch (Exception) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
}
