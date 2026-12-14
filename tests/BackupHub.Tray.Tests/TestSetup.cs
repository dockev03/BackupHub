using System.Globalization;
using System.Runtime.CompilerServices;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray.Tests;

internal static class TestSetup
{
    /// <summary>The tests read the neutral texts (French) whatever the language of the machine that runs them.</summary>
    [ModuleInitializer]
    public static void PinFrench() => Strings.UiCulture = CultureInfo.GetCultureInfo("fr");
}
