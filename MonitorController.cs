using System.Runtime.InteropServices;

namespace DisplayLullaby;

internal sealed record DisplayTarget(
    int Id,
    IntPtr LogicalHandle,
    IntPtr PhysicalHandle,
    string DeviceName,
    string Description,
    NativeMethods.Rect Bounds,
    bool IsPrimary,
    string MonitorId = "");

internal sealed class MonitorSession : IDisposable
{
    private bool _disposed;

    public MonitorSession(IReadOnlyList<DisplayTarget> targets)
    {
        Targets = targets;
    }

    public IReadOnlyList<DisplayTarget> Targets { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var target in Targets)
        {
            NativeMethods.DestroyPhysicalMonitor(target.PhysicalHandle);
        }
    }
}

internal static unsafe class MonitorController
{
    private static readonly object DdcBusLock = new();
    private static long _lastDdcTick;

    public static MonitorSession OpenSession()
    {
        var logicalMonitors = new List<IntPtr>();
        var handle = GCHandle.Alloc(logicalMonitors);

        try
        {
            NativeMethods.MonitorEnumProc callback = EnumerateLogicalMonitor;
            if (!NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, GCHandle.ToIntPtr(handle)))
            {
                throw new InvalidOperationException($"Could not enumerate monitors: {NativeMethods.LastErrorMessage()}");
            }
        }
        finally
        {
            handle.Free();
        }

        var targets = new List<DisplayTarget>();
        var id = 1;

        foreach (var logicalMonitor in logicalMonitors)
        {
            var info = new NativeMethods.MonitorInfoEx
            {
                cbSize = (uint)sizeof(NativeMethods.MonitorInfoEx)
            };

            if (!NativeMethods.GetMonitorInfo(logicalMonitor, ref info))
            {
                continue;
            }

            var deviceName = NativeMethods.ReadFixedString(info.szDevice, NativeMethods.CchDeviceName);

            if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(logicalMonitor, out var physicalMonitorCount) || physicalMonitorCount == 0)
            {
                continue;
            }

            var physicalMonitors = new NativeMethods.PhysicalMonitor[physicalMonitorCount];
            if (!NativeMethods.GetPhysicalMonitorsFromHMONITOR(logicalMonitor, physicalMonitorCount, physicalMonitors))
            {
                continue;
            }

            var monitorId = TryGetMonitorInterfaceId(deviceName);

            foreach (var physicalMonitor in physicalMonitors)
            {
                var description = NativeMethods.ReadFixedString(
                    physicalMonitor.szPhysicalMonitorDescription,
                    NativeMethods.PhysicalMonitorDescriptionSize);

                targets.Add(new DisplayTarget(
                    id++,
                    logicalMonitor,
                    physicalMonitor.hPhysicalMonitor,
                    deviceName,
                    string.IsNullOrWhiteSpace(description) ? "(unnamed monitor)" : description,
                    info.rcMonitor,
                    (info.dwFlags & NativeMethods.MonitorInfoPrimary) == NativeMethods.MonitorInfoPrimary,
                    monitorId));
            }
        }

        return new MonitorSession(targets);
    }

    public static int ListMonitors(TextWriter output)
    {
        using var session = OpenSession();
        if (session.Targets.Count == 0)
        {
            output.WriteLine("No physical monitors were discovered through the Windows monitor API.");
            output.WriteLine("If you are connected over Remote Desktop or DDC/CI is blocked by the display path, this list may be empty.");
            return 1;
        }

        output.WriteLine("ID  Role     DDC/CI power  Device          Bounds             Description");
        output.WriteLine("--  -------  ------------  --------------  -----------------  -----------");

        foreach (var target in session.Targets)
        {
            var role = target.IsPrimary ? "primary" : "display";
            var power = TryGetPowerMode(target, out var currentPowerMode, out var error)
                ? DescribePowerMode(currentPowerMode)
                : $"no ({error})";

            output.WriteLine(
                $"{target.Id,-2}  {role,-7}  {TrimForColumn(power, 12),-12}  {TrimForColumn(target.DeviceName, 14),-14}  {TrimForColumn(target.Bounds.ToString(), 17),-17}  {target.Description}");
        }

        return 0;
    }

    public static ConnectedDisplay[] GetConnectedDisplays()
    {
        try
        {
            using var session = OpenSession();
            return session.Targets
                .Select(static target => new ConnectedDisplay(
                    TrimDeviceName(target.DeviceName),
                    target.Description,
                    target.MonitorId,
                    target.IsPrimary))
                .ToArray();
        }
        catch
        {
            return Array.Empty<ConnectedDisplay>();
        }
    }

    public static IReadOnlyList<(string DeviceName, NativeMethods.Rect Bounds)> GetLogicalMonitorBounds()
    {
        var logicalMonitors = new List<IntPtr>();
        var handle = GCHandle.Alloc(logicalMonitors);

        try
        {
            NativeMethods.MonitorEnumProc callback = EnumerateLogicalMonitor;
            if (!NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, GCHandle.ToIntPtr(handle)))
            {
                return Array.Empty<(string, NativeMethods.Rect)>();
            }
        }
        finally
        {
            handle.Free();
        }

        var results = new List<(string DeviceName, NativeMethods.Rect Bounds)>(logicalMonitors.Count);
        foreach (var logicalMonitor in logicalMonitors)
        {
            var info = new NativeMethods.MonitorInfoEx
            {
                cbSize = (uint)sizeof(NativeMethods.MonitorInfoEx)
            };

            if (!NativeMethods.GetMonitorInfo(logicalMonitor, ref info))
            {
                continue;
            }

            var deviceName = TrimDeviceName(NativeMethods.ReadFixedString(info.szDevice, NativeMethods.CchDeviceName));
            if (deviceName.Length > 0)
            {
                results.Add((deviceName, info.rcMonitor));
            }
        }

        return results;
    }

    public static bool TryGetMonitorBounds(string targetText, out string resolvedDeviceName, out NativeMethods.Rect bounds)
    {
        var trimmed = TrimDeviceName(targetText.Trim());
        var logicalBounds = GetLogicalMonitorBounds();

        foreach (var monitor in logicalBounds)
        {
            if (monitor.DeviceName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                resolvedDeviceName = monitor.DeviceName;
                bounds = monitor.Bounds;
                return true;
            }
        }

        // Fall back to DDC description / numeric ID match if targetText isn't a DISPLAYn token.
        try
        {
            using var session = OpenSession();
            var match = ResolveTargets(session.Targets, targetText).FirstOrDefault();
            if (match is not null)
            {
                resolvedDeviceName = TrimDeviceName(match.DeviceName);
                bounds = match.Bounds;
                return true;
            }
        }
        catch
        {
            // Ignore DDC errors when resolving logical bounds.
        }

        resolvedDeviceName = string.Empty;
        bounds = default;
        return false;
    }

    public static bool TryGetRoleDisplayName(bool primary, out string displayName)
    {
        displayName = string.Empty;

        try
        {
            using var session = OpenSession();
            var target = primary
                ? session.Targets.FirstOrDefault(static candidate => candidate.IsPrimary)
                : session.Targets.FirstOrDefault(static candidate => !candidate.IsPrimary);

            if (target is null)
            {
                return false;
            }

            displayName = TrimDeviceName(target.DeviceName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int ApplyPowerMode(string targetText, MonitorPowerMode mode, TextWriter output)
    {
        if (mode == MonitorPowerMode.On)
        {
            return ApplyWake(targetText, output);
        }

        using var session = OpenSession();
        var targets = ResolveTargets(session.Targets, targetText).ToArray();
        if (targets.Length == 0)
        {
            output.WriteLine($"No monitor matched '{targetText}'. Run 'DisplayLullaby list' to see monitor IDs.");
            return 2;
        }

        var failures = 0;
        foreach (var target in targets)
        {
            if (TrySleepTarget(target, mode, CancellationToken.None, out var sentMode, out var error))
            {
                output.WriteLine($"{target.Id}: sent {DescribePowerMode((uint)sentMode)} to {target.Description}");
            }
            else
            {
                failures++;
                output.WriteLine($"{target.Id}: failed to send {DescribePowerMode((uint)mode)} to {target.Description}: {error}");
            }
        }

        return failures == 0 ? 0 : 1;
    }

    public static int TogglePowerMode(string targetText, MonitorPowerMode sleepMode, TextWriter output)
    {
        var mode = ChooseToggleMode(targetText, sleepMode);
        return ApplyPowerMode(targetText, mode, output);
    }

    public static bool TryApplyPowerMode(string targetText, MonitorPowerMode mode, CancellationToken cancellationToken = default)
    {
        if (mode == MonitorPowerMode.On)
        {
            return MonitorPowerPolicy.IsSucceeded(Wake(targetText, cancellationToken));
        }

        using var session = OpenSession();
        var targets = ResolveTargets(session.Targets, targetText).ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        var anySucceeded = false;
        foreach (var target in targets)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            anySucceeded |= TrySleepTarget(target, mode, cancellationToken, out _, out _);
        }

        return anySucceeded;
    }

    public static WakeOutcome Wake(string targetText, CancellationToken cancellationToken = default)
    {
        var initialTargets = CaptureTargetSpecs(targetText);
        if (initialTargets.Length == 0)
        {
            if (!TryNormalizeDisplayDeviceName(targetText, out var fallbackDeviceName))
            {
                return WakeOutcome.Failed;
            }

            var recovered = WakeTargetSpec(
                new TargetSpec(0, fallbackDeviceName, targetText),
                cancellationToken,
                out _);

            if (recovered == WakeOutcome.Failed && !cancellationToken.IsCancellationRequested)
            {
                TrySendGlobalWake();
            }

            return recovered;
        }

        var allVerified = true;
        var anyReset = false;
        var anyFailed = false;

        foreach (var spec in initialTargets)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return WakeOutcome.Failed;
            }

            var outcome = WakeTargetSpec(spec, cancellationToken, out _);
            switch (outcome)
            {
                case WakeOutcome.VerifiedOn:
                    break;
                case WakeOutcome.SentUnverified:
                    allVerified = false;
                    break;
                case WakeOutcome.RecoveredBySignalReset:
                    allVerified = false;
                    anyReset = true;
                    break;
                default:
                    allVerified = false;
                    anyFailed = true;
                    break;
            }
        }

        if (anyFailed)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                TrySendGlobalWake();
            }

            return WakeOutcome.Failed;
        }

        if (allVerified)
        {
            return WakeOutcome.VerifiedOn;
        }

        return anyReset ? WakeOutcome.RecoveredBySignalReset : WakeOutcome.SentUnverified;
    }

    public static MonitorPowerMode ChooseToggleMode(string targetText, MonitorPowerMode sleepMode)
    {
        using var session = OpenSession();
        var targets = ResolveTargets(session.Targets, targetText).ToArray();
        if (targets.Length == 0)
        {
            return sleepMode;
        }

        foreach (var target in targets)
        {
            if (!TryGetPowerMode(target, out var currentPowerMode, out _))
            {
                return MonitorPowerMode.On;
            }

            if (MonitorPowerPolicy.ClassifyReadBackPowerMode(currentPowerMode) == WakeVerificationStatus.StillSleeping)
            {
                return MonitorPowerMode.On;
            }
        }

        return sleepMode;
    }

    public static bool TryGetPowerMode(DisplayTarget target, out uint currentPowerMode, out string error)
    {
        return TryGetVcpPowerMode(target.PhysicalHandle, CancellationToken.None, out currentPowerMode, out error);
    }

    public static string DescribePowerMode(uint powerMode) =>
        powerMode switch
        {
            (uint)MonitorPowerMode.On => "on",
            (uint)MonitorPowerMode.Standby => "standby",
            (uint)MonitorPowerMode.Suspend => "suspend",
            (uint)MonitorPowerMode.PowerOff => "power off",
            (uint)MonitorPowerMode.SoftOff => "soft off",
            _ => $"0x{powerMode:X2}"
        };

    public static bool TrySendGlobalPowerOff()
    {
        return SendGlobalMonitorPower(NativeMethods.MonitorPowerOff);
    }

    private static int ApplyWake(string targetText, TextWriter output)
    {
        var initialTargets = CaptureTargetSpecs(targetText);
        if (initialTargets.Length == 0)
        {
            if (TryNormalizeDisplayDeviceName(targetText, out var fallbackDeviceName))
            {
                var outcome = WakeTargetSpec(new TargetSpec(0, fallbackDeviceName, targetText), CancellationToken.None, out var error);
                if (MonitorPowerPolicy.IsSucceeded(outcome))
                {
                    output.WriteLine($"{targetText}: {DescribeWakeOutcome(outcome)}");
                    return 0;
                }

                output.WriteLine($"{targetText}: failed to wake ({error}).");
            }
            else
            {
                output.WriteLine($"No monitor matched '{targetText}'. Run 'DisplayLullaby list' to see monitor IDs.");
                return 2;
            }

            if (TrySendGlobalWake())
            {
                output.WriteLine("A Windows global display wake was sent as a last resort.");
            }

            return 1;
        }

        var failures = 0;
        foreach (var spec in initialTargets)
        {
            var outcome = WakeTargetSpec(spec, CancellationToken.None, out var error);
            if (MonitorPowerPolicy.IsSucceeded(outcome))
            {
                output.WriteLine($"{spec.Id}: {DescribeWakeOutcome(outcome)} ({spec.Description})");
            }
            else
            {
                failures++;
                output.WriteLine($"{spec.Id}: failed to wake {spec.Description}: {error}");
            }
        }

        if (failures > 0)
        {
            if (TrySendGlobalWake())
            {
                output.WriteLine("A Windows global display wake was also sent as a fallback.");
            }
            else
            {
                output.WriteLine($"Windows global display wake failed: {NativeMethods.LastErrorMessage()}");
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static string DescribeWakeOutcome(WakeOutcome outcome) =>
        outcome switch
        {
            WakeOutcome.VerifiedOn => "woke monitor (verified on)",
            WakeOutcome.SentUnverified => "sent wake over DDC/CI",
            WakeOutcome.RecoveredBySignalReset => "reset display signal to wake monitor",
            _ => "failed to wake monitor"
        };

    private static TargetSpec[] CaptureTargetSpecs(string targetText)
    {
        using var session = OpenSession();
        return ResolveTargets(session.Targets, targetText)
            .Select(static target => new TargetSpec(target.Id, target.DeviceName, target.Description))
            .ToArray();
    }

    private static WakeOutcome WakeTargetSpec(TargetSpec spec, CancellationToken cancellationToken, out string lastError)
    {
        var error = "monitor handle unavailable";
        MonitorSession? activeSession = null;
        DisplayTarget? activeTarget = null;

        try
        {
            var outcome = MonitorPowerPolicy.ExecuteWake(
                trySetOn: attempt =>
                {
                    // Re-open the session on every retry so newly re-attached DisplayPort/HDMI links get fresh handles.
                    if (attempt > 0 || activeSession is null || activeTarget is null)
                    {
                        activeSession?.Dispose();
                        activeSession = null;
                        activeTarget = null;

                        try
                        {
                            activeSession = OpenSession();
                            activeTarget = FindMatchingTarget(activeSession.Targets, spec);
                        }
                        catch (Exception ex)
                        {
                            error = ex.Message;
                            return false;
                        }
                    }

                    if (activeTarget is null)
                    {
                        error = $"monitor '{TrimDeviceName(spec.DeviceName)}' not currently enumerated";
                        return false;
                    }

                    return TrySetVcpPowerMode(activeTarget.PhysicalHandle, MonitorPowerMode.On, cancellationToken, out error);
                },
                tryVerifyOn: () =>
                {
                    if (activeTarget is null)
                    {
                        return WakeVerificationStatus.ReadUnsupported;
                    }

                    if (!TryGetVcpPowerMode(activeTarget.PhysicalHandle, cancellationToken, out var currentPowerMode, out _))
                    {
                        return WakeVerificationStatus.ReadUnsupported;
                    }

                    var status = MonitorPowerPolicy.ClassifyReadBackPowerMode(currentPowerMode);
                    if (status == WakeVerificationStatus.StillSleeping)
                    {
                        error = $"monitor still reports {DescribePowerMode(currentPowerMode)}";
                    }

                    return status;
                },
                tryResetSignal: () =>
                {
                    activeSession?.Dispose();
                    activeSession = null;
                    activeTarget = null;
                    return TryResetDisplaySignal(spec.DeviceName);
                },
                sleep: ms => SleepInterruptible(ms, cancellationToken),
                isCancelled: () => cancellationToken.IsCancellationRequested);

            lastError = MonitorPowerPolicy.IsSucceeded(outcome) ? string.Empty : error;
            return outcome;
        }
        finally
        {
            activeSession?.Dispose();
        }
    }

    private static DisplayTarget? FindMatchingTarget(IReadOnlyList<DisplayTarget> targets, TargetSpec spec)
    {
        return targets.FirstOrDefault(candidate =>
                   candidate.DeviceName.Equals(spec.DeviceName, StringComparison.OrdinalIgnoreCase) &&
                   candidate.Description.Equals(spec.Description, StringComparison.OrdinalIgnoreCase))
               ?? targets.FirstOrDefault(candidate =>
                   candidate.DeviceName.Equals(spec.DeviceName, StringComparison.OrdinalIgnoreCase))
               ?? (spec.Id > 0 ? targets.FirstOrDefault(candidate => candidate.Id == spec.Id) : null);
    }

    private static bool TrySleepTarget(
        DisplayTarget target,
        MonitorPowerMode preferredMode,
        CancellationToken cancellationToken,
        out MonitorPowerMode sentMode,
        out string error)
    {
        var lastError = string.Empty;
        var result = MonitorPowerPolicy.ExecuteSleep(
            preferredMode,
            mode => TrySetVcpPowerMode(target.PhysicalHandle, mode, cancellationToken, out lastError),
            ms => SleepInterruptible(ms, cancellationToken),
            () => cancellationToken.IsCancellationRequested);

        sentMode = result.SentMode;
        error = result.Succeeded ? string.Empty : lastError;
        return result.Succeeded;
    }

    private static bool TrySetVcpPowerMode(
        IntPtr physicalHandle,
        MonitorPowerMode mode,
        CancellationToken cancellationToken,
        out string error)
    {
        lock (DdcBusLock)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                error = "cancelled";
                return false;
            }

            WaitForDdcBusGap(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                error = "cancelled";
                return false;
            }

            try
            {
                if (NativeMethods.SetVCPFeature(physicalHandle, NativeMethods.VcpPowerMode, (uint)mode))
                {
                    error = string.Empty;
                    return true;
                }

                error = NativeMethods.LastErrorMessage();
                return false;
            }
            finally
            {
                _lastDdcTick = Environment.TickCount64;
            }
        }
    }

    private static bool TryGetVcpPowerMode(
        IntPtr physicalHandle,
        CancellationToken cancellationToken,
        out uint currentPowerMode,
        out string error)
    {
        lock (DdcBusLock)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                currentPowerMode = 0;
                error = "cancelled";
                return false;
            }

            WaitForDdcBusGap(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                currentPowerMode = 0;
                error = "cancelled";
                return false;
            }

            try
            {
                if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(
                        physicalHandle,
                        NativeMethods.VcpPowerMode,
                        out _,
                        out currentPowerMode,
                        out _))
                {
                    error = string.Empty;
                    return true;
                }

                currentPowerMode = 0;
                error = NativeMethods.LastErrorMessage();
                return false;
            }
            finally
            {
                _lastDdcTick = Environment.TickCount64;
            }
        }
    }

    private static void WaitForDdcBusGap(CancellationToken cancellationToken)
    {
        var lastTick = _lastDdcTick;
        if (lastTick == 0)
        {
            return;
        }

        var elapsed = Environment.TickCount64 - lastTick;
        var remaining = MonitorPowerPolicy.MinimumDdcGapMs - elapsed;
        if (remaining > 0)
        {
            SleepInterruptible((int)remaining, cancellationToken);
        }
    }

    private static bool TryResetDisplaySignal(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        var devMode = new NativeMethods.DevMode
        {
            dmSize = (ushort)sizeof(NativeMethods.DevMode)
        };

        if (!NativeMethods.EnumDisplaySettings(deviceName, NativeMethods.EnumCurrentSettings, ref devMode))
        {
            return false;
        }

        var result = NativeMethods.ChangeDisplaySettingsEx(
            deviceName,
            ref devMode,
            IntPtr.Zero,
            NativeMethods.CdsReset,
            IntPtr.Zero);

        return result == NativeMethods.DispChangeSuccessful;
    }

    private static string TryGetMonitorInterfaceId(string adapterDeviceName)
    {
        if (string.IsNullOrWhiteSpace(adapterDeviceName))
        {
            return string.Empty;
        }

        var fallback = string.Empty;
        for (uint i = 0; i < 8; i++)
        {
            var device = new NativeMethods.DisplayDevice
            {
                cb = (uint)sizeof(NativeMethods.DisplayDevice)
            };

            if (!NativeMethods.EnumDisplayDevices(adapterDeviceName, i, ref device, NativeMethods.EddGetDeviceInterfaceName))
            {
                break;
            }

            var id = NativeMethods.ReadFixedString(device.DeviceID, 128);
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            if ((device.StateFlags & NativeMethods.DisplayDeviceActive) != 0)
            {
                return id;
            }

            if (fallback.Length == 0)
            {
                fallback = id;
            }
        }

        return fallback;
    }

    private static bool TryNormalizeDisplayDeviceName(string targetText, out string deviceName)
    {
        var trimmed = targetText.Trim();
        if (trimmed.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase))
        {
            deviceName = trimmed.ToUpperInvariant();
            return true;
        }

        if (trimmed.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(trimmed["DISPLAY".Length..], out _))
        {
            deviceName = @"\\.\" + trimmed.ToUpperInvariant();
            return true;
        }

        deviceName = string.Empty;
        return false;
    }

    private static void SleepInterruptible(int milliseconds, CancellationToken cancellationToken)
    {
        if (milliseconds <= 0)
        {
            return;
        }

        if (!cancellationToken.CanBeCanceled)
        {
            Thread.Sleep(milliseconds);
            return;
        }

        cancellationToken.WaitHandle.WaitOne(milliseconds);
    }

    private static bool TrySendGlobalWake()
    {
        return SendGlobalMonitorPower(NativeMethods.MonitorPowerOn);
    }

    private static bool SendGlobalMonitorPower(int monitorPowerValue)
    {
        return NativeMethods.PostMessage(
            NativeMethods.HwndBroadcast,
            NativeMethods.WmSysCommand,
            NativeMethods.ScMonitorPower,
            monitorPowerValue);
    }

    private static IEnumerable<DisplayTarget> ResolveTargets(IEnumerable<DisplayTarget> targets, string targetText)
    {
        if (targetText.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return targets;
        }

        if (int.TryParse(targetText, out var id))
        {
            return targets.Where(target => target.Id == id);
        }

        return targets.Where(target => MatchesNamedTarget(target, targetText));
    }

    private static bool MatchesNamedTarget(DisplayTarget target, string targetText)
    {
        var trimmedTarget = targetText.Trim();
        var normalizedDeviceName = TrimDeviceName(target.DeviceName);

        return target.DeviceName.Equals(trimmedTarget, StringComparison.OrdinalIgnoreCase) ||
               normalizedDeviceName.Equals(trimmedTarget, StringComparison.OrdinalIgnoreCase) ||
               target.Description.Contains(trimmedTarget, StringComparison.OrdinalIgnoreCase);
    }

    public static string TrimDeviceName(string deviceName) =>
        deviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? deviceName[4..]
            : deviceName;

    public static int GetDisplayNumber(string deviceName)
    {
        var trimmed = TrimDeviceName(deviceName);
        const string prefix = "DISPLAY";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               int.TryParse(trimmed[prefix.Length..], out var number)
            ? number
            : int.MaxValue;
    }

    private static bool EnumerateLogicalMonitor(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeMethods.Rect lprcMonitor, IntPtr dwData)
    {
        var handle = GCHandle.FromIntPtr(dwData);
        var monitors = (List<IntPtr>)handle.Target!;
        monitors.Add(hMonitor);
        return true;
    }

    private static string TrimForColumn(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        return maxLength <= 3 ? text[..maxLength] : string.Concat(text.AsSpan(0, maxLength - 3), "...");
    }

    private sealed record TargetSpec(int Id, string DeviceName, string Description);
}
