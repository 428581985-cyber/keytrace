using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using KeyTrace.Analysis;
using KeyTrace.Collect;
using KeyTrace.Bridge;
using Microsoft.Win32;

namespace KeyTrace.Ui;

/// <summary>
/// 统筹 WPF 消息循环、托盘图标、桌面主窗口与可选迷你悬浮条。
/// 支持完整常驻模式（配合 RawInputCollector）与独立只读视图模式（RunViewer）。
/// </summary>
internal static class DesktopAppHost
{
    public static int RunDaemon(
        RawInputCollector collector,
        EventWriter writer,
        UserConfig config,
        string baseDir,
        bool showOnStart)
    {
        Application app = EnsureWpfApp();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        LiveTelemetry telemetry = new();
        collector.EventRecorded += telemetry.Observe;
        using LocalBridgeServer bridge = new(baseDir, () => collector.IsPaused, () => telemetry.Snapshot().LastEventTs);
        bridge.Start();

        bool initialCaptureText = config.CaptureText;
        bool initialEnableHotkey = config.EnableGlobalHotkey;
        if (!config.AutoStartInitialized)
        {
            Control.StartupManager.SetEnabled(true, config.StartSilentOnBoot);
            config.AutoStartInitialized = true;
            SaveConfigSafe(config, baseDir);
        }

        bool showWebPractice = ShouldShowWebPractice(config);
        TrayApplication tray = new(config.HudMode != "hidden", showWebPractice);
        MainWindow? mainWindow = null;
        MiniHudWindow? miniHud = null;
        TaskbarHudWindow? taskbarHud = null;
        SettingsDialog? settingsDialog = null;
        bool exiting = false;
        using CancellationTokenSource backgroundUpdateCts = new();
        using SemaphoreSlim updateWakeSignal = new(0, 1);
        object updateScheduleLock = new();
        DateTimeOffset? lastUpdateCheckSuccessUtc = null;
        DateTimeOffset? nextUpdateCheckDueUtc = DateTimeOffset.UtcNow + Updates.UpdateService.InitialAutoCheckDelay;

        void SignalUpdateLoop()
        {
            try
            {
                if (updateWakeSignal.CurrentCount == 0)
                {
                    updateWakeSignal.Release();
                }
            }
            catch (ObjectDisposedException)
            {
                // Ignore during shutdown
            }
            catch (SemaphoreFullException)
            {
                // Already signaled
            }
        }

        void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume || exiting)
            {
                return;
            }

            lock (updateScheduleLock)
            {
                nextUpdateCheckDueUtc = Updates.UpdateService.ComputeResumeDueUtc(
                    DateTimeOffset.UtcNow,
                    lastUpdateCheckSuccessUtc,
                    nextUpdateCheckDueUtc);
            }

            SignalUpdateLoop();
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        DispatcherTimer hudTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        long lastTrayTick = 0;

        void OpenPracticePage() => OpenUrl(PracticeUrl(config), tray.Notify);

        void SyncMiniHudVisual()
        {
            LiveTelemetrySnapshot snap = telemetry.Snapshot();
            if (miniHud is not null && miniHud.IsVisible)
            {
                miniHud.UpdateState(snap, collector.IsPaused, config.CaptureText);
            }

            if (taskbarHud is not null && taskbarHud.IsVisible)
            {
                taskbarHud.UpdateState(snap, collector.IsPaused);
            }
        }

        void SetHudMode(string mode)
        {
            string normalized = mode is "floating" or "taskbar" or "hidden" ? mode : "floating";
            config.HudMode = normalized;
            config.ShowMiniHud = normalized != "hidden";
            SaveConfigSafe(config, baseDir);
            tray.SetMiniHudVisible(normalized != "hidden");

            if (normalized == "floating")
            {
                if (taskbarHud is not null)
                {
                    taskbarHud.Close();
                    taskbarHud = null;
                }

                if (miniHud is null)
                {
                    miniHud = CreateMiniHud(config, baseDir, canTogglePause: true, OpenPracticePage, OpenMainWindow, OpenSettingsDialog, collector.TogglePause, () => SetHudMode("hidden"));
                }

                miniHud.UpdateState(telemetry.Snapshot(), collector.IsPaused, config.CaptureText);
                miniHud.Show();
            }
            else if (normalized == "taskbar")
            {
                if (miniHud is not null)
                {
                    miniHud.Close();
                    miniHud = null;
                }

                if (taskbarHud is null)
                {
                    taskbarHud = CreateTaskbarHud(
                        config,
                        baseDir,
                        canTogglePause: true,
                        OpenPracticePage,
                        OpenMainWindow,
                        () => SetHudMode("floating"),
                        OpenSettingsDialog,
                        collector.TogglePause,
                        () => SetHudMode("hidden"));
                }

                taskbarHud.UpdateState(telemetry.Snapshot(), collector.IsPaused);
                taskbarHud.Show();
            }
            else
            {
                if (miniHud is not null)
                {
                    miniHud.Close();
                    miniHud = null;
                }

                if (taskbarHud is not null)
                {
                    taskbarHud.Close();
                    taskbarHud = null;
                }
            }

            settingsDialog?.SyncFromConfig(config);
        }

        void RestartApp()
        {
            if (exiting)
            {
                return;
            }

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c timeout /t 1 /nobreak >nul & start \"\" \"{exePath}\" run",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                }
                catch
                {
                    // 忽略启动失败，仍正常关闭当前实例
                }
            }

            collector.RequestStop();
            Shutdown();
        }

        void OpenSettingsDialog()
        {
            if (exiting)
            {
                return;
            }

            if (settingsDialog is not null)
            {
                settingsDialog.SyncFromConfig(config);
                if (settingsDialog.WindowState == WindowState.Minimized)
                {
                    settingsDialog.WindowState = WindowState.Normal;
                }

                settingsDialog.Activate();
                return;
            }

            settingsDialog = new SettingsDialog(
                config,
                dataDirectory: baseDir,
                initialCaptureText: initialCaptureText,
                initialEnableHotkey: initialEnableHotkey,
                onHudModeChanged: SetHudMode,
                onMiniHudExpandedChanged: expanded =>
                {
                    config.MiniHudExpanded = expanded;
                    SaveConfigSafe(config, baseDir);
                    miniHud?.SetExpanded(expanded);
                    SyncMiniHudVisual();
                },
                onHideLiveTextChanged: hide =>
                {
                    config.HideLiveText = hide;
                    SaveConfigSafe(config, baseDir);
                    miniHud?.SetHideLiveText(hide);
                    SyncMiniHudVisual();
                },
                onResetHudPosition: () =>
                {
                    config.MiniHudLeft = null;
                    config.MiniHudTop = null;
                    config.TaskbarHudOffsetX = 0;
                    SaveConfigSafe(config, baseDir);
                    if (config.HudMode == "floating" && miniHud is not null)
                    {
                        miniHud.Close();
                        miniHud = null;
                        SetHudMode("floating");
                    }
                    else if (config.HudMode == "taskbar" && taskbarHud is not null)
                    {
                        taskbarHud.Close();
                        taskbarHud = null;
                        SetHudMode("taskbar");
                    }
                },
                onStartSilentOnBootChanged: silent =>
                {
                    config.StartSilentOnBoot = silent;
                    SaveConfigSafe(config, baseDir);
                },
                onEnableGlobalHotkeyChanged: enabled =>
                {
                    config.EnableGlobalHotkey = enabled;
                    SaveConfigSafe(config, baseDir);
                },
                onOnlyRecordTextInputsChanged: enabled =>
                {
                    config.OnlyRecordTextInputs = enabled;
                    SaveConfigSafe(config, baseDir);
                    collector.OnlyRecordTextInputs = enabled;
                },
                onCaptureTextChanged: enabled =>
                {
                    config.CaptureText = enabled;
                    SaveConfigSafe(config, baseDir);
                    SyncMiniHudVisual();
                },
                onExclusionsChanged: list =>
                {
                    config.ExtraExclusions = [.. list];
                    SaveConfigSafe(config, baseDir);
                    collector.Exclusions.SetExtra(config.ExtraExclusions);
                },
                onAutoCheckUpdatesChanged: enabled =>
                {
                    config.AutoCheckUpdates = enabled;
                    SaveConfigSafe(config, baseDir);
                },
                onAutoDownloadUpdatesChanged: enabled =>
                {
                    config.AutoDownloadUpdates = enabled;
                    SaveConfigSafe(config, baseDir);
                },
                onCheckUpdateNow: res => OpenUpdateDialog(res),
                onRestartNow: RestartApp);
            settingsDialog.Closed += (_, _) => settingsDialog = null;
            settingsDialog.Show();
            settingsDialog.Activate();
        }

        void OpenMainWindow()
        {
            if (exiting)
            {
                return;
            }

            if (mainWindow is null)
            {
                mainWindow = new MainWindow(
                    collector.DataDirectory,
                    telemetry,
                    isViewerMode: false,
                    isPausedInitial: collector.IsPaused);

                mainWindow.TogglePauseRequested += collector.TogglePause;
                mainWindow.OpenPracticeRequested += OpenPracticePage;
                mainWindow.OpenSettingsRequested += OpenSettingsDialog;
            }

            mainWindow.SetPaused(collector.IsPaused);
            mainWindow.BringToFront();
        }

        void OpenUpdateDialog(Updates.UpdateCheckResult? preloaded = null, string? preloadedInstallerPath = null)
        {
            if (exiting)
            {
                return;
            }

            UpdateDialog dialog = new(
                () =>
                {
                    collector.RequestStop();
                    Shutdown();
                },
                onIgnoreVersion: tag =>
                {
                    config.IgnoredUpdateVersion = tag;
                    SaveConfigSafe(config, baseDir);
                },
                preloadedResult: preloaded,
                preloadedInstallerPath: preloadedInstallerPath);
            dialog.Show();
        }

        void Shutdown()
        {
            if (exiting)
            {
                return;
            }

            exiting = true;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            try
            {
                backgroundUpdateCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore
            }

            SignalUpdateLoop();
            bridge.Dispose();
            hudTimer.Stop();

            if (miniHud is not null)
            {
                miniHud.Close();
                miniHud = null;
            }

            if (taskbarHud is not null)
            {
                taskbarHud.Close();
                taskbarHud = null;
            }

            if (settingsDialog is not null)
            {
                settingsDialog.Close();
                settingsDialog = null;
            }

            if (mainWindow is not null)
            {
                mainWindow.AllowClose = true;
                mainWindow.Close();
                mainWindow = null;
            }

            tray.Shutdown();
            app.Shutdown();
        }

        hudTimer.Tick += (_, _) =>
        {
            long nowTick = Environment.TickCount64;
            if (nowTick - lastTrayTick >= 1000)
            {
                lastTrayTick = nowTick;
                tray.SetEventCount(collector.EventCount);
            }

            SyncMiniHudVisual();
        };

        tray.OpenWindowRequested += OpenMainWindow;
        tray.OpenSettingsRequested += OpenSettingsDialog;
        tray.CheckUpdateRequested += () => OpenUpdateDialog(null);
        tray.ToggleMiniHudRequested += () => SetHudMode(config.HudMode == "hidden" ? "floating" : "hidden");
        tray.TogglePauseRequested += collector.TogglePause;
        tray.OpenWebPracticeRequested += OpenPracticePage;

        tray.ExitRequested += () =>
        {
            collector.RequestStop();
            Shutdown();
        };

        collector.PauseChanged += paused =>
        {
            tray.SetPaused(paused);
            mainWindow?.SetPaused(paused);
            SyncMiniHudVisual();
        };
        collector.ShowRequested += OpenMainWindow;
        collector.Stopped += Shutdown;

        try
        {
            collector.Start();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            tray.Shutdown();
            return 1;
        }

        if (!collector.HotkeyRegistered)
        {
            tray.Notify($"热键 {Control.GlobalHotkey.Description} 被其他程序占用，请用托盘菜单暂停。");
        }

        if (config.HudMode != "hidden")
        {
            SetHudMode(config.HudMode);
        }

        if (showOnStart)
        {
            OpenMainWindow();
        }

        _ = Task.Run(async () =>
        {
            string? promptedTag = null;
            CancellationToken bgToken = backgroundUpdateCts.Token;

            while (!exiting && !bgToken.IsCancellationRequested)
            {
                try
                {
                    DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
                    DateTimeOffset? dueUtc;
                    lock (updateScheduleLock)
                    {
                        dueUtc = nextUpdateCheckDueUtc;
                    }

                    if (!Updates.UpdateService.IsAutoCheckDue(nowUtc, dueUtc))
                    {
                        TimeSpan remaining = dueUtc!.Value - nowUtc;
                        TimeSpan waitSpan = remaining > Updates.UpdateService.AutoCheckPollInterval
                            ? Updates.UpdateService.AutoCheckPollInterval
                            : remaining;
                        if (waitSpan < TimeSpan.FromSeconds(1))
                        {
                            waitSpan = TimeSpan.FromSeconds(1);
                        }

                        await updateWakeSignal.WaitAsync(waitSpan, bgToken);
                        continue;
                    }

                    if (exiting || bgToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!config.AutoCheckUpdates)
                    {
                        lock (updateScheduleLock)
                        {
                            nextUpdateCheckDueUtc = DateTimeOffset.UtcNow + Updates.UpdateService.AutoCheckPollInterval;
                        }

                        continue;
                    }

                    Updates.UpdateCheckResult check = await Updates.UpdateService.CheckLatestAsync(bgToken);
                    bool checkSucceeded = check.ErrorMessage is null;
                    DateTimeOffset checkedAtUtc = DateTimeOffset.UtcNow;
                    lock (updateScheduleLock)
                    {
                        if (checkSucceeded)
                        {
                            lastUpdateCheckSuccessUtc = checkedAtUtc;
                        }

                        nextUpdateCheckDueUtc = Updates.UpdateService.ComputeNextAutoCheckUtc(checkedAtUtc, checkSucceeded);
                    }

                    if (!exiting &&
                        !bgToken.IsCancellationRequested &&
                        Updates.UpdateService.ShouldPromptUpdate(check, config.IgnoredUpdateVersion, promptedTag))
                    {
                        string? downloadedPath = null;
                        if (config.AutoDownloadUpdates && !string.IsNullOrWhiteSpace(check.Latest!.ZipDownloadUrl))
                        {
                            (bool ok, string? pkgPath, _) = await Updates.UpdateService.DownloadAndVerifyInstallerAsync(
                                check.Latest,
                                progress: null,
                                ct: bgToken);
                            if (exiting || bgToken.IsCancellationRequested)
                            {
                                break;
                            }

                            // 后台静默下载失败时不再静默跳过，改为降级弹窗提示用户手动一键更新
                            if (ok && !string.IsNullOrWhiteSpace(pkgPath))
                            {
                                downloadedPath = pkgPath;
                            }
                        }

                        promptedTag = check.Latest!.TagName;
                        _ = app.Dispatcher.BeginInvoke(() =>
                        {
                            if (!exiting)
                            {
                                OpenUpdateDialog(check, downloadedPath);
                            }
                        });
                    }
                }
                catch (OperationCanceledException) when (exiting || bgToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 自动检查更新失败静默忽略，30 分钟后自动重试
                    lock (updateScheduleLock)
                    {
                        nextUpdateCheckDueUtc = Updates.UpdateService.ComputeNextAutoCheckUtc(
                            DateTimeOffset.UtcNow,
                            checkSucceeded: false);
                    }
                }
            }
        });

        hudTimer.Start();
        app.Run();
        writer.Flush();
        return 0;
    }

    public static int RunViewer(string eventsDir, string baseDir, UserConfig config)
    {
        Application app = EnsureWpfApp();
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;

        LiveTelemetry telemetry = new();
        MiniHudWindow? miniHud = null;
        MainWindow mainWindow = new(
            eventsDir,
            telemetry,
            isViewerMode: true,
            isPausedInitial: false)
        {
            AllowClose = true,
        };
        mainWindow.OpenPracticeRequested += () => OpenUrl(PracticeUrl(config), notify: null);

        DispatcherTimer hudTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

        void SetMiniHudVisible(bool visible)
        {
            config.ShowMiniHud = visible;
            SaveConfigSafe(config, baseDir);

            if (visible)
            {
                if (miniHud is null)
                {
                    miniHud = CreateMiniHud(config, baseDir, canTogglePause: false, () => OpenUrl(PracticeUrl(config), notify: null), mainWindow.BringToFront, null, null, () => SetMiniHudVisible(false));
                }

                miniHud.UpdateState(telemetry.Snapshot(), paused: false, config.CaptureText);
                miniHud.Show();
            }
            else if (miniHud is not null)
            {
                miniHud.Close();
                miniHud = null;
            }
        }

        mainWindow.Closed += (_, _) =>
        {
            hudTimer.Stop();
            miniHud?.Close();
            miniHud = null;
        };

        hudTimer.Tick += (_, _) =>
        {
            if (miniHud is not null && miniHud.IsVisible)
            {
                if (!mainWindow.IsVisible)
                {
                    telemetry.PollTodayFile(eventsDir);
                }

                miniHud.UpdateState(telemetry.Snapshot(), paused: false, config.CaptureText);
            }
        };

        if (config.ShowMiniHud)
        {
            SetMiniHudVisible(true);
        }

        hudTimer.Start();
        app.Run(mainWindow);
        return 0;
    }

    private static Application EnsureWpfApp() => Application.Current ?? new Application();

    private static MiniHudWindow CreateMiniHud(
        UserConfig config,
        string baseDir,
        bool canTogglePause,
        Action openPractice,
        Action openMain,
        Action? openSettings,
        Action? togglePause,
        Action hideHud)
    {
        MiniHudWindow hud = new(
            config.MiniHudLeft,
            config.MiniHudTop,
            canTogglePause,
            expandedInitial: config.MiniHudExpanded,
            hideLiveTextInitial: config.HideLiveText);
        hud.OpenPracticeRequested += openPractice;
        hud.OpenMainWindowRequested += openMain;
        if (openSettings is not null)
        {
            hud.OpenSettingsRequested += openSettings;
        }

        if (togglePause is not null)
        {
            hud.TogglePauseRequested += togglePause;
        }

        hud.HideRequested += hideHud;
        hud.PositionChanged += (left, top) =>
        {
            config.MiniHudLeft = left;
            config.MiniHudTop = top;
            SaveConfigSafe(config, baseDir);
        };
        return hud;
    }

    private static TaskbarHudWindow CreateTaskbarHud(
        UserConfig config,
        string baseDir,
        bool canTogglePause,
        Action openPractice,
        Action openMain,
        Action switchToFloating,
        Action? openSettings,
        Action? togglePause,
        Action hideHud)
    {
        TaskbarHudWindow hud = new(config.TaskbarHudOffsetX, canTogglePause);
        hud.OpenPracticeRequested += openPractice;
        hud.OpenMainWindowRequested += openMain;
        hud.SwitchToFloatingRequested += switchToFloating;
        if (openSettings is not null)
        {
            hud.OpenSettingsRequested += openSettings;
        }

        if (togglePause is not null)
        {
            hud.TogglePauseRequested += togglePause;
        }

        hud.HideRequested += hideHud;
        hud.OffsetChanged += offsetX =>
        {
            config.TaskbarHudOffsetX = offsetX;
            SaveConfigSafe(config, baseDir);
        };
        return hud;
    }

    private static void SaveConfigSafe(UserConfig config, string baseDir)
    {
        try
        {
            config.Save(baseDir);
        }
        catch (Exception)
        {
            // 配置保存失败不应打断主流程
        }
    }

    internal static bool ShouldShowWebPractice(UserConfig config) => true;

    internal static string PracticeUrl(UserConfig config)
    {
        string? url = config.WebPracticeUrl?.Trim();
        if (string.IsNullOrEmpty(url) ||
            (Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out Uri? uri)
             && uri.Host is "localhost" or "127.0.0.1" && uri.Port == 18300))
        {
            return "https://app.keytrace.me/";
        }
        return url;
    }

    private static void OpenUrl(string url, Action<string>? notify)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            notify?.Invoke($"打不开页面：{ex.Message}");
        }
    }
}
