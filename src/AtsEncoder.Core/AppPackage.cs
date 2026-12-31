using System.Runtime.InteropServices;

namespace AtsEncoder.Core;

/// <summary>
/// Whether this copy runs from the MSIX package (installer\msix). A packaged app's registry writes are redirected to a
/// private copy Explorer never reads, so there the right-click menu comes from the package manifest instead of
/// ShellMenu, and Windows or the Store handles updates.
/// </summary>
public static class AppPackage
{
    const int AppModelErrorNoPackage = 15700;

    public static bool IsPackaged { get; } = Detect();

    static bool Detect()
    {
        try
        {
            int length = 0;
            return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
        }
        catch (EntryPointNotFoundException) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);
}
