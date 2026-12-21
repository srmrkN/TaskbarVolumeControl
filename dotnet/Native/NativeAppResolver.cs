using System;
using System.Runtime.InteropServices;

namespace TaskbarVolumeControl.Native
{
    /// <summary>
    /// Windows Shell Application Resolver COM interface (Windows 8 / 10 / 11).
    /// Used directly by explorer.exe and Taskbar.dll to assign windows and processes
    /// to their authoritative taskbar AppID / AUMID.
    /// Only safe vtable slots 3..9 are declared.
    /// </summary>
    [ComImport]
    [Guid("DE25675A-72DE-44B4-9373-05170450C140")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IApplicationResolver
    {
        // Slot 3
        [PreserveSig]
        int GetAppIDForShortcut(
            IShellItem psi,
            out IntPtr ppszAppID);

        // Slot 4
        [PreserveSig]
        int GetAppIDForShortcutObject(
            IShellLinkW psl,
            IShellItem psi,
            out IntPtr ppszAppID);

        // Slot 5
        [PreserveSig]
        int GetAppIDForWindow(
            IntPtr hwnd,
            out IntPtr ppszAppID,
            out int pfPinningPrevented,
            out int pfExplicitAppID,
            out int pfEmbeddedShortcutValid);

        // Slot 6
        [PreserveSig]
        int GetAppIDForProcess(
            uint dwProcessID,
            out IntPtr ppszAppID,
            out int pfPinningPrevented,
            out int pfExplicitAppID,
            out int pfEmbeddedShortcutValid);

        // Slot 7
        [PreserveSig]
        int GetShortcutForProcess(
            uint dwProcessID,
            out IShellItem? ppsi);

        // Slot 8
        [PreserveSig]
        int GetBestShortcutForAppID(
            [MarshalAs(UnmanagedType.LPWStr)] string pszAppID,
            out IShellItem? ppsi);

        // Slot 9
        [PreserveSig]
        int GetBestShortcutAndAppIDForAppPath(
            [MarshalAs(UnmanagedType.LPWStr)] string pszAppPath,
            out IShellItem? ppsi,
            out IntPtr ppszAppID);
    }

    [ComImport]
    [Guid("660B90C8-73A9-4B58-8CAE-355B7F55341B")]
    internal class ApplicationResolverClass
    {
    }

    [ComImport]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(
            IntPtr topLevelWindow,
            [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    [ComImport]
    [Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A")]
    internal class VirtualDesktopManagerClass
    {
    }
}
