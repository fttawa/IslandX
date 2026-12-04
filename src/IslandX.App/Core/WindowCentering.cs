namespace IslandX.Core;

/// <summary>
/// 按所在显示器的物理水平边界与当前窗口 DPI 缩放比计算水平居中坐标（DIP）。
/// 仅负责水平居中，纵向锚定由调用方保持 <c>Top = 0</c>。
/// </summary>
public static class WindowCentering
{
    public static double CalculateCenteredLeft(
        int monitorLeftPx, int monitorRightPx, double windowWidthDip, double dpiScaleX)
    {
        var scale = double.IsFinite(dpiScaleX) && dpiScaleX > 0 ? dpiScaleX : 1.0;
        var monitorLeftDip = monitorLeftPx / scale;
        var monitorWidthDip = (monitorRightPx - monitorLeftPx) / scale;
        return monitorLeftDip + ((monitorWidthDip - windowWidthDip) / 2.0);
    }
}
