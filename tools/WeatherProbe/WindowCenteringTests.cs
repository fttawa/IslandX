using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using IslandX;
using IslandX.Core;
using IslandX.Interop;

namespace WeatherProbe;

internal static class WindowCenteringTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 水平居中自检（WindowCentering / LibraryImport MonitorInfo / Top=0 约束）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // 1. 常见分辨率、旋转与 PerMonitorV2 DPI 缩放下的物理水平对称性
        var cases = new (string Label, int LeftPx, int RightPx, double WinDip, double ScaleX, double ExpectedLeftDip)[]
        {
            ("2880x1920 @ 200% 横屏", 0, 2880, 640, 2.0, 400.0),
            ("1920x2880 @ 200% 竖屏旋转", 0, 1920, 640, 2.0, 160.0),
            ("1920x1080 @ 100% 标准屏", 0, 1920, 640, 1.0, 640.0),
            ("3840x2160 @ 150% 4K", 0, 3840, 640, 1.5, 960.0),
            ("左侧扩展屏 [-1920, 0) @ 100%", -1920, 0, 640, 1.0, -1280.0),
            ("右侧扩展屏 [2560, 4480) @ 125%", 2560, 4480, 640, 1.25, 2496.0),
        };

        foreach (var c in cases)
        {
            var leftDip = WindowCentering.CalculateCenteredLeft(c.LeftPx, c.RightPx, c.WinDip, c.ScaleX);
            var leftPhysMargin = (leftDip * c.ScaleX) - c.LeftPx;
            var rightPhysMargin = c.RightPx - ((leftDip + c.WinDip) * c.ScaleX);
            var ok = Math.Abs(leftDip - c.ExpectedLeftDip) < 1e-6
                && Math.Abs(leftPhysMargin - rightPhysMargin) <= 1.0;
            Check(c.Label, ok, $"got={leftDip:F2}, expected={c.ExpectedLeftDip:F2}, margins=({leftPhysMargin:F1},{rightPhysMargin:F1})");
        }

        // 2. 非法 DPI 缩放安全回退至 1.0，不抛异常也不产生 NaN/Infinity
        var fallbackZero = WindowCentering.CalculateCenteredLeft(0, 1920, 640, 0);
        var fallbackNeg = WindowCentering.CalculateCenteredLeft(0, 1920, 640, -1.5);
        var fallbackNan = WindowCentering.CalculateCenteredLeft(0, 1920, 640, double.NaN);
        var fallbackInf = WindowCentering.CalculateCenteredLeft(0, 1920, 640, double.PositiveInfinity);
        Check("非法 DPI 缩放安全回退 1.0",
            Math.Abs(fallbackZero - 640) < 1e-6
            && Math.Abs(fallbackNeg - 640) < 1e-6
            && Math.Abs(fallbackNan - 640) < 1e-6
            && Math.Abs(fallbackInf - 640) < 1e-6,
            $"zero={fallbackZero}, neg={fallbackNeg}, nan={fallbackNan}, inf={fallbackInf}");

        // 3. 真实 Win32 LibraryImport (MonitorFromWindow + GetMonitorInfoW + GetDpiForWindow) 与 STA Top=0 验证
        var sta = WpfTestHost.Run(() =>
        {
            var win = new IslandWindow();
            try
            {
                var hwnd = new WindowInteropHelper(win).EnsureHandle();
                var hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
                var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                var gotInfo = hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(hMonitor, ref info);
                var winDpi = NativeMethods.GetDpiForWindow(hwnd);
                var scaleX = winDpi > 0 ? winDpi / 96.0 : VisualTreeHelper.GetDpi(win).DpiScaleX;
                var expectedLeft = WindowCentering.CalculateCenteredLeft(
                    info.rcMonitor.Left, info.rcMonitor.Right, win.Width, scaleX);

                // 先故意偏置 Left / Top，调用 Reposition 校验水平纠偏且严格保持 Top = 0
                win.Left = expectedLeft + 120;
                win.Top = 48;
                win.Reposition();

                var ok = gotInfo
                    && info.rcMonitor.Right > info.rcMonitor.Left
                    && Math.Abs(win.Left - expectedLeft) <= 0.5
                    && Math.Abs(win.Top) <= 0.5;
                return (ok, $"gotInfo={gotInfo}, mon=[{info.rcMonitor.Left},{info.rcMonitor.Right}), dpi={winDpi}, left={win.Left:F2}(exp={expectedLeft:F2}), top={win.Top:F2}");
            }
            finally
            {
                win.Close();
            }
        });
        Check("实机 LibraryImport MonitorInfo 与 STA Reposition 水平纠偏 + Top=0 约束", sta.Ok, sta.Detail);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
