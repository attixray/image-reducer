using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Styling;

namespace ImageReducer.App;

internal static class WindowsWindowBehavior
{
    public static void FollowTitleBarTheme(Window window)
    {
        // Avalonia updates native captions itself starting with Windows 11.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19045) ||
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        void Apply(object? sender, EventArgs args)
        {
            if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle || handle.Handle == 0) return;
            const int useImmersiveDarkMode = 20;
            int dark = window.ActualThemeVariant == ThemeVariant.Dark ? 1 : 0;
            if (DwmSetWindowAttribute(handle.Handle, useImmersiveDarkMode, ref dark, sizeof(int)) < 0 || !window.IsVisible) return;

            // Windows 10 caches the caption until its active/inactive appearance changes.
            const uint nonClientActivate = 0x0086;
            bool active = GetActiveWindow() == handle.Handle;
            SendMessageW(handle.Handle, nonClientActivate, active ? 0 : 1, 0);
            SendMessageW(handle.Handle, nonClientActivate, active ? 1 : 0, 0);
        }

        window.ActualThemeVariantChanged += Apply;
        window.Opened += Apply;
        Apply(window, EventArgs.Empty);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    public static void KeepModalOwnerDisabled(Window owner)
    {
        // Avalonia's Win32 style update can re-enable the modal owner during minimize/restore.
        if (OperatingSystem.IsWindows() && owner.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } parent)
            EnableWindow(parent.Handle, false);
    }

    public static void SetModalVisibility(Window dialog, bool visible)
    {
        // Win32 ownership changes can hide the direct child and leave a nested window visible.
        if (OperatingSystem.IsWindows() && dialog.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } modal &&
            IsWindowVisible(modal.Handle) != visible)
        {
            const int hide = 0, showNoActivate = 8;
            ShowWindow(modal.Handle, visible ? showNoActivate : hide);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnableWindow(nint window, bool enable);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetActiveWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
}
