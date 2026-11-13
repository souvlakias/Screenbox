using System.Runtime.InteropServices;

namespace Screenbox.Core.Tests.Helpers;

/// <summary>
/// Detects whether the current process runs with a package identity (MSIX / registered loose package).
/// </summary>
internal static unsafe partial class PackageIdentity
{
    private const int AppModelErrorNoPackage = 15700;

    [LibraryImport("kernel32.dll")]
    private static partial int GetCurrentPackageFullName(uint* packageFullNameLength, char* packageFullName);

    /// <summary>
    /// Gets a value indicating whether the current process has a package identity.
    /// </summary>
    public static bool IsPackaged
    {
        get
        {
            uint length = 0;
            return GetCurrentPackageFullName(&length, null) != AppModelErrorNoPackage;
        }
    }
}
