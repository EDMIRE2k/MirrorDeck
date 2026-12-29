using System;
using MirrorDeck.Core.Models;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MirrorDeck.App.Interop;

internal static class Win11WindowStyler
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect Area => new(Left, Top, Right-Left, Bottom-Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor, Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint="GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor,ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd,out PixelRect rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int w,int h,uint flags);

    internal static Rect Constrain(Rect rect,Rect area)
    {
        double width = Math.Min(rect.Width,area.Width);
        double height = Math.Min(rect.Height,area.Height);
        bool missing = !area.IntersectsWith(rect);
        return new Rect(missing ? area.X + Math.Floor((area.Width-width)/2) : Math.Clamp(rect.X,area.X,area.Right-width),
            missing ? area.Y + Math.Floor((area.Height-height)/2) : Math.Clamp(rect.Y,area.Y,area.Bottom-height),
            width,height);
    }

    private static Rect MonitorWorkArea(Window window)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo {Size=Marshal.SizeOf<MonitorInfo>()};
        return hwnd != 0 && GetMonitorInfo(MonitorFromWindow(hwnd,2),ref info) ? info.Work.Area : Rect.Empty;
    }

    internal static void FitMinimum(Window window)
    {
        var area = MonitorWorkArea(window);
        if (area.IsEmpty) return;
        var dpi = VisualTreeHelper.GetDpi(window);
        window.MinWidth = Math.Min(800,Math.Floor(area.Width / dpi.DpiScaleX));
        window.MinHeight = Math.Min(580,Math.Floor(area.Height / dpi.DpiScaleY));
    }

    // Use physical coordinates throughout: virtual screen bounds can include
    // empty space between monitors and WPF units can differ per display.
    internal static void RestoreToWorkArea(Window window)
    {
        FitMinimum(window);
        var area = MonitorWorkArea(window);
        nint hwnd = new WindowInteropHelper(window).Handle;
        if (window.WindowState != WindowState.Normal || area.IsEmpty || !GetWindowRect(hwnd,out var current)) return;
        var target = Constrain(current.Area,area);
        if (target != current.Area)
            SetWindowPos(hwnd,0,(int)target.X,(int)target.Y,(int)target.Width,(int)target.Height,0x14);
    }

	private struct Margins
	{
		public int Left;

		public int Right;

		public int Top;

		public int Bottom;
	}

	private const int DwmwaUseImmersiveDarkMode = 20;

	private const int DwmwaWindowCornerPreference = 33;

	private const int DwmwaSystemBackdropType = 38;

	public static void Apply(Window window, bool useDarkMode)
	{
		nint handle = new WindowInteropHelper(window).Handle;
		if (handle != IntPtr.Zero)
		{
			TrySet(handle, DwmwaUseImmersiveDarkMode, useDarkMode ? 1 : 0);
			TrySet(handle, DwmwaWindowCornerPreference, 2);
            bool available = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && !SystemParameters.HighContrast;
            int type = !available ? 1 : App.Appearance.Backdrop switch
            {
                DeckBackdrop.Solid => 1,
                DeckBackdrop.Wallpaper => 2,
                _ => 3
            };
            bool glass = DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref type, sizeof(int)) >= 0 && type != 1;
            var margins = new Margins { Left = glass ? -1 : 0 };
            DwmExtendFrameIntoClientArea(handle, ref margins);
            var background = glass ? Brushes.Transparent : (SolidColorBrush)Application.Current.Resources["AppBackgroundBrush"];
            window.Background = background;
            if (HwndSource.FromHwnd(handle)?.CompositionTarget is HwndTarget target)
                target.BackgroundColor = background.Color;
		}
	}

	private static void TrySet(nint handle, int attribute, int value)
	{
		DwmSetWindowAttribute(handle, attribute, ref value, 4);
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

	[DllImport("dwmapi.dll")]
	private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);
}
