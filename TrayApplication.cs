using System.Runtime.InteropServices;
using DisplayLullaby.SessionRestore;

namespace DisplayLullaby;

internal sealed unsafe class TrayApplication
{
    private const uint TrayIconId = 1;
    private const int MenuBaseSleep = 1000;
    private const int MenuBaseWake = 2000;
    private const int MenuGlobalOff = 2500;
    private const int MenuTemporaryStandbyPrimary = 2600;
    private const int MenuTemporaryStandbySecondary = 2601;
    private const int MenuSettings = 2800;
    private const int MenuSessionSnapshot = 2900;
    private const int MenuSessionRestore = 2901;
    private const int MenuSessionSettings = 2905;
    private const int MenuReload = 3000;
    private const int MenuExit = 3001;
    private const uint WmRunQueuedAction = NativeMethods.WmApp + 2;
    private const uint TemporaryStandbyTimerIntervalMs = 500;
    private static readonly nuint TemporaryStandbyTimerId = 1;
    private const uint IdleDisplayOffPollIntervalMs = 5000;
    private static readonly nuint IdleDisplayOffTimerId = 3;

    private static readonly NativeMethods.WndProc WindowProc = WndProc;
    private static TrayApplication? _current;

    private readonly Queue<Action> _queuedActions = new();
    private readonly Dictionary<int, HotkeyBinding> _registeredHotkeys = new();
    private readonly Dictionary<string, bool> _targetSleepState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Id, CancellationTokenSource Cts)> _activeWakes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TemporaryStandbyCoordinator _standbyCoordinator = new();
    private readonly BlackoutOverlayManager _blackoutOverlays = new();
    private readonly string _className = "DisplayLullabyTrayWindow";
    private long _nextWakeId;
    private HelpPopupWindow? _helpPopup;
    private SettingsWindow? _settingsWindow;
    private DateTime _lastHelpToggleUtc = DateTime.MinValue;
    private IntPtr _hwnd;
    private IntPtr _consoleDisplayPowerNotifyHandle;
    private AppConfig _config = AppConfig.Parse(Array.Empty<string>());
    private bool _temporaryStandbyTimerRunning;
    private bool _shuttingDown;
    private SessionRestoreController? _sessionRestore;
    private SessionSettingsWindow? _sessionSettingsWindow;
    private readonly IdleDisplayOffTracker _idleDisplayOff = new();
    private bool _idleDisplayOffTimerRunning;

    public static int Run()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        var app = new TrayApplication();
        _current = app;
        return app.RunMessageLoop();
    }

    private int RunMessageLoop()
    {
        _config = AppConfig.LoadOrCreate();
        CreateHiddenWindow();
        RegisterConsoleDisplayStateNotification();
        RegisterShutdownSnapshotPriority();
        AddTrayIcon("DisplayLullaby");
        RegisterConfiguredHotkeys(showWarnings: true);
        StartSessionRestore();
        UpdateIdleDisplayOffTimer();

        while (NativeMethods.GetMessage(out var message, IntPtr.Zero, 0, 0))
        {
            NativeMethods.TranslateMessage(ref message);
            NativeMethods.DispatchMessage(ref message);
        }

        _shuttingDown = true;
        CancelActiveWake("all");
        _blackoutOverlays.Dispose();
        UnregisterConsoleDisplayStateNotification();
        ReleaseShutdownSnapshotPriority();
        UnregisterConfiguredHotkeys();
        StopTemporaryStandbyTimer();
        _sessionRestore?.Dispose();
        StopIdleDisplayOffTimer();
        _settingsWindow?.Close();
        _sessionSettingsWindow?.Close();
        _helpPopup?.Destroy();
        AvaloniaUiHost.Shutdown();
        DeleteTrayIcon();
        _current = null;
        return 0;
    }

    private void CreateHiddenWindow()
    {
        var instance = NativeMethods.GetModuleHandle(null);
        var windowClass = new NativeMethods.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
            lpfnWndProc = WindowProc,
            hInstance = instance,
            hIcon = LoadApplicationIcon(instance),
            hIconSm = LoadApplicationIcon(instance),
            lpszClassName = _className
        };

        var classAtom = NativeMethods.RegisterClassEx(ref windowClass);
        if (classAtom == 0)
        {
            throw new InvalidOperationException($"Could not register tray window class: {NativeMethods.LastErrorMessage()}");
        }

        _hwnd = NativeMethods.CreateWindowEx(
            0,
            _className,
            "DisplayLullaby",
            0,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Could not create tray window: {NativeMethods.LastErrorMessage()}");
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SwHide);
    }

    private void AddTrayIcon(string tip)
    {
        var icon = LoadApplicationIcon(NativeMethods.GetModuleHandle(null));
        var data = CreateNotifyIconData(tip);
        data.uFlags = NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip;
        data.uCallbackMessage = NativeMethods.WmTray;
        data.hIcon = icon;

        NativeMethods.ShellNotifyIcon(NativeMethods.NimAdd, ref data);
        data.uVersion = NativeMethods.NotifyIconVersion4;
        NativeMethods.ShellNotifyIcon(NativeMethods.NimSetVersion, ref data);
    }

    private static IntPtr LoadApplicationIcon(IntPtr instance)
    {
        var icon = NativeMethods.LoadIcon(instance, new IntPtr(NativeMethods.IdIApplication));
        return icon != IntPtr.Zero
            ? icon
            : NativeMethods.LoadIcon(IntPtr.Zero, new IntPtr(NativeMethods.IdIApplication));
    }

    private void DeleteTrayIcon()
    {
        var data = CreateNotifyIconData("DisplayLullaby");
        NativeMethods.ShellNotifyIcon(NativeMethods.NimDelete, ref data);
    }

    private void ShowBalloon(string title, string text)
    {
        var data = CreateNotifyIconData("DisplayLullaby");
        data.uFlags = NativeMethods.NifInfo;
        NativeMethods.CopyFixedString(data.szInfoTitle, 64, title);
        NativeMethods.CopyFixedString(data.szInfo, 256, text);

        NativeMethods.ShellNotifyIcon(NativeMethods.NimModify, ref data);
    }

    private NativeMethods.NotifyIconData CreateNotifyIconData(string tip)
    {
        var data = new NativeMethods.NotifyIconData
        {
            cbSize = (uint)sizeof(NativeMethods.NotifyIconData),
            hWnd = _hwnd,
            uID = TrayIconId
        };

        NativeMethods.CopyFixedString(data.szTip, 128, tip);

        return data;
    }

    private void RegisterConfiguredHotkeys(bool showWarnings)
    {
        UnregisterConfiguredHotkeys();
        var seenChords = new HashSet<(NativeMethods.HotkeyModifiers Modifiers, uint VirtualKey)>();
        foreach (var hotkey in _config.Hotkeys)
        {
            if (!seenChords.Add((hotkey.Modifiers, hotkey.VirtualKey)))
            {
                if (showWarnings)
                {
                    ShowBalloon("DisplayLullaby hotkey skipped", $"{hotkey.DisplayText}: duplicate hotkey.");
                }

                continue;
            }

            if (NativeMethods.RegisterHotKey(_hwnd, hotkey.Id, hotkey.Modifiers, hotkey.VirtualKey))
            {
                _registeredHotkeys.Add(hotkey.Id, hotkey);
            }
            else if (showWarnings)
            {
                ShowBalloon("DisplayLullaby hotkey failed", $"{hotkey.DisplayText}: {NativeMethods.LastErrorMessage()}");
            }
        }

        if (showWarnings && _config.Warnings.Count > 0)
        {
            ShowBalloon("DisplayLullaby config", string.Join(Environment.NewLine, _config.Warnings.Take(3)));
        }
    }

    private void UnregisterConfiguredHotkeys()
    {
        foreach (var id in _registeredHotkeys.Keys)
        {
            NativeMethods.UnregisterHotKey(_hwnd, id);
        }

        _registeredHotkeys.Clear();
    }

    private void ReloadConfiguration(bool showBalloon = true)
    {
        _config = AppConfig.LoadOrCreate();
        RegisterConfiguredHotkeys(showWarnings: true);
        _sessionRestore?.Reload();
        UpdateIdleDisplayOffTimer();
        if (showBalloon)
        {
            ShowBalloon("DisplayLullaby", "Configuration reloaded.");
        }
    }

    private void Execute(TrayAction action, string target, int? hotkeyId = null)
    {
        if (action == TrayAction.GlobalOff)
        {
            var globalOff = _standbyCoordinator.RequestGlobalOff(
                DateTime.UtcNow,
                TryGetLastInputTick(out var lastInputTick) ? lastInputTick : null,
                _config.TemporaryStandbyWakeDelaySeconds);

            if (globalOff.Kind == GlobalOffActionKind.StartHandoffWake)
            {
                _helpPopup?.Hide();
                _targetSleepState[globalOff.Target] = false;
                ShowBalloon(
                    "DisplayLullaby",
                    $"Waking {globalOff.Target} from DDC standby before turning all monitors off.");
                StartBackgroundWake(globalOff.Target, WakeContext.Handoff);
                SyncTemporaryStandbyTimer();
                return;
            }

            SendAllMonitorsOff("Could not turn monitors off");
            SyncTemporaryStandbyTimer();
            return;
        }

        if (action == TrayAction.Blackout)
        {
            ExecuteBlackout(target, hotkeyId);
            return;
        }

        if (action == TrayAction.TemporaryStandby)
        {
            ExecuteTemporaryStandby(target, hotkeyId);
            return;
        }

        var effectiveTarget = ResolveLiveTarget(target, hotkeyId);
        var mode = action switch
        {
            TrayAction.Wake => MonitorPowerMode.On,
            TrayAction.Toggle => ChooseToggleMode(effectiveTarget),
            _ => _config.SleepMode
        };

        if (mode == MonitorPowerMode.On)
        {
            if (_blackoutOverlays.DismissTarget(effectiveTarget))
            {
                _targetSleepState[effectiveTarget] = false;
                return;
            }

            _standbyCoordinator.OnManualWakeStarted(effectiveTarget);
            _targetSleepState[effectiveTarget] = false;
            StartBackgroundWake(effectiveTarget, WakeContext.Manual);
            SyncTemporaryStandbyTimer();
            return;
        }

        _blackoutOverlays.DismissTarget(effectiveTarget);
        CancelActiveWake(effectiveTarget);
        _standbyCoordinator.OnManualSleep(effectiveTarget);

        if (!MonitorController.TryApplyPowerMode(effectiveTarget, mode))
        {
            ShowBalloon("DisplayLullaby", $"Could not {action.ToString().ToLowerInvariant()} monitor '{effectiveTarget}'. Run DisplayLullaby list to inspect DDC/CI.");
            SyncTemporaryStandbyTimer();
            return;
        }

        _targetSleepState[effectiveTarget] = true;
        SyncTemporaryStandbyTimer();
    }

    private void ExecuteBlackout(string configuredTarget, int? hotkeyId = null)
    {
        _helpPopup?.Hide();
        var resolvedTarget = ResolveLiveTarget(configuredTarget, hotkeyId);

        if (_standbyCoordinator.MatchesActiveStandby(resolvedTarget) || _standbyCoordinator.MatchesActiveStandby(configuredTarget))
        {
            var activeTarget = _standbyCoordinator.ActiveStandbyTarget ?? resolvedTarget;
            _standbyCoordinator.OnManualWakeStarted(activeTarget);
            _targetSleepState[activeTarget] = false;
            StartBackgroundWake(activeTarget, WakeContext.FromInput);
            SyncTemporaryStandbyTimer();
        }

        if (!_blackoutOverlays.TryToggle(configuredTarget, resolvedTarget, out var isBlackedOut, out var effectiveDeviceName))
        {
            ShowBalloon("DisplayLullaby", $"Could not blackout monitor '{resolvedTarget}'.");
            return;
        }

        _targetSleepState[effectiveDeviceName] = isBlackedOut;
    }

    private void ExecuteTemporaryStandby(string configuredTarget, int? hotkeyId = null)
    {
        _helpPopup?.Hide();
        if (_standbyCoordinator.MatchesActiveStandby(configuredTarget))
        {
            var activeTarget = _standbyCoordinator.ActiveStandbyTarget ?? configuredTarget;
            _standbyCoordinator.OnManualWakeStarted(activeTarget);
            _targetSleepState[activeTarget] = false;
            StartBackgroundWake(activeTarget, WakeContext.FromInput);
            SyncTemporaryStandbyTimer();
            return;
        }

        var target = ResolveLiveTarget(configuredTarget, hotkeyId);
        _blackoutOverlays.DismissTarget(target);
        if (_standbyCoordinator.MatchesActiveStandby(target))
        {
            var activeTarget = _standbyCoordinator.ActiveStandbyTarget ?? target;
            _standbyCoordinator.OnManualWakeStarted(activeTarget);
            _targetSleepState[activeTarget] = false;
            StartBackgroundWake(activeTarget, WakeContext.FromInput);
            SyncTemporaryStandbyTimer();
            return;
        }

        if (_standbyCoordinator.ActiveStandbyTarget is { } otherTarget)
        {
            _standbyCoordinator.OnManualWakeStarted(otherTarget);
            _targetSleepState[otherTarget] = false;
            StartBackgroundWake(otherTarget, WakeContext.FromInput);
        }

        var sleepMode = _config.SleepMode;
        CancelActiveWake(target);

        if (MonitorController.ChooseToggleMode(target, sleepMode) == MonitorPowerMode.On)
        {
            _standbyCoordinator.OnManualWakeStarted(target);
            _targetSleepState[target] = false;
            StartBackgroundWake(target, WakeContext.Manual);
            SyncTemporaryStandbyTimer();
            return;
        }

        if (!MonitorController.TryApplyPowerMode(target, sleepMode))
        {
            ShowBalloon("DisplayLullaby", $"Could not temporarily standby monitor '{target}'. Run DisplayLullaby list to inspect DDC/CI.");
            SyncTemporaryStandbyTimer();
            return;
        }

        _targetSleepState[target] = true;
        _standbyCoordinator.BeginTemporaryStandby(
            target,
            DateTime.UtcNow,
            TryGetLastInputTick(out var lastInputTick) ? lastInputTick : null,
            aliasTarget: configuredTarget);
        SyncTemporaryStandbyTimer();

        if (_config.IdleDisplaysOff.Enabled)
        {
            ShowBalloon(
                "DisplayLullaby",
                $"Temporary DDC standby sent to {target}. Move mouse or press a key to wake (all off after {_config.IdleDisplaysOff.WaitMinutes} idle min).");
        }
        else
        {
            ShowBalloon("DisplayLullaby", $"Temporary DDC standby sent to {target}. Move mouse or press a key to wake.");
        }
    }

    private string ResolveLiveTarget(string configuredTarget, int? hotkeyId = null)
    {
        if (configuredTarget.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return configuredTarget;
        }

        var connected = MonitorController.GetConnectedDisplays();
        return connected.Length == 0
            ? configuredTarget
            : _config.ResolveTarget(configuredTarget, connected, hotkeyId);
    }

    private void ShowHelp()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastHelpToggleUtc).TotalMilliseconds < 350)
        {
            return;
        }

        _lastHelpToggleUtc = now;
        _helpPopup ??= new HelpPopupWindow((action, target) => PostToMessageLoop(() => Execute(action, target)));

        if (_helpPopup.IsVisible)
        {
            _helpPopup.Hide();
            return;
        }

        if ((now - _helpPopup.LastHiddenUtc).TotalMilliseconds < 250)
        {
            return;
        }

        _helpPopup.Show(_hwnd, BuildHelpContent());
    }

    private void ShowSettings()
    {
        _helpPopup?.Hide();

        if (_settingsWindow is { IsOpen: true })
        {
            _settingsWindow.Show();
            return;
        }

        try
        {
            _settingsWindow = new SettingsWindow(
                _hwnd,
                _config.ToSettings(MonitorController.GetConnectedDisplays()),
                () => PostToMessageLoop(() => ReloadConfiguration(showBalloon: false)),
                (action, target) => PostToMessageLoop(() => Execute(action, target)),
                () => PostToMessageLoop(UnregisterConfiguredHotkeys),
                () => PostToMessageLoop(() => RegisterConfiguredHotkeys(showWarnings: false)),
                () => PostToMessageLoop(() => _settingsWindow = null));
            _settingsWindow.Show();
        }
        catch (Exception ex)
        {
            ShowBalloon("DisplayLullaby", $"Could not open settings: {ex.Message}");
        }
    }

    private HelpPopupContent BuildHelpContent()
    {
        var displays = new List<HelpDisplayRow>();
        var connectedDisplays = new List<ConnectedDisplay>();

        try
        {
            using var session = MonitorController.OpenSession();
            foreach (var target in session.Targets
                         .OrderBy(static target => MonitorController.GetDisplayNumber(target.DeviceName))
                         .ThenBy(static target => TrimDeviceName(target.DeviceName), StringComparer.OrdinalIgnoreCase))
            {
                var trimmedName = TrimDeviceName(target.DeviceName);
                displays.Add(new HelpDisplayRow(trimmedName, target.Description, string.Empty));
                connectedDisplays.Add(new ConnectedDisplay(trimmedName, target.Description, target.MonitorId, target.IsPrimary));
            }
        }
        catch
        {
            displays.Add(new HelpDisplayRow("-", "Could not read displays", ""));
        }

        var resolvedTargets = connectedDisplays.Count > 0
            ? _config.ResolveHotkeyTargets(connectedDisplays)
            : null;
        var hotkeys = _config.Hotkeys
            .Select(hotkey => FormatHotkeyForHelp(
                hotkey,
                resolvedTargets is not null && resolvedTargets.TryGetValue(hotkey.Id, out var resolved)
                    ? resolved
                    : hotkey.Target))
            .ToArray();
        return new HelpPopupContent(displays, hotkeys);
    }

    private HelpHotkeyRow FormatHotkeyForHelp(HotkeyBinding hotkey, string resolvedTarget)
    {
        var parts = hotkey.DisplayText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var key = parts.Length > 0 ? parts[0] : hotkey.DisplayText;
        var target = string.IsNullOrWhiteSpace(resolvedTarget)
            ? (parts.Length > 2 ? parts[2] : hotkey.Target)
            : resolvedTarget;

        var description = hotkey.Action switch
        {
            TrayAction.Sleep => $"standby {target}",
            TrayAction.Wake => $"wake {target}",
            TrayAction.Toggle => $"standby / wake {target}",
            TrayAction.GlobalOff => "turn all monitors off",
            TrayAction.TemporaryStandby => $"standby {target} until input",
            TrayAction.Blackout => _blackoutOverlays.IsBlackedOut(target)
                ? $"wake {target} (blackout on)"
                : $"blackout {target} (OLED)",
            _ => hotkey.DisplayText
        };

        return new HelpHotkeyRow(key, description, hotkey.Action, target);
    }

    private static string TrimDeviceName(string deviceName)
    {
        return deviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? deviceName[4..]
            : deviceName;
    }

    private MonitorPowerMode ChooseToggleMode(string target)
    {
        if (_targetSleepState.TryGetValue(target, out var appThinksTargetIsSleeping))
        {
            return appThinksTargetIsSleeping ? MonitorPowerMode.On : _config.SleepMode;
        }

        return MonitorController.ChooseToggleMode(target, _config.SleepMode);
    }

    private string FormatTemporaryStandbyMenu(AppSettings settings, bool primary)
    {
        var hotkey = primary ? settings.PrimaryStandbyHotkey : settings.SecondaryStandbyHotkey;
        var target = TemporaryStandbyTarget(settings, primary);
        var method = primary ? settings.PrimaryStandbyMethod : settings.SecondaryStandbyMethod;
        return method == DisplayStandbyMethod.Blackout
            ? $"Blackout / wake {target} ({hotkey})"
            : $"Temporary standby / wake {target} ({hotkey})";
    }

    private uint GetStandbyMenuFlags(AppSettings settings, bool primary)
    {
        var method = primary ? settings.PrimaryStandbyMethod : settings.SecondaryStandbyMethod;
        if (method == DisplayStandbyMethod.Blackout)
        {
            var target = TemporaryStandbyTarget(settings, primary);
            if (_blackoutOverlays.IsBlackedOut(target))
            {
                return NativeMethods.MfString | NativeMethods.MfChecked;
            }
        }

        return NativeMethods.MfString;
    }

    private (TrayAction Action, string Target) GetPerDisplayStandbyCommand(bool primary)
    {
        var settings = _config.ToSettings(MonitorController.GetConnectedDisplays());
        var target = TemporaryStandbyTarget(settings, primary);
        var method = primary ? settings.PrimaryStandbyMethod : settings.SecondaryStandbyMethod;
        var action = method == DisplayStandbyMethod.Blackout ? TrayAction.Blackout : TrayAction.TemporaryStandby;
        return (action, target);
    }

    private static string TemporaryStandbyTarget(AppSettings settings, bool primary)
    {
        var target = primary ? settings.PrimaryStandbyTarget : settings.SecondaryStandbyTarget;
        target = target.Trim();
        return target.Length > 0 ? target : primary ? "DISPLAY1" : "DISPLAY2";
    }

    private void ShowContextMenu()
    {
        _helpPopup?.Hide();
        var menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var menuSettings = _config.ToSettings(MonitorController.GetConnectedDisplays());
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuSettings, "Settings...");
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuGlobalOff, "Turn all monitors off");
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            NativeMethods.AppendMenu(menu, GetStandbyMenuFlags(menuSettings, primary: true), MenuTemporaryStandbyPrimary, FormatTemporaryStandbyMenu(menuSettings, primary: true));
            NativeMethods.AppendMenu(menu, GetStandbyMenuFlags(menuSettings, primary: false), MenuTemporaryStandbySecondary, FormatTemporaryStandbyMenu(menuSettings, primary: false));
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            AppendSessionRestoreMenu(menu);
            NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuExit, "Exit");

            if (!NativeMethods.GetCursorPos(out var point))
            {
                point = new NativeMethods.Point();
            }

            NativeMethods.SetForegroundWindow(_hwnd);
            var command = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TpmRightButton | NativeMethods.TpmReturNCmd,
                point.X,
                point.Y,
                0,
                _hwnd,
                IntPtr.Zero);

            HandleMenuCommand(command);
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    private void HandleMenuCommand(uint command)
    {
        if (command == 0)
        {
            return;
        }

        if (command == MenuExit)
        {
            NativeMethods.DestroyWindow(_hwnd);
            return;
        }

        if (command == MenuSettings)
        {
            ShowSettings();
            return;
        }

        if (command is >= MenuSessionSnapshot and <= MenuSessionSettings)
        {
            HandleSessionRestoreCommand(command);
            return;
        }

        if (command == MenuGlobalOff)
        {
            Execute(TrayAction.GlobalOff, "all");
            return;
        }

        if (command == MenuTemporaryStandbyPrimary)
        {
            var (action, target) = GetPerDisplayStandbyCommand(primary: true);
            Execute(action, target);
            return;
        }

        if (command == MenuTemporaryStandbySecondary)
        {
            var (action, target) = GetPerDisplayStandbyCommand(primary: false);
            Execute(action, target);
            return;
        }

        if (command is >= MenuBaseSleep and < MenuBaseWake)
        {
            Execute(TrayAction.Sleep, (command - MenuBaseSleep).ToString());
            return;
        }

        if (command is >= MenuBaseWake and < MenuReload)
        {
            Execute(TrayAction.Wake, (command - MenuBaseWake).ToString());
        }
    }

    /// <summary>
    /// Ask Windows to notify this window early on shutdown so the end-session snapshot
    /// is taken before other apps exit. Released as soon as WM_QUERYENDSESSION is handled.
    /// </summary>
    private void RegisterShutdownSnapshotPriority()
    {
        if (_hwnd != IntPtr.Zero)
        {
            SessionNative.ShutdownBlockReasonCreate(_hwnd, "DisplayLullaby is saving your session");
        }
    }

    private void ReleaseShutdownSnapshotPriority()
    {
        if (_hwnd != IntPtr.Zero)
        {
            SessionNative.ShutdownBlockReasonDestroy(_hwnd);
        }
    }

    private void StartSessionRestore()
    {
        _sessionRestore = new SessionRestoreController(
            notify: (title, text) => PostToMessageLoop(() => ShowBalloon(title, text)),
            startTimer: (id, intervalMs) => NativeMethods.SetTimer(_hwnd, id, intervalMs, IntPtr.Zero) != 0,
            stopTimer: id => NativeMethods.KillTimer(_hwnd, id));
        _sessionRestore.Start();
    }

    private void AppendSessionRestoreMenu(IntPtr menu)
    {
        if (_sessionRestore is null)
        {
            return;
        }

        NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuSessionSettings, "Session: settings...");
        NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuSessionSnapshot, "Session: snapshot now");
        NativeMethods.AppendMenu(menu, NativeMethods.MfString, MenuSessionRestore, _sessionRestore.IsRestoring ? "Session: restoring..." : "Session: restore now");
    }

    private void HandleSessionRestoreCommand(uint command)
    {
        if (_sessionRestore is null)
        {
            return;
        }

        switch (command)
        {
            case MenuSessionSnapshot:
                _sessionRestore.SnapshotNow();
                break;
            case MenuSessionRestore:
                _sessionRestore.RestoreLatest(automatic: false);
                break;
            case MenuSessionSettings:
                ShowSessionSettings();
                break;
        }
    }

    private void ShowSessionSettings()
    {
        _helpPopup?.Hide();
        if (_sessionSettingsWindow is { IsOpen: true })
        {
            _sessionSettingsWindow.Show();
            return;
        }

        try
        {
            var controller = _sessionRestore!;
            _sessionSettingsWindow = new SessionSettingsWindow(new SessionSettingsActions(
                LoadSettings: SessionRestoreController.ReadSettings,
                LoadLatestSnapshot: () => controller.LoadLatestSnapshot(),
                SettingsSaved: () => PostToMessageLoop(() =>
                {
                    controller.Reload();
                    ShowBalloon("Session restore", "Settings saved and applied.");
                }),
                SnapshotNow: () => PostToMessageLoop(controller.SnapshotNow),
                RestoreNow: () => PostToMessageLoop(() => controller.RestoreLatest(automatic: false)),
                OpenSnapshotsFolder: () => PostToMessageLoop(controller.OpenSnapshotFolder),
                Closed: () => PostToMessageLoop(() => _sessionSettingsWindow = null)));
            _sessionSettingsWindow.Show();
        }
        catch (Exception ex)
        {
            ShowBalloon("DisplayLullaby", $"Could not open session settings: {ex.Message}");
        }
    }

    private void PostToMessageLoop(Action action)
    {
        lock (_queuedActions)
        {
            _queuedActions.Enqueue(action);
        }

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.PostMessage(_hwnd, WmRunQueuedAction, 0, 0);
        }
    }

    private void DrainQueuedActions()
    {
        while (true)
        {
            Action? action;
            lock (_queuedActions)
            {
                action = _queuedActions.Count > 0 ? _queuedActions.Dequeue() : null;
            }

            if (action is null)
            {
                return;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                ShowBalloon("DisplayLullaby", ex.Message);
            }
        }
    }

    private void RegisterConsoleDisplayStateNotification()
    {
        if (_hwnd == IntPtr.Zero || _consoleDisplayPowerNotifyHandle != IntPtr.Zero)
        {
            return;
        }

        var guid = NativeMethods.GuidConsoleDisplayState;
        _consoleDisplayPowerNotifyHandle = NativeMethods.RegisterPowerSettingNotification(
            _hwnd,
            ref guid,
            NativeMethods.DeviceNotifyWindowHandle);
    }

    private void UnregisterConsoleDisplayStateNotification()
    {
        if (_consoleDisplayPowerNotifyHandle == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.UnregisterPowerSettingNotification(_consoleDisplayPowerNotifyHandle);
        _consoleDisplayPowerNotifyHandle = IntPtr.Zero;
    }

    private void HandlePowerBroadcast(nuint wParam, nint lParam)
    {
        if (wParam == NativeMethods.PbtPowerSettingChange && lParam != 0)
        {
            var setting = (NativeMethods.PowerBroadcastSetting*)lParam;
            if (setting->PowerSetting == NativeMethods.GuidConsoleDisplayState && setting->DataLength >= sizeof(uint))
            {
                var displayState = *(uint*)&setting->Data;
                var displayOn = displayState != NativeMethods.PowerMonitorOff;
                if (!displayOn)
                {
                    // Screens are now powered off by Windows DPMS; clear any blackout overlays so all displays wake cleanly.
                    _blackoutOverlays.DismissAll();
                }

                var action = _standbyCoordinator.OnConsoleDisplayStateChanged(displayOn, DateTime.UtcNow);
                if (action.Kind == ConsolePowerActionKind.WakeTargetNow)
                {
                    _targetSleepState[action.Target] = false;
                    StartBackgroundWake(action.Target, WakeContext.Recovery);
                }

                SyncTemporaryStandbyTimer();
            }

            return;
        }

        if (wParam == NativeMethods.PbtApmResumeSuspend || wParam == NativeMethods.PbtApmResumeAutomatic)
        {
            _blackoutOverlays.DismissAll();
            var action = _standbyCoordinator.OnSystemResume(DateTime.UtcNow);
            if (action.Kind == ConsolePowerActionKind.WakeTargetNow)
            {
                _targetSleepState[action.Target] = false;
                StartBackgroundWake(action.Target, WakeContext.Recovery);
            }

            SyncTemporaryStandbyTimer();
        }
    }

    private void CancelActiveWake(string target)
    {
        if (target.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in _activeWakes.Values)
            {
                entry.Cts.Cancel();
            }

            _activeWakes.Clear();
            return;
        }

        if (_activeWakes.Remove(target, out var existing))
        {
            existing.Cts.Cancel();
        }

        if (_activeWakes.Remove("all", out var allEntry))
        {
            allEntry.Cts.Cancel();
        }
    }

    private void StartBackgroundWake(string target, WakeContext context)
    {
        if (_shuttingDown)
        {
            return;
        }

        CancelActiveWake(target);
        var wakeId = ++_nextWakeId;
        var cts = new CancellationTokenSource();
        _activeWakes[target] = (wakeId, cts);
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            var outcome = WakeOutcome.Failed;
            try
            {
                outcome = MonitorController.Wake(target, token);
            }
            catch
            {
                outcome = WakeOutcome.Failed;
            }
            finally
            {
                var cancelled = token.IsCancellationRequested;
                cts.Dispose();
                if (!cancelled)
                {
                    PostToMessageLoop(() => CompleteBackgroundWake(target, wakeId, context, outcome));
                }
            }
        });
    }

    private void CompleteBackgroundWake(string target, long wakeId, WakeContext context, WakeOutcome outcome)
    {
        if (_shuttingDown)
        {
            return;
        }

        if (!_activeWakes.TryGetValue(target, out var current) || current.Id != wakeId)
        {
            return;
        }

        _activeWakes.Remove(target);

        switch (context)
        {
            case WakeContext.FromInput:
                _targetSleepState[target] = false;
                _standbyCoordinator.OnWakeFinished(
                    target,
                    outcome,
                    scheduleFollowUpIfUnverified: outcome == WakeOutcome.Failed,
                    DateTime.UtcNow);
                break;

            case WakeContext.Recovery:
                _targetSleepState[target] = false;
                _standbyCoordinator.OnWakeFinished(
                    target,
                    outcome,
                    scheduleFollowUpIfUnverified: false,
                    DateTime.UtcNow);
                break;

            case WakeContext.FollowUp:
                _targetSleepState[target] = false;
                _standbyCoordinator.OnWakeFinished(
                    target,
                    outcome,
                    scheduleFollowUpIfUnverified: false,
                    DateTime.UtcNow);
                break;

            case WakeContext.Manual:
                _standbyCoordinator.OnWakeFinished(
                    target,
                    outcome,
                    scheduleFollowUpIfUnverified: outcome == WakeOutcome.Failed,
                    DateTime.UtcNow);
                if (MonitorPowerPolicy.IsSucceeded(outcome))
                {
                    _targetSleepState[target] = false;
                }
                else
                {
                    ShowBalloon("DisplayLullaby", $"Could not wake monitor '{target}'. Run DisplayLullaby list to inspect DDC/CI.");
                }

                break;

            case WakeContext.Handoff:
                _targetSleepState[target] = false;
                var handoffStillActive = _standbyCoordinator.HasActiveHandoff;
                var sendNow = _standbyCoordinator.CompleteHandoffWake(
                    target,
                    outcome,
                    DateTime.UtcNow,
                    TryGetLastInputTick(out var lastInputTick) ? lastInputTick : null);

                if (sendNow)
                {
                    SendGlobalPowerOffAfterTemporaryStandby();
                }
                else if (!handoffStillActive && outcome == WakeOutcome.Failed)
                {
                    // User already cancelled the handoff by returning; keep retrying the wake.
                    _standbyCoordinator.OnWakeFinished(
                        target,
                        outcome,
                        scheduleFollowUpIfUnverified: true,
                        DateTime.UtcNow);
                }

                break;
        }

        SyncTemporaryStandbyTimer();
    }

    private void SyncTemporaryStandbyTimer()
    {
        if (_standbyCoordinator.NeedsPolling)
        {
            StartTemporaryStandbyTimer();
        }
        else
        {
            StopTemporaryStandbyTimer();
        }
    }

    private void StartTemporaryStandbyTimer()
    {
        if (_temporaryStandbyTimerRunning)
        {
            return;
        }

        if (NativeMethods.SetTimer(_hwnd, TemporaryStandbyTimerId, TemporaryStandbyTimerIntervalMs, IntPtr.Zero) == 0)
        {
            ShowBalloon("DisplayLullaby", $"Could not start temporary standby handoff timer: {NativeMethods.LastErrorMessage()}");
            return;
        }

        _temporaryStandbyTimerRunning = true;
    }

    private void StopTemporaryStandbyTimer()
    {
        if (!_temporaryStandbyTimerRunning)
        {
            return;
        }

        NativeMethods.KillTimer(_hwnd, TemporaryStandbyTimerId);
        _temporaryStandbyTimerRunning = false;
    }

    private void PollTemporaryStandby()
    {
        var hasInput = TryGetLastInputTick(out var lastInputTick);

        var action = _standbyCoordinator.Poll(
            DateTime.UtcNow,
            hasInput ? lastInputTick : null);

        switch (action.Kind)
        {
            case StandbyPollActionKind.WakeFromInput:
                _targetSleepState[action.Target] = false;
                StartBackgroundWake(
                    action.Target,
                    action.ScheduleFollowUp ? WakeContext.Recovery : WakeContext.FromInput);
                break;

            case StandbyPollActionKind.SendGlobalPowerOff:
                SendGlobalPowerOffAfterTemporaryStandby();
                break;

            case StandbyPollActionKind.CancelHandoffDelay:
                break;

            case StandbyPollActionKind.RunWakeFollowUp:
                StartBackgroundWake(action.Target, WakeContext.FollowUp);
                break;
        }

        SyncTemporaryStandbyTimer();
    }

    private void SendGlobalPowerOffAfterTemporaryStandby()
    {
        SendAllMonitorsOff("Could not turn monitors off after temporary standby");
    }

    // Shared by F9 (global-off), the temporary standby handoff, and idle monitors-off:
    // WM_SYSCOMMAND / SC_MONITORPOWER (2) broadcast, the same signal as Windows' display-off timeout.
    private void SendAllMonitorsOff(string failurePrefix)
    {
        _helpPopup?.Hide();
        if (_consoleDisplayPowerNotifyHandle == IntPtr.Zero)
        {
            _blackoutOverlays.DismissAll();
        }

        if (!MonitorController.TrySendGlobalPowerOff())
        {
            ShowBalloon("DisplayLullaby", $"{failurePrefix}: {NativeMethods.LastErrorMessage()}");
        }
    }

    private void UpdateIdleDisplayOffTimer()
    {
        _idleDisplayOff.Reset();
        if (!_config.IdleDisplaysOff.Enabled)
        {
            StopIdleDisplayOffTimer();
            return;
        }

        if (_idleDisplayOffTimerRunning)
        {
            return;
        }

        if (NativeMethods.SetTimer(_hwnd, IdleDisplayOffTimerId, IdleDisplayOffPollIntervalMs, IntPtr.Zero) == 0)
        {
            ShowBalloon("DisplayLullaby", $"Could not start idle monitors-off timer: {NativeMethods.LastErrorMessage()}");
            return;
        }

        _idleDisplayOffTimerRunning = true;
    }

    private void StopIdleDisplayOffTimer()
    {
        if (!_idleDisplayOffTimerRunning)
        {
            return;
        }

        NativeMethods.KillTimer(_hwnd, IdleDisplayOffTimerId);
        _idleDisplayOffTimerRunning = false;
    }

    private void CheckIdleDisplayOff()
    {
        var decision = _idleDisplayOff.Evaluate(_config.IdleDisplaysOff, IdleSystemProbe.Capture());
        if (decision != IdleDisplayOffDecision.Fire)
        {
            return;
        }

        var idleOff = _standbyCoordinator.OnIdleDisplayOffTriggered(
            DateTime.UtcNow,
            TryGetLastInputTick(out var lastInputTick) ? lastInputTick : null,
            _config.TemporaryStandbyWakeDelaySeconds);

        if (idleOff.Kind == GlobalOffActionKind.StartHandoffWake)
        {
            if (idleOff.Target.Length > 0)
            {
                _targetSleepState[idleOff.Target] = false;
                StartBackgroundWake(idleOff.Target, WakeContext.Handoff);
                SyncTemporaryStandbyTimer();
            }

            return;
        }

        SendAllMonitorsOff("Could not turn monitors off after idle");
    }

    private static bool TryGetLastInputTick(out uint lastInputTick)
    {
        var info = new NativeMethods.LastInputInfo
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.LastInputInfo>()
        };

        if (!NativeMethods.GetLastInputInfo(ref info))
        {
            lastInputTick = 0;
            return false;
        }

        lastInputTick = info.dwTime;
        return true;
    }

    private nint HandleWindowMessage(IntPtr hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            return HandleWindowMessageCore(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            ShowBalloon("DisplayLullaby", ex.Message);
            return 0;
        }
    }

    private nint HandleWindowMessageCore(IntPtr hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case NativeMethods.WmTray:
                var trayEvent = GetTrayEvent(lParam);
                if (trayEvent == NativeMethods.WmLButtonUp ||
                    trayEvent == NativeMethods.WmLButtonDblClk ||
                    trayEvent == NativeMethods.NinSelect ||
                    trayEvent == NativeMethods.NinKeySelect)
                {
                    ShowHelp();
                }
                else if (trayEvent == NativeMethods.WmRButtonUp ||
                         trayEvent == NativeMethods.WmContextMenu)
                {
                    ShowContextMenu();
                }

                return 0;

            case SessionNative.WmQueryEndSession:
                // Snapshot first, then drop the shutdown block so we do not hold up the restart.
                _sessionRestore?.OnQueryEndSession();
                ReleaseShutdownSnapshotPriority();
                return 1;

            case SessionNative.WmEndSession:
                _sessionRestore?.OnEndSession(wParam != 0);
                if (wParam == 0)
                {
                    // Shutdown was cancelled; re-register so the next query still arrives early.
                    RegisterShutdownSnapshotPriority();
                }
                else
                {
                    ReleaseShutdownSnapshotPriority();
                }

                return 0;

            case NativeMethods.WmTimer:
                if (_sessionRestore?.HandleTimer(wParam) == true)
                {
                    return 0;
                }

                if (wParam == TemporaryStandbyTimerId)
                {
                    PollTemporaryStandby();
                    return 0;
                }

                if (wParam == IdleDisplayOffTimerId)
                {
                    CheckIdleDisplayOff();
                    return 0;
                }

                return 0;

            case NativeMethods.WmPowerBroadcast:
                HandlePowerBroadcast(wParam, lParam);
                return 1;

            case NativeMethods.WmHotkey:
                if (_registeredHotkeys.TryGetValue((int)wParam, out var hotkey))
                {
                    Execute(hotkey.Action, hotkey.Target, hotkey.Id);
                }

                return 0;

            case WmRunQueuedAction:
                DrainQueuedActions();
                return 0;

            case NativeMethods.WmDisplayChange:
                _blackoutOverlays.RefreshBounds();
                RegisterConfiguredHotkeys(showWarnings: false);
                return 0;

            case NativeMethods.WmDestroy:
                _shuttingDown = true;
                CancelActiveWake("all");
                _blackoutOverlays.Dispose();
                UnregisterConsoleDisplayStateNotification();
                ReleaseShutdownSnapshotPriority();
                StopTemporaryStandbyTimer();
                StopIdleDisplayOffTimer();
                NativeMethods.PostQuitMessage(0);
                return 0;

            default:
                return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    private static uint GetTrayEvent(nint lParam)
    {
        var value = unchecked((uint)(long)lParam);
        return value <= ushort.MaxValue ? value : value & 0xFFFF;
    }

    private static nint WndProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam)
    {
        return _current?.HandleWindowMessage(hwnd, msg, wParam, lParam)
               ?? NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private enum WakeContext
    {
        FromInput,
        Handoff,
        Recovery,
        FollowUp,
        Manual
    }
}
