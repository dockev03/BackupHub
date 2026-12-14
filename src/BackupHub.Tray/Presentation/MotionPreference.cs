using System.Runtime.InteropServices;

namespace BackupHub.Tray.Presentation;

/// <summary>"Show animations in Windows" off means no turning icon: the blue disc stays still.</summary>
internal static partial class MotionPreference
{
    private const uint GetClientAreaAnimation = 0x1042;

    public static bool ReducedMotion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var enabled = 1;
        return SystemParametersInfo(GetClientAreaAnimation, 0, ref enabled, 0) && enabled == 0;
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
}
