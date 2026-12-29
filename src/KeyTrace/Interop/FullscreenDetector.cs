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
        "Shell_InputSwitchTopLevelWindow",
        "Xaml_WindowedPopupClass",
        "EdgeUiInputTopWndClass",
        "Windows.UI.Input.InputSite.WindowClass",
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

        // 过滤 DWM Cloaked 隐形 UWP/WinUI 窗口（切换虚拟桌面或挂起应用时 IsWindowVisible 仍可能为 true）
        if (NativeMethods.DwmGetWindowAttribute(fg, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return false;
        }

        // 过滤不抢焦点的工具浮层 / 桌面小组件覆盖层
        long exStyle = NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_EXSTYLE).ToInt64();
        if ((exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) ==
            (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE))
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
        bool coversMonitor = r.Left <= mon.Left &&
                             r.Top <= mon.Top &&
                             r.Right >= mon.Right &&
                             r.Bottom >= mon.Bottom;
        if (!coversMonitor)
        {
            return false;
        }

        // 如果传入了可见任务栏，确认前台窗口确实盖在任务栏之上（避免桌面组件/底层全尺寸窗误触发隐藏）
        if (trayHwnd != IntPtr.Zero && NativeMethods.IsWindowVisible(trayHwnd))
        {
            return IsWindowAbove(fg, trayHwnd);
        }

        return true;
    }

    /// <summary>沿 GW_HWNDPREV 从 target 向上查找，确认 candidate 是否在 Z-order 上位于 target 之上。</summary>
    internal static bool IsWindowAbove(IntPtr candidate, IntPtr target)
    {
        IntPtr cur = target;
        for (int i = 0; i < 256; i++)
        {
            cur = NativeMethods.GetWindow(cur, NativeMethods.GW_HWNDPREV);
            if (cur == IntPtr.Zero)
            {
                return false;
            }

            if (cur == candidate)
            {
                return true;
            }
        }

        return false;
    }
}
