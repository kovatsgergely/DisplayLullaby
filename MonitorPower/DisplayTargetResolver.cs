namespace DisplayLullaby;

internal sealed record ConnectedDisplay(
    string DeviceName,
    string Description,
    string MonitorId,
    bool IsPrimary);

internal sealed record HotkeyTargetSlot(
    string ConfiguredTarget,
    string SavedMonitorId,
    bool PreferPrimary);

/// <summary>
/// Platform-neutral display target resolution that survives Windows renumbering DISPLAYn names
/// (for example on hybrid dGPU + iGPU systems where the second monitor is DISPLAY5 instead of DISPLAY2,
/// or after cable/dock reconnects).
/// </summary>
internal static class DisplayTargetResolver
{
    public static string TrimDeviceName(string deviceName) =>
        deviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? deviceName[4..]
            : deviceName;

    public static int GetDisplayNumber(string deviceName)
    {
        var trimmed = TrimDeviceName(deviceName.Trim());
        const string prefix = "DISPLAY";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               int.TryParse(trimmed[prefix.Length..], out var number)
            ? number
            : int.MaxValue;
    }

    public static bool IsDisplayDeviceToken(string target)
    {
        var trimmed = TrimDeviceName(target.Trim());
        const string prefix = "DISPLAY";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               int.TryParse(trimmed[prefix.Length..], out _);
    }

    public static bool MatchesDisplay(ConnectedDisplay display, string targetText)
    {
        var trimmedTarget = targetText.Trim();
        if (trimmedTarget.Length == 0)
        {
            return false;
        }

        var normalizedDisplay = TrimDeviceName(display.DeviceName);
        var normalizedTarget = TrimDeviceName(trimmedTarget);

        return display.DeviceName.Equals(trimmedTarget, StringComparison.OrdinalIgnoreCase) ||
               normalizedDisplay.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
               display.Description.Contains(trimmedTarget, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves configured hotkey targets against currently connected displays in three passes:
    /// 1) Direct target match (DISPLAY name or monitor description).
    /// 2) Saved hardware monitor ID match for slots whose DISPLAYn changed.
    /// 3) Unclaimed connected display fallback for stale DISPLAYn slots without stealing another slot's display.
    /// </summary>
    public static string[] ResolveTargets(
        IReadOnlyList<HotkeyTargetSlot> slots,
        IReadOnlyList<ConnectedDisplay> connectedDisplays)
    {
        var resolved = new string[slots.Count];
        if (slots.Count == 0)
        {
            return resolved;
        }

        var ordered = connectedDisplays
            .OrderBy(static display => GetDisplayNumber(display.DeviceName))
            .ThenBy(static display => TrimDeviceName(display.DeviceName), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var claimed = new bool[ordered.Length];
        var matched = new bool[slots.Count];

        // Pass 1: exact / direct match against currently connected displays.
        for (var i = 0; i < slots.Count; i++)
        {
            var configured = slots[i].ConfiguredTarget.Trim();
            if (configured.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                resolved[i] = "all";
                matched[i] = true;
                continue;
            }

            for (var d = 0; d < ordered.Length; d++)
            {
                if (MatchesDisplay(ordered[d], configured))
                {
                    resolved[i] = TrimDeviceName(ordered[d].DeviceName);
                    claimed[d] = true;
                    matched[i] = true;
                    break;
                }
            }
        }

        // Pass 2: saved hardware MonitorId match for unresolved slots (handles DISPLAYn renumbering accurately even with 3+ displays).
        for (var i = 0; i < slots.Count; i++)
        {
            if (matched[i] || string.IsNullOrWhiteSpace(slots[i].SavedMonitorId))
            {
                continue;
            }

            for (var d = 0; d < ordered.Length; d++)
            {
                if (claimed[d])
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(ordered[d].MonitorId) &&
                    ordered[d].MonitorId.Equals(slots[i].SavedMonitorId, StringComparison.OrdinalIgnoreCase))
                {
                    resolved[i] = TrimDeviceName(ordered[d].DeviceName);
                    claimed[d] = true;
                    matched[i] = true;
                    break;
                }
            }
        }

        // Pass 3: stale DISPLAYn fallback to any remaining unclaimed connected display.
        for (var i = 0; i < slots.Count; i++)
        {
            if (matched[i])
            {
                continue;
            }

            var configured = slots[i].ConfiguredTarget.Trim();
            if (!IsDisplayDeviceToken(configured))
            {
                resolved[i] = configured;
                continue;
            }

            var candidateIndex = FindBestUnclaimedDisplayIndex(ordered, claimed, slots[i].PreferPrimary);
            if (candidateIndex >= 0)
            {
                resolved[i] = TrimDeviceName(ordered[candidateIndex].DeviceName);
                claimed[candidateIndex] = true;
                matched[i] = true;
            }
            else
            {
                resolved[i] = TrimDeviceName(configured);
            }
        }

        return resolved;
    }

    public static (string PrimaryTarget, string SecondaryTarget, string PrimaryMonitorId, string SecondaryMonitorId) ChooseDefaultTargets(
        IReadOnlyList<ConnectedDisplay> connectedDisplays)
    {
        var ordered = connectedDisplays
            .OrderBy(static display => GetDisplayNumber(display.DeviceName))
            .ThenBy(static display => TrimDeviceName(display.DeviceName), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ordered.Length == 0)
        {
            return ("DISPLAY1", "DISPLAY2", string.Empty, string.Empty);
        }

        var primary = ordered.FirstOrDefault(static display => display.IsPrimary) ?? ordered[0];
        var secondary = ordered.FirstOrDefault(display => !ReferenceEquals(display, primary));

        var primaryName = TrimDeviceName(primary.DeviceName);
        var secondaryName = secondary is not null
            ? TrimDeviceName(secondary.DeviceName)
            : primaryName.Equals("DISPLAY1", StringComparison.OrdinalIgnoreCase) ? "DISPLAY2" : "DISPLAY1";

        return (primaryName, secondaryName, primary.MonitorId, secondary?.MonitorId ?? string.Empty);
    }

    private static int FindBestUnclaimedDisplayIndex(ConnectedDisplay[] ordered, bool[] claimed, bool preferPrimary)
    {
        for (var d = 0; d < ordered.Length; d++)
        {
            if (!claimed[d] && ordered[d].IsPrimary == preferPrimary)
            {
                return d;
            }
        }

        for (var d = 0; d < ordered.Length; d++)
        {
            if (!claimed[d])
            {
                return d;
            }
        }

        return -1;
    }
}
