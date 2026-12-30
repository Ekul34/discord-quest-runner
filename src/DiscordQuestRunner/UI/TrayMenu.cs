using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DiscordQuestRunner.UI;

/// <summary>Opens a menu at the cursor, kept inside the usable area of the screen the cursor is on.</summary>
internal static partial class TrayMenu
{
    private const uint NearestMonitor = 2;
    private const uint NoSizeNoOrderNoActivate = 0x0001 | 0x0004 | 0x0010;

    public static void Show(ContextMenu menu)
    {
        if (!GetCursorPos(out var cursor))
        {
            return;
        }

        menu.Placement = PlacementMode.MousePoint;
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is not HwndSource source)
            {
                return;
            }

            // Without this, clicking elsewhere would not close the menu.
            SetForegroundWindow(source.Handle);
            Place(source.Handle, cursor);

            // Moving to a screen with different scaling resizes the menu, so place it again afterwards.
            menu.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (menu.IsOpen)
                {
                    Place(source.Handle, cursor);
                }
            });
        };
        menu.IsOpen = true;
    }

    private static void Place(nint window, Point cursor)
    {
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetWindowRect(window, out var size) || !GetMonitorInfo(MonitorFromPoint(cursor, NearestMonitor), ref monitor))
        {
            return;
        }

        var (width, height) = (size.Right - size.Left, size.Bottom - size.Top);
        var area = monitor.WorkArea;
        var x = cursor.X + width > area.Right ? cursor.X - width : cursor.X;
        var y = cursor.Y + height > area.Bottom ? cursor.Y - height : cursor.Y;
        x = Math.Max(area.Left, Math.Min(x, area.Right - width));
        y = Math.Max(area.Top, Math.Min(y, area.Bottom - height));
        SetWindowPos(window, 0, x, y, 0, 0, NoSizeNoOrderNoActivate);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Rect rect);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Area;
        public Rect WorkArea;
        public uint Flags;
    }
}
