using System.Runtime.InteropServices;

namespace Pry.App.DesktopPet;

/// <summary>
/// Minimal Windows-only Win32 helpers for borderless transparent desktop pet windows:
/// WS_EX_TOOLWINDOW (hide from Alt-Tab), WS_EX_TRANSPARENT (cross-process OS click-through),
/// and GetCursorPos (accurate cursor hit-testing even while click-through is active).
/// </summary>
internal static class DesktopPetWin32
{
    private const int GwlHwndParent = -8;
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public static void ApplyToolWindowStyle(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        try
        {
            var style = GetExStyle(hwnd);
            var updated = (style | WsExToolWindow) & ~WsExAppWindow;
            if (updated != style) SetExStyle(hwnd, updated);
        }
        catch { }
    }

    public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        try
        {
            var style = GetExStyle(hwnd);
            var updated = clickThrough ? (style | WsExTransparent) : (style & ~WsExTransparent);
            if (updated != style) SetExStyle(hwnd, updated);
        }
        catch { }
    }

    /// <summary>
    /// Atomically moves and resizes the top-level pet HWND in a single Win32 call without activating it
    /// or changing its Z-order, preventing intermediate-frame jumps when switching compact/expanded viewports.
    /// </summary>
    public static void SetWindowBoundsNoActivate(IntPtr hwnd, int x, int y, int widthPx, int heightPx)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || widthPx <= 0 || heightPx <= 0) return;
        try
        {
            _ = SetWindowPos(hwnd, IntPtr.Zero, x, y, widthPx, heightPx, SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
        }
        catch { }
    }

    /// <summary>
    /// Sets or clears the Win32 owner window (<c>GWLP_HWNDPARENT</c>) for a top-level owned window.
    /// When the compact pet window is owned by the chat overlay window, Windows guarantees the pet
    /// stays strictly above the black input bar even while the user focuses and types inside the bar.
    /// Always clear the owner back to <see cref="IntPtr.Zero"/> before hiding or closing the overlay!
    /// </summary>
    public static void SetOwnerWindow(IntPtr ownedHwnd, IntPtr ownerHwnd)
    {
        if (!OperatingSystem.IsWindows() || ownedHwnd == IntPtr.Zero) return;
        try
        {
            if (IntPtr.Size == 8) _ = SetWindowLongPtr64(ownedHwnd, GwlHwndParent, ownerHwnd);
            else _ = SetWindowLong32(ownedHwnd, GwlHwndParent, ownerHwnd.ToInt32());
        }
        catch { }
    }

    /// <summary>
    /// Places <paramref name="behindHwnd"/> immediately beneath <paramref name="anchorHwnd"/> in Z-order
    /// without moving, resizing, or activating either window.
    /// </summary>
    public static void PlaceWindowBehind(IntPtr behindHwnd, IntPtr anchorHwnd)
    {
        if (!OperatingSystem.IsWindows() || behindHwnd == IntPtr.Zero || anchorHwnd == IntPtr.Zero) return;
        try
        {
            _ = SetWindowPos(behindHwnd, anchorHwnd, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch { }
    }

    /// <summary>
    /// Moves two top-level windows in a single atomic Win32 DWM commit so dragging the pet while
    /// expanded keeps the star and the black input bar locked pixel-for-pixel with zero tearing.
    /// </summary>
    public static void MoveTwoWindowsNoActivate(IntPtr hwndA, int xA, int yA, IntPtr hwndB, int xB, int yB)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (hwndA != IntPtr.Zero && hwndB != IntPtr.Zero)
            {
                var hdwp = BeginDeferWindowPos(2);
                if (hdwp != IntPtr.Zero)
                {
                    const uint flags = SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder;
                    hdwp = DeferWindowPos(hdwp, hwndA, IntPtr.Zero, xA, yA, 0, 0, flags);
                    if (hdwp != IntPtr.Zero)
                        hdwp = DeferWindowPos(hdwp, hwndB, IntPtr.Zero, xB, yB, 0, 0, flags);
                    if (hdwp != IntPtr.Zero && EndDeferWindowPos(hdwp))
                        return;
                }
            }
            if (hwndA != IntPtr.Zero)
                _ = SetWindowPos(hwndA, IntPtr.Zero, xA, yA, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
            if (hwndB != IntPtr.Zero)
                _ = SetWindowPos(hwndB, IntPtr.Zero, xB, yB, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
        }
        catch { }
    }

    public static bool TryGetWindowRect(IntPtr hwnd, out int left, out int top, out int width, out int height)
    {
        if (OperatingSystem.IsWindows() && hwnd != IntPtr.Zero)
        {
            try
            {
                if (GetWindowRect(hwnd, out var rc))
                {
                    left = rc.Left;
                    top = rc.Top;
                    width = rc.Right - rc.Left;
                    height = rc.Bottom - rc.Top;
                    return true;
                }
            }
            catch { }
        }
        left = top = width = height = 0;
        return false;
    }

    public static bool TryGetCursorScreenPosition(out int x, out int y)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (GetCursorPos(out var pt))
                {
                    x = pt.X;
                    y = pt.Y;
                    return true;
                }
            }
            catch { }
        }
        x = 0;
        y = 0;
        return false;
    }

    private static long GetExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64() : GetWindowLong32(hwnd, GwlExStyle);

    private static void SetExStyle(IntPtr hwnd, long value)
    {
        if (IntPtr.Size == 8) _ = SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(value));
        else _ = SetWindowLong32(hwnd, GwlExStyle, (int)value);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr BeginDeferWindowPos(int nNumWindows);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr DeferWindowPos(
        IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);
}
