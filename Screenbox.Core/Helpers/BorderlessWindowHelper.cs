using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Foundation.Metadata;
using Windows.UI.Core;

namespace Screenbox.Core.Helpers;

[GeneratedComInterface]
[System.Runtime.InteropServices.Guid("45D64A29-A63E-4CB6-B498-5781D298CB4F")]
internal partial interface ICoreWindowInterop
{
    IntPtr GetWindowHandle();
}

/// <summary>
/// Switches the window in and out of borderless mode through the bundled Screenbox.Borderless process.
/// </summary>
internal static partial class BorderlessWindowHelper
{
    private const uint GaRoot = 2;

    // Set by Screenbox.Borderless while the window is borderless.
    private const string BorderlessProperty = "Screenbox.Borderless.Style";

    /// <summary>
    /// Gets a value indicating whether the device can run the bundled desktop process.
    /// </summary>
    [SupportedOSPlatformGuard("windows10.0.22000.0")]
    public static bool IsSupported { get; } =
        ApiInformation.IsApiContractPresent("Windows.ApplicationModel.FullTrustAppContract", 2);

    /// <summary>
    /// Switches the window in or out of borderless mode and waits for the change to complete.
    /// </summary>
    /// <param name="window">The window to change.</param>
    /// <param name="isBorderless"><see langword="true"/> to cover the whole monitor without a border;
    /// <see langword="false"/> to restore the window.</param>
    /// <returns><see langword="true"/> if the window is in the requested mode; otherwise, <see langword="false"/>.</returns>
    public static async Task<bool> TrySetBorderlessAsync(CoreWindow window, bool isBorderless)
    {
        if (!IsSupported) return false;

        try
        {
            IntPtr handle = GetHandle(window);
            if (IsBorderless(handle) == isBorderless) return true;

            string command = isBorderless ? "enter" : "exit";
            FullTrustProcessLaunchResult result =
                await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppWithArgumentsAsync(
                    string.Create(CultureInfo.InvariantCulture, $"{command} {handle}"));
            if (result.LaunchResult != FullTrustLaunchResult.Success) return false;

            // The launcher does not report when the process exits.
            var elapsed = Stopwatch.StartNew();
            while (IsBorderless(handle) != isBorderless)
            {
                if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) return false;
                await Task.Delay(15);
            }

            return true;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Failed to change the borderless mode: {e}");
            return false;
        }
    }

    private static bool IsBorderless(IntPtr handle) =>
        GetProp(GetAncestor(handle, GaRoot), BorderlessProperty) != IntPtr.Zero;

    private static IntPtr GetHandle(CoreWindow window)
    {
        IntPtr nativePtr = ((IWinRTObject)window).NativeObject.ThisPtr;
        var interop = (ICoreWindowInterop)new StrategyBasedComWrappers()
            .GetOrCreateObjectForComInstance(nativePtr, CreateObjectFlags.None);
        return interop.GetWindowHandle();
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetPropW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetProp(IntPtr window, string name);
}
