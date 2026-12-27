using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace KeyTrace.Interop;

/// <summary>
/// 检测当前前台窗口是否为真正的全屏独占应用（游戏、全屏视频、F11 全屏浏览器等）。
/// 显式排除桌面、开始菜单、任务栏及系统浮层，并基于任务栏所在显示器的真实物理像素判定。
/// </summary>
internal static class FullscreenDetector
{
    private static readonly HashSet<string> NonFullscreenClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "TaskListThumbnailWnd",
        "NotifyIconOverflowWindow",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland",
    };

    /// <summary>
    /// 判断前台窗口是否全屏覆盖了目标屏幕（传入 trayHwnd 时限定与任务栏同屏；未传时检测前台窗口自身所在屏幕）。
    /// </summary>
    internal static bool IsFullscreenForeground(IntPtr selfHwnd, IntPtr trayHwnd = default)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd || (trayHwnd != IntPtr.Zero && fg == trayHwnd))
        {
            return false;
        }

        if (!NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
        {
            return false;
        }

        StringBuilder className = new(128);
        if (NativeMethods.GetClassName(fg, className, className.Capacity) > 0 &&
            NonFullscreenClasses.Contains(className.ToString()))
        {
            return false;
        }

        IntPtr fgMonitor = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (fgMonitor == IntPtr.Zero)
        {
            return false;
        }

        if (trayHwnd != IntPtr.Zero)
        {
            IntPtr trayMonitor = NativeMethods.MonitorFromWindow(trayHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (trayMonitor == IntPtr.Zero || fgMonitor != trayMonitor)
            {
                return false;
            }
        }

        NativeMethods.MONITORINFO monitorInfo = new() { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(fgMonitor, ref monitorInfo))
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(fg, out NativeMethods.RECT r))
        {
            return false;
        }

        NativeMethods.RECT mon = monitorInfo.rcMonitor;
        return r.Left <= mon.Left &&
               r.Top <= mon.Top &&
               r.Right >= mon.Right &&
               r.Bottom >= mon.Bottom;
    }
}
