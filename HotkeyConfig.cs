namespace DisplayLullaby;

internal enum TrayAction
{
    Sleep,
    Wake,
    Toggle,
    GlobalOff,
    TemporaryStandby,
    Blackout
}

internal enum DisplayStandbyMethod
{
    DdcStandby,
    Blackout
}

internal sealed record HotkeyBinding(
    int Id,
    NativeMethods.HotkeyModifiers Modifiers,
    uint VirtualKey,
    TrayAction Action,
    string Target,
    string DisplayText);

internal sealed record AppSettings(
    string GlobalOffHotkey,
    string PrimaryStandbyHotkey,
    string PrimaryStandbyTarget,
    string SecondaryStandbyHotkey,
    string SecondaryStandbyTarget,
    MonitorPowerMode PowerMode,
    int TemporaryStandbyWakeDelaySeconds,
    bool IdleDisplaysOffEnabled,
    int IdleDisplaysOffMinutes,
    string PrimaryStandbyMonitorId = "",
    string SecondaryStandbyMonitorId = "",
    DisplayStandbyMethod PrimaryStandbyMethod = DisplayStandbyMethod.DdcStandby,
    DisplayStandbyMethod SecondaryStandbyMethod = DisplayStandbyMethod.DdcStandby);

internal sealed class AppConfig
{
    private const string AppDataFolderName = "DisplayLullaby";
    private const string LegacyAppDataFolderName = "MonitorSleep";
    private const string ConfigFileName = "config.ini";

    private const string DefaultConfig = """
        # DisplayLullaby tray configuration
        #
        # PowerMode can be Standby, Suspend, PowerOff, or SoftOff.
        # Standby is the default because more monitors can wake from it.
        PowerMode=Standby

        # Format: Hotkey=<keys> <global-off|sleep|wake|toggle|temporary-standby|blackout> <target>
        # global-off ignores target and turns all monitors off using Windows.
        Hotkey=F9 global-off all

        # temporary-standby uses DDC/CI as a short-term per-monitor standby until input.
        # Press the same hotkey again, or press any key / move the mouse after a brief
        # grace period, to wake the monitor.
        # When F9 or Idle monitors off turns all monitors off while a display is in
        # temporary standby, DisplayLullaby wakes that monitor first, waits briefly,
        # then sends the Windows global monitor-off command.
        TemporaryStandbyWakeDelaySeconds=4
        Hotkey=F10 temporary-standby DISPLAY1
        Hotkey=F11 temporary-standby DISPLAY2

        # Turn all monitors off (F9-style Windows global monitor-off) after this many
        # minutes without keyboard/mouse input. Skipped while video playback, a
        # presentation, or a full-screen app keeps the display on. Any input wakes them.
        IdleDisplaysOffEnabled=false
        IdleDisplaysOffMinutes=10
        """;

    private AppConfig(
        MonitorPowerMode sleepMode,
        int temporaryStandbyWakeDelaySeconds,
        IdleDisplayOffSettings idleDisplaysOff,
        IReadOnlyList<HotkeyBinding> hotkeys,
        IReadOnlyList<string> warnings,
        string primaryStandbyMonitorId,
        string secondaryStandbyMonitorId)
    {
        SleepMode = sleepMode;
        TemporaryStandbyWakeDelaySeconds = temporaryStandbyWakeDelaySeconds;
        IdleDisplaysOff = idleDisplaysOff;
        Hotkeys = hotkeys;
        Warnings = warnings;
        PrimaryStandbyMonitorId = primaryStandbyMonitorId;
        SecondaryStandbyMonitorId = secondaryStandbyMonitorId;
    }

    public MonitorPowerMode SleepMode { get; }

    public int TemporaryStandbyWakeDelaySeconds { get; }

    public IdleDisplayOffSettings IdleDisplaysOff { get; }

    public IReadOnlyList<HotkeyBinding> Hotkeys { get; }

    public IReadOnlyList<string> Warnings { get; }

    public string PrimaryStandbyMonitorId { get; }

    public string SecondaryStandbyMonitorId { get; }

    public static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDataFolderName, ConfigFileName);

    private static string LegacyConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LegacyAppDataFolderName, ConfigFileName);

    public static AppConfig LoadOrCreate()
    {
        var path = ConfigPath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (!File.Exists(path))
        {
            WriteInitialConfig(path);
        }

        MigrateRemovedRoleTargets(path);
        return Parse(File.ReadAllLines(path));
    }

    public AppSettings ToSettings(IReadOnlyList<ConnectedDisplay>? connectedDisplays = null)
    {
        var global = Hotkeys.FirstOrDefault(static hotkey => hotkey.Action == TrayAction.GlobalOff);
        var (primary, secondary) = FindTemporaryStandbyHotkeys();

        var primaryTarget = NormalizeRemovedRoleTarget(string.IsNullOrWhiteSpace(primary?.Target) ? "DISPLAY1" : primary.Target);
        var secondaryTarget = NormalizeRemovedRoleTarget(string.IsNullOrWhiteSpace(secondary?.Target) ? "DISPLAY2" : secondary.Target);
        var primaryMethod = primary?.Action == TrayAction.Blackout ? DisplayStandbyMethod.Blackout : DisplayStandbyMethod.DdcStandby;
        var secondaryMethod = secondary?.Action == TrayAction.Blackout ? DisplayStandbyMethod.Blackout : DisplayStandbyMethod.DdcStandby;
        var primaryMonitorId = PrimaryStandbyMonitorId;
        var secondaryMonitorId = SecondaryStandbyMonitorId;

        if (connectedDisplays is { Count: > 0 })
        {
            var resolved = DisplayTargetResolver.ResolveTargets(
                [
                    new HotkeyTargetSlot(primaryTarget, primaryMonitorId, PreferPrimary: true),
                    new HotkeyTargetSlot(secondaryTarget, secondaryMonitorId, PreferPrimary: false)
                ],
                connectedDisplays);

            primaryTarget = resolved[0];
            secondaryTarget = resolved[1];

            var primaryMatch = connectedDisplays.FirstOrDefault(display => DisplayTargetResolver.MatchesDisplay(display, primaryTarget));
            var secondaryMatch = connectedDisplays.FirstOrDefault(display => DisplayTargetResolver.MatchesDisplay(display, secondaryTarget));
            if (primaryMatch is not null && !string.IsNullOrWhiteSpace(primaryMatch.MonitorId))
            {
                primaryMonitorId = primaryMatch.MonitorId;
            }

            if (secondaryMatch is not null && !string.IsNullOrWhiteSpace(secondaryMatch.MonitorId))
            {
                secondaryMonitorId = secondaryMatch.MonitorId;
            }
        }

        return new AppSettings(
            ExtractHotkeyText(global, "F9"),
            ExtractHotkeyText(primary, "F10"),
            primaryTarget,
            ExtractHotkeyText(secondary, "F11"),
            secondaryTarget,
            SleepMode,
            TemporaryStandbyWakeDelaySeconds,
            IdleDisplaysOff.Enabled,
            IdleDisplaysOff.WaitMinutes,
            primaryMonitorId,
            secondaryMonitorId,
            primaryMethod,
            secondaryMethod);
    }

    public IReadOnlyDictionary<int, string> ResolveHotkeyTargets(IReadOnlyList<ConnectedDisplay> connectedDisplays)
    {
        var (primary, secondary) = FindTemporaryStandbyHotkeys();
        var perDisplayHotkeys = Hotkeys
            .Where(static hotkey => hotkey.Action != TrayAction.GlobalOff)
            .ToArray();

        var slots = new HotkeyTargetSlot[perDisplayHotkeys.Length];
        for (var i = 0; i < perDisplayHotkeys.Length; i++)
        {
            var binding = perDisplayHotkeys[i];
            var isPrimarySlot = ReferenceEquals(binding, primary);
            var isSecondarySlot = ReferenceEquals(binding, secondary);
            var savedMonitorId = isPrimarySlot
                ? PrimaryStandbyMonitorId
                : isSecondarySlot
                    ? SecondaryStandbyMonitorId
                    : string.Empty;

            slots[i] = new HotkeyTargetSlot(
                binding.Target,
                savedMonitorId,
                PreferPrimary: isPrimarySlot || (!isSecondarySlot && binding.Target.Equals("DISPLAY1", StringComparison.OrdinalIgnoreCase)));
        }

        var resolvedTargets = DisplayTargetResolver.ResolveTargets(slots, connectedDisplays);
        var map = new Dictionary<int, string>(Hotkeys.Count);
        foreach (var hotkey in Hotkeys)
        {
            if (hotkey.Action == TrayAction.GlobalOff)
            {
                map[hotkey.Id] = hotkey.Target;
            }
        }

        for (var i = 0; i < perDisplayHotkeys.Length; i++)
        {
            map[perDisplayHotkeys[i].Id] = resolvedTargets[i];
        }

        return map;
    }

    public string ResolveTarget(string configuredTarget, IReadOnlyList<ConnectedDisplay> connectedDisplays, int? hotkeyId = null)
    {
        if (connectedDisplays.Count == 0 || configuredTarget.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return configuredTarget;
        }

        var map = ResolveHotkeyTargets(connectedDisplays);
        if (hotkeyId.HasValue && map.TryGetValue(hotkeyId.Value, out var byId))
        {
            return byId;
        }

        var matchingBinding = Hotkeys.FirstOrDefault(hotkey =>
            hotkey.Action != TrayAction.GlobalOff &&
            hotkey.Target.Equals(configuredTarget, StringComparison.OrdinalIgnoreCase));
        if (matchingBinding is not null && map.TryGetValue(matchingBinding.Id, out var byTarget))
        {
            return byTarget;
        }

        return DisplayTargetResolver.ResolveTargets(
            [new HotkeyTargetSlot(configuredTarget, string.Empty, PreferPrimary: configuredTarget.Equals("DISPLAY1", StringComparison.OrdinalIgnoreCase))],
            connectedDisplays)[0];
    }

    private (HotkeyBinding? Primary, HotkeyBinding? Secondary) FindTemporaryStandbyHotkeys()
    {
        var perDisplayHotkeys = Hotkeys
            .Where(static hotkey => hotkey.Action is TrayAction.TemporaryStandby or TrayAction.Blackout)
            .ToArray();

        var primary = perDisplayHotkeys.FirstOrDefault(static hotkey => hotkey.Target.Equals("DISPLAY1", StringComparison.OrdinalIgnoreCase))
                      ?? perDisplayHotkeys.FirstOrDefault();
        var secondary = perDisplayHotkeys.FirstOrDefault(static hotkey => hotkey.Target.Equals("DISPLAY2", StringComparison.OrdinalIgnoreCase))
                        ?? perDisplayHotkeys.FirstOrDefault(hotkey => !ReferenceEquals(hotkey, primary));
        return (primary, secondary);
    }

    public static void SaveSettings(AppSettings settings)
    {
        var path = ConfigPath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, BuildConfig(settings));
    }

    public static bool TryValidateSettings(AppSettings settings, out string warning)
    {
        if (!TryValidateHotkeyText(settings.GlobalOffHotkey, out warning))
        {
            warning = $"All monitors off hotkey: {warning}";
            return false;
        }

        if (!TryValidateHotkeyText(settings.PrimaryStandbyHotkey, out warning))
        {
            warning = $"F10 standby hotkey: {warning}";
            return false;
        }

        if (!TryValidateHotkeyText(settings.SecondaryStandbyHotkey, out warning))
        {
            warning = $"F11 standby hotkey: {warning}";
            return false;
        }

        if (!TryValidateDistinctHotkeys(settings, out warning))
        {
            return false;
        }

        if (!TryValidateTargetText(settings.PrimaryStandbyTarget, out warning))
        {
            warning = $"F10 standby target: {warning}";
            return false;
        }

        if (!TryValidateTargetText(settings.SecondaryStandbyTarget, out warning))
        {
            warning = $"F11 standby target: {warning}";
            return false;
        }

        if (settings.PrimaryStandbyTarget.Trim().Equals(settings.SecondaryStandbyTarget.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            warning = "Primary and secondary standby targets must be different.";
            return false;
        }

        if (settings.TemporaryStandbyWakeDelaySeconds is < 0 or > 60)
        {
            warning = "Wake delay seconds must be between 0 and 60.";
            return false;
        }

        if (!IdleDisplayOffSettings.IsValidWaitMinutes(settings.IdleDisplaysOffMinutes))
        {
            warning = $"Idle monitors-off minutes must be between {IdleDisplayOffSettings.MinWaitMinutes} and {IdleDisplayOffSettings.MaxWaitMinutes}.";
            return false;
        }

        warning = string.Empty;
        return true;
    }

    private static bool TryValidateDistinctHotkeys(AppSettings settings, out string warning)
    {
        var hotkeys = new[]
        {
            ("All monitors off", settings.GlobalOffHotkey),
            ("Primary standby", settings.PrimaryStandbyHotkey),
            ("Secondary standby", settings.SecondaryStandbyHotkey)
        };

        for (var i = 0; i < hotkeys.Length; i++)
        {
            for (var j = i + 1; j < hotkeys.Length; j++)
            {
                if (SameHotkey(hotkeys[i].Item2, hotkeys[j].Item2))
                {
                    warning = $"{hotkeys[j].Item1} hotkey must be different from {hotkeys[i].Item1}.";
                    return false;
                }
            }
        }

        warning = string.Empty;
        return true;
    }

    private static bool SameHotkey(string left, string right)
    {
        return TryParseKeyChord(left.Trim(), out var leftModifiers, out var leftVirtualKey, out _) &&
               TryParseKeyChord(right.Trim(), out var rightModifiers, out var rightVirtualKey, out _) &&
               leftModifiers == rightModifiers &&
               leftVirtualKey == rightVirtualKey;
    }

    public static bool TryValidateHotkeyText(string text, out string warning)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            warning = "hotkey cannot be empty.";
            return false;
        }

        return TryParseKeyChord(text.Trim(), out _, out _, out warning);
    }

    private static void WriteInitialConfig(string path)
    {
        var legacyPath = LegacyConfigPath;
        if (File.Exists(legacyPath))
        {
            File.WriteAllText(path, MigrateLegacyConfig(File.ReadAllText(legacyPath)));
            return;
        }

        var connected = MonitorController.GetConnectedDisplays();
        if (connected.Length > 0)
        {
            var defaults = DisplayTargetResolver.ChooseDefaultTargets(connected);
            var settings = new AppSettings(
                "F9",
                "F10",
                defaults.PrimaryTarget,
                "F11",
                defaults.SecondaryTarget,
                MonitorPowerMode.Standby,
                4,
                IdleDisplayOffSettings.Default.Enabled,
                IdleDisplayOffSettings.Default.WaitMinutes,
                defaults.PrimaryMonitorId,
                defaults.SecondaryMonitorId);
            File.WriteAllText(path, BuildConfig(settings));
            return;
        }

        File.WriteAllText(path, DefaultConfig);
    }

    private static string MigrateLegacyConfig(string configText) =>
        configText.Replace("MonitorSleep", "DisplayLullaby", StringComparison.Ordinal);

    private static bool MigrateRemovedRoleTargets(string path)
    {
        var original = File.ReadAllText(path);
        var primaryTarget = GetDetectedDisplayTarget(primary: true, "DISPLAY1");
        var secondaryTarget = GetDetectedDisplayTarget(primary: false, "DISPLAY2");
        var migratedLines = original
            .Split(["\r\n", "\n"], StringSplitOptions.None)
            .Select(line => MigrateRemovedRoleTargetLine(line, primaryTarget, secondaryTarget));
        var migrated = string.Join(Environment.NewLine, migratedLines);

        if (!migrated.Equals(original, StringComparison.Ordinal))
        {
            File.WriteAllText(path, migrated);
            return true;
        }

        return false;
    }

    private static string MigrateRemovedRoleTargetLine(string line, string primaryTarget, string secondaryTarget)
    {
        var commentIndex = line.IndexOf('#');
        var active = commentIndex < 0 ? line : line[..commentIndex];
        var comment = commentIndex < 0 ? string.Empty : line[commentIndex..];
        var splitAt = active.IndexOf('=');
        if (splitAt < 0 || !active[..splitAt].Trim().Equals("Hotkey", StringComparison.OrdinalIgnoreCase))
        {
            return MigrateRemovedRoleWording(line, primaryTarget, secondaryTarget);
        }

        var value = active[(splitAt + 1)..];
        var leadingWhitespace = value.Length - value.TrimStart().Length;
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !TryMapRemovedRoleTarget(parts[2], primaryTarget, secondaryTarget, out var replacement))
        {
            return MigrateRemovedRoleWording(line, primaryTarget, secondaryTarget);
        }

        var migratedLine = string.Concat(
            active[..(splitAt + 1)],
            new string(' ', leadingWhitespace),
            parts[0],
            " ",
            parts[1],
            " ",
            replacement,
            comment);
        return MigrateRemovedRoleWording(migratedLine, primaryTarget, secondaryTarget);
    }

    private static string MigrateRemovedRoleWording(string line, string primaryTarget, string secondaryTarget) =>
        line.Replace("current primary monitor", primaryTarget, StringComparison.OrdinalIgnoreCase)
            .Replace("current secondary monitor", secondaryTarget, StringComparison.OrdinalIgnoreCase)
            .Replace("primary display", primaryTarget, StringComparison.OrdinalIgnoreCase)
            .Replace("secondary display", secondaryTarget, StringComparison.OrdinalIgnoreCase);

    private static string GetDetectedDisplayTarget(bool primary, string fallback) =>
        MonitorController.TryGetRoleDisplayName(primary, out var displayName) ? displayName : fallback;

    private static string NormalizeRemovedRoleTarget(string target)
    {
        if (TryMapRemovedRoleTarget(target, "DISPLAY1", "DISPLAY2", out var replacement))
        {
            return replacement;
        }

        return target;
    }

    private static bool TryMapRemovedRoleTarget(string target, string primaryReplacement, string secondaryReplacement, out string replacement)
    {
        if (target.Equals("primary", StringComparison.OrdinalIgnoreCase))
        {
            replacement = primaryReplacement;
            return true;
        }

        if (target.Equals("secondary", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("non-primary", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("nonprimary", StringComparison.OrdinalIgnoreCase))
        {
            replacement = secondaryReplacement;
            return true;
        }

        replacement = string.Empty;
        return false;
    }

    private static string BuildConfig(AppSettings settings)
    {
        var primaryTarget = NormalizeConfigToken(settings.PrimaryStandbyTarget, "DISPLAY1");
        var secondaryTarget = NormalizeConfigToken(settings.SecondaryStandbyTarget, "DISPLAY2");
        var primaryAction = SerializeStandbyMethod(settings.PrimaryStandbyMethod);
        var secondaryAction = SerializeStandbyMethod(settings.SecondaryStandbyMethod);
        var monitorIdLines = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(settings.PrimaryStandbyMonitorId))
        {
            monitorIdLines.Add($"PrimaryStandbyMonitorId={settings.PrimaryStandbyMonitorId.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(settings.SecondaryStandbyMonitorId))
        {
            monitorIdLines.Add($"SecondaryStandbyMonitorId={settings.SecondaryStandbyMonitorId.Trim()}");
        }

        var monitorIdSection = monitorIdLines.Count == 0
            ? string.Empty
            : Environment.NewLine + string.Join(Environment.NewLine, monitorIdLines);

        return $"""
            # DisplayLullaby tray configuration
            #
            # F9 uses the Windows global monitor-off command.
            # F10 uses {primaryAction} for {primaryTarget}.
            # F11 uses {secondaryAction} for {secondaryTarget}.
            # blackout covers one monitor in pure black (ideal for OLED) while you keep working on another monitor; press the hotkey again or click the black screen to wake.
            # temporary-standby uses DDC/CI until keyboard/mouse input, and hands off cleanly on F9 or Idle monitors off.
            PowerMode={SerializePowerMode(settings.PowerMode)}
            TemporaryStandbyWakeDelaySeconds={settings.TemporaryStandbyWakeDelaySeconds}
            Hotkey={settings.GlobalOffHotkey.Trim()} global-off all
            Hotkey={settings.PrimaryStandbyHotkey.Trim()} {primaryAction} {primaryTarget}
            Hotkey={settings.SecondaryStandbyHotkey.Trim()} {secondaryAction} {secondaryTarget}{monitorIdSection}

            # After IdleDisplaysOffMinutes without keyboard/mouse input, turn all monitors off with the F9-style
            # Windows global monitor-off command. Skipped while video, a presentation, or a full-screen app keeps the display on.
            IdleDisplaysOffEnabled={IdleDisplayOffSettings.SerializeEnabled(settings.IdleDisplaysOffEnabled)}
            IdleDisplaysOffMinutes={settings.IdleDisplaysOffMinutes}
            """;
    }

    private static string SerializeStandbyMethod(DisplayStandbyMethod method) =>
        method == DisplayStandbyMethod.Blackout ? "blackout" : "temporary-standby";

    private static string ExtractHotkeyText(HotkeyBinding? binding, string fallback)
    {
        if (binding is null)
        {
            return fallback;
        }

        var parts = binding.DisplayText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? fallback : parts[0];
    }

    private static string NormalizeConfigToken(string value, string fallback)
    {
        var trimmed = value.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? fallback
            : trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
    }

    private static bool TryValidateTargetText(string text, out string warning)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            warning = "target cannot be empty.";
            return false;
        }

        if (TryMapRemovedRoleTarget(trimmed, "DISPLAY1", "DISPLAY2", out _))
        {
            warning = $"'{trimmed}' is no longer supported; use a DISPLAY name such as DISPLAY1.";
            return false;
        }

        warning = string.Empty;
        return true;
    }

    private static string SerializePowerMode(MonitorPowerMode powerMode) =>
        powerMode switch
        {
            MonitorPowerMode.Standby => "Standby",
            MonitorPowerMode.Suspend => "Suspend",
            MonitorPowerMode.PowerOff => "PowerOff",
            MonitorPowerMode.SoftOff => "SoftOff",
            _ => "Standby"
        };

    public static AppConfig Parse(IEnumerable<string> lines)
    {
        var sleepMode = MonitorPowerMode.Standby;
        var temporaryStandbyWakeDelaySeconds = 4;
        var idleDisplaysOff = IdleDisplayOffSettings.Default;
        var primaryStandbyMonitorId = string.Empty;
        var secondaryStandbyMonitorId = string.Empty;
        var hotkeys = new List<HotkeyBinding>();
        var warnings = new List<string>();
        var nextHotkeyId = 100;
        var lineNumber = 0;

        foreach (var rawLine in lines)
        {
            lineNumber++;
            var trimmedRaw = rawLine.Trim();
            if (trimmedRaw.Length == 0 || trimmedRaw.StartsWith('#'))
            {
                continue;
            }

            var rawSplitAt = trimmedRaw.IndexOf('=');
            if (rawSplitAt > 0)
            {
                var rawName = trimmedRaw[..rawSplitAt].Trim();
                if (rawName.Equals("PrimaryStandbyMonitorId", StringComparison.OrdinalIgnoreCase))
                {
                    primaryStandbyMonitorId = trimmedRaw[(rawSplitAt + 1)..].Trim();
                    continue;
                }

                if (rawName.Equals("SecondaryStandbyMonitorId", StringComparison.OrdinalIgnoreCase))
                {
                    secondaryStandbyMonitorId = trimmedRaw[(rawSplitAt + 1)..].Trim();
                    continue;
                }
            }

            var line = StripComment(rawLine).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var splitAt = line.IndexOf('=');
            if (splitAt < 0)
            {
                warnings.Add($"Line {lineNumber}: expected Name=Value.");
                continue;
            }

            var name = line[..splitAt].Trim();
            var value = line[(splitAt + 1)..].Trim();
            if (name.Equals("PowerMode", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParsePowerMode(value, out var parsedMode))
                {
                    sleepMode = parsedMode;
                }
                else
                {
                    warnings.Add($"Line {lineNumber}: unknown PowerMode '{value}'.");
                }
            }
            else if (name.Equals("TemporaryStandbyIdleMinutes", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("DdcHandoffIdleMinutes", StringComparison.OrdinalIgnoreCase))
            {
                // Retired setting: IdleDisplaysOffMinutes is now the single idle timer.
                // Ignored silently so existing config.ini files load cleanly without warnings.
            }
            else if (name.Equals("TemporaryStandbyWakeDelaySeconds", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("DdcWakeDelaySeconds", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseIntSetting(value, 0, 60, out var parsedSeconds))
                {
                    temporaryStandbyWakeDelaySeconds = parsedSeconds;
                }
                else
                {
                    warnings.Add($"Line {lineNumber}: TemporaryStandbyWakeDelaySeconds must be between 0 and 60.");
                }
            }
            else if (name.Equals("IdleDisplaysOffEnabled", StringComparison.OrdinalIgnoreCase))
            {
                if (IdleDisplayOffSettings.TryParseEnabled(value, out var parsedEnabled))
                {
                    idleDisplaysOff = idleDisplaysOff with { Enabled = parsedEnabled };
                }
                else
                {
                    warnings.Add($"Line {lineNumber}: IdleDisplaysOffEnabled must be true or false.");
                }
            }
            else if (name.Equals("IdleDisplaysOffMinutes", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseIntSetting(value, IdleDisplayOffSettings.MinWaitMinutes, IdleDisplayOffSettings.MaxWaitMinutes, out var parsedIdleMinutes))
                {
                    idleDisplaysOff = idleDisplaysOff with { WaitMinutes = parsedIdleMinutes };
                }
                else
                {
                    warnings.Add($"Line {lineNumber}: IdleDisplaysOffMinutes must be between {IdleDisplayOffSettings.MinWaitMinutes} and {IdleDisplayOffSettings.MaxWaitMinutes}.");
                }
            }
            else if (name.Equals("Hotkey", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseHotkey(value, nextHotkeyId, out var hotkey, out var warning))
                {
                    hotkeys.Add(hotkey);
                    nextHotkeyId++;
                }
                else
                {
                    warnings.Add($"Line {lineNumber}: {warning}");
                }
            }
            else
            {
                warnings.Add($"Line {lineNumber}: unknown setting '{name}'.");
            }
        }

        AddDuplicateHotkeyWarnings(hotkeys, warnings);
        return new AppConfig(
            sleepMode,
            temporaryStandbyWakeDelaySeconds,
            idleDisplaysOff,
            hotkeys,
            warnings,
            primaryStandbyMonitorId,
            secondaryStandbyMonitorId);
    }

    private static void AddDuplicateHotkeyWarnings(IReadOnlyList<HotkeyBinding> hotkeys, List<string> warnings)
    {
        var seen = new Dictionary<(NativeMethods.HotkeyModifiers Modifiers, uint VirtualKey), HotkeyBinding>();
        foreach (var hotkey in hotkeys)
        {
            var chord = (hotkey.Modifiers, hotkey.VirtualKey);
            if (seen.TryGetValue(chord, out var existing))
            {
                warnings.Add($"Hotkey '{ExtractHotkeyText(hotkey, hotkey.DisplayText)}' duplicates '{ExtractHotkeyText(existing, existing.DisplayText)}'. Only one command can use a hotkey.");
                continue;
            }

            seen.Add(chord, hotkey);
        }
    }

    private static bool TryParsePowerMode(string text, out MonitorPowerMode powerMode)
    {
        if (text.Equals("SoftOff", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("Off", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("5", StringComparison.OrdinalIgnoreCase))
        {
            powerMode = MonitorPowerMode.SoftOff;
            return true;
        }

        if (text.Equals("Standby", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("2", StringComparison.OrdinalIgnoreCase))
        {
            powerMode = MonitorPowerMode.Standby;
            return true;
        }

        if (text.Equals("Suspend", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("3", StringComparison.OrdinalIgnoreCase))
        {
            powerMode = MonitorPowerMode.Suspend;
            return true;
        }

        if (text.Equals("PowerOff", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("Power-Off", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("4", StringComparison.OrdinalIgnoreCase))
        {
            powerMode = MonitorPowerMode.PowerOff;
            return true;
        }

        powerMode = MonitorPowerMode.SoftOff;
        return false;
    }

    private static bool TryParseHotkey(string value, int id, out HotkeyBinding binding, out string warning)
    {
        binding = null!;
        warning = string.Empty;

        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
        {
            warning = "expected '<keys> <global-off|sleep|wake|toggle|temporary-standby|blackout> <target>'.";
            return false;
        }

        if (!TryParseKeyChord(parts[0], out var modifiers, out var virtualKey, out warning))
        {
            return false;
        }

        if (!TryParseAction(parts[1], out var action))
        {
            warning = $"unknown action '{parts[1]}'.";
            return false;
        }

        var target = parts[2];
        if (!TryValidateTargetText(target, out warning))
        {
            return false;
        }

        binding = new HotkeyBinding(id, modifiers, virtualKey, action, target, value);
        return true;
    }

    private static bool TryParseAction(string value, out TrayAction action)
    {
        if (value.Equals("sleep", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.Sleep;
            return true;
        }

        if (value.Equals("wake", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.Wake;
            return true;
        }

        if (value.Equals("toggle", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.Toggle;
            return true;
        }

        if (value.Equals("temporary-standby", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("temp-standby", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("ddc-standby", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.TemporaryStandby;
            return true;
        }

        if (value.Equals("blackout", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("blackout-oled", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("oled-blackout", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.Blackout;
            return true;
        }

        if (value.Equals("global-off", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("monitor-off", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("monitors-off", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            action = TrayAction.GlobalOff;
            return true;
        }

        action = TrayAction.Sleep;
        return false;
    }

    private static bool TryParseIntSetting(string text, int minValue, int maxValue, out int value)
    {
        if (int.TryParse(text, out value) && value >= minValue && value <= maxValue)
        {
            return true;
        }

        value = minValue;
        return false;
    }

    private static bool TryParseKeyChord(string text, out NativeMethods.HotkeyModifiers modifiers, out uint virtualKey, out string warning)
    {
        modifiers = NativeMethods.HotkeyModifiers.NoRepeat;
        virtualKey = 0;
        warning = string.Empty;

        var tokens = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            warning = "empty hotkey.";
            return false;
        }

        foreach (var token in tokens[..^1])
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.HotkeyModifiers.Control;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.HotkeyModifiers.Alt;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.HotkeyModifiers.Shift;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= NativeMethods.HotkeyModifiers.Windows;
            }
            else
            {
                warning = $"unknown modifier '{token}'.";
                return false;
            }
        }

        var key = tokens[^1];
        if (!TryParseVirtualKey(key, out virtualKey))
        {
            warning = $"unknown key '{key}'.";
            return false;
        }

        return true;
    }

    private static bool TryParseVirtualKey(string key, out uint virtualKey)
    {
        virtualKey = 0;

        if (key.Length == 1)
        {
            var c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                virtualKey = c;
                return true;
            }
        }

        if (key.StartsWith('F') && int.TryParse(key[1..], out var functionKey) && functionKey is >= 1 and <= 24)
        {
            virtualKey = (uint)(0x70 + functionKey - 1);
            return true;
        }

        if (key.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(key[6..], out var numpadKey) &&
            numpadKey is >= 0 and <= 9)
        {
            virtualKey = (uint)(0x60 + numpadKey);
            return true;
        }

        virtualKey = key.ToUpperInvariant() switch
        {
            "SPACE" => 0x20,
            "TAB" => 0x09,
            "ENTER" => 0x0D,
            "RETURN" => 0x0D,
            "BACKSPACE" => 0x08,
            "ESC" => 0x1B,
            "ESCAPE" => 0x1B,
            "PAUSE" => 0x13,
            "SCROLLLOCK" => 0x91,
            "INSERT" => 0x2D,
            "DELETE" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            _ => 0
        };

        return virtualKey != 0;
    }

    private static string StripComment(string line)
    {
        var index = line.IndexOf('#');
        return index < 0 ? line : line[..index];
    }
}
