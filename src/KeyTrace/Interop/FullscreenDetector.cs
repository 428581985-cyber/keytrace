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

        // 过滤工具浮层、鼠标穿透覆盖层与桌面小组件
        long exStyle = NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_EXSTYLE).ToInt64();
        if ((exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT)) != 0)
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

        long style = NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_STYLE).ToInt64();
        return EvaluateFullscreenGeometry(r, monitorInfo.rcMonitor, monitorInfo.rcWork, style);
    }

    /// <summary>
    /// 基于窗口矩形、屏幕物理区、工作区和窗口样式判定是否为全屏窗口：
    /// - 必须完整覆盖屏幕物理边界 rcMonitor（普通有常驻任务栏时的最大化窗口底边仅到 rcWork，不会误判）
    /// - 当任务栏开启自动隐藏（rcWork 与 rcMonitor 几乎重合）时，额外要求窗口不带标准标题栏（WS_CAPTION），
    ///   避免普通最大化窗口误判为全屏；Chrome/Edge 全屏视频、F11 与游戏均不依赖 WS_EX_TOPMOST，不会因 Z-order 漏判。
    /// </summary>
    internal static bool EvaluateFullscreenGeometry(
        NativeMethods.RECT windowRect,
        NativeMethods.RECT monitorRect,
        NativeMethods.RECT workRect,
        long style)
    {
        bool coversMonitor = windowRect.Left <= monitorRect.Left &&
                             windowRect.Top <= monitorRect.Top &&
                             windowRect.Right >= monitorRect.Right &&
                             windowRect.Bottom >= monitorRect.Bottom;
        if (!coversMonitor)
        {
            return false;
        }

        // 若存在常驻任务栏（工作区显著小于整屏），窗口覆盖整屏即说明已压过任务栏区域
        bool workShrinksMonitor =
            workRect.Left > monitorRect.Left + 8 ||
            workRect.Top > monitorRect.Top + 8 ||
            workRect.Right < monitorRect.Right - 8 ||
            workRect.Bottom < monitorRect.Bottom - 8;
        if (workShrinksMonitor)
        {
            return true;
        }

        // 自动隐藏任务栏时工作区近似等于整屏：要求无标准标题栏，区分真正全屏与普通最大化窗口
        return (style & NativeMethods.WS_CAPTION) != NativeMethods.WS_CAPTION;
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
