using System.Runtime.InteropServices;

namespace DisplayLullaby;

/// <summary>
/// Displays pure-black (#000000) borderless topmost Win32 overlay windows covering individual monitors.
/// Ideal for OLED displays: turns every pixel completely off with instant wake, zero DDC/CI risk, and
/// lets you keep working on another monitor without waking the blacked-out screen.
/// Must be called from the Win32 UI message-loop thread.
/// </summary>
internal sealed unsafe class BlackoutOverlayManager : IDisposable
{
    private const string WindowClassName = "DisplayLullabyBlackoutWindow";
    private const long ClickDismissGraceMs = 200;

    private static readonly NativeMethods.WndProc OverlayWindowProc = WndProc;
    private static BlackoutOverlayManager? _current;
    private static bool _classRegistered;

    private readonly Dictionary<string, OverlayEntry> _byDevice = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IntPtr, OverlayEntry> _byHwnd = new();

    public BlackoutOverlayManager()
    {
        _current = this;
    }

    public bool HasActiveOverlays => _byDevice.Count > 0;

    public bool IsBlackedOut(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || _byDevice.Count == 0)
        {
            return false;
        }

        var normalized = DisplayTargetResolver.TrimDeviceName(target.Trim());
        if (normalized.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return _byDevice.Count > 0;
        }

        if (_byDevice.ContainsKey(normalized))
        {
            return true;
        }

        return _byDevice.Values.Any(entry =>
            !string.IsNullOrEmpty(entry.AliasTarget) &&
            entry.AliasTarget.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool TryToggle(string configuredTarget, string resolvedTarget, out bool isNowBlackedOut, out string effectiveDeviceName)
    {
        var normalizedConfigured = DisplayTargetResolver.TrimDeviceName(configuredTarget.Trim());
        var normalizedResolved = DisplayTargetResolver.TrimDeviceName(resolvedTarget.Trim());

        if (normalizedResolved.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (_byDevice.Count > 0)
            {
                DismissAll();
                isNowBlackedOut = false;
                effectiveDeviceName = "all";
                return true;
            }

            var monitors = MonitorController.GetLogicalMonitorBounds();
            if (monitors.Count == 0)
            {
                isNowBlackedOut = false;
                effectiveDeviceName = "all";
                return false;
            }

            foreach (var monitor in monitors)
            {
                ShowOverlay(monitor.DeviceName, monitor.Bounds, aliasTarget: null);
            }

            isNowBlackedOut = _byDevice.Count > 0;
            effectiveDeviceName = "all";
            return isNowBlackedOut;
        }

        if (TryFindExisting(normalizedResolved, normalizedConfigured, out var existing))
        {
            DismissEntry(existing);
            isNowBlackedOut = false;
            effectiveDeviceName = existing.DeviceName;
            return true;
        }

        if (!MonitorController.TryGetMonitorBounds(normalizedResolved, out var deviceName, out var bounds))
        {
            isNowBlackedOut = false;
            effectiveDeviceName = normalizedResolved;
            return false;
        }

        if (_byDevice.TryGetValue(deviceName, out var alreadyActive))
        {
            DismissEntry(alreadyActive);
            isNowBlackedOut = false;
            effectiveDeviceName = deviceName;
            return true;
        }

        var alias = !normalizedConfigured.Equals(deviceName, StringComparison.OrdinalIgnoreCase)
            ? normalizedConfigured
            : null;
        if (!ShowOverlay(deviceName, bounds, alias))
        {
            isNowBlackedOut = false;
            effectiveDeviceName = deviceName;
            return false;
        }

        isNowBlackedOut = true;
        effectiveDeviceName = deviceName;
        return true;
    }

    public bool DismissTarget(string target)
    {
        var normalized = DisplayTargetResolver.TrimDeviceName(target.Trim());
        if (normalized.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var hadAny = _byDevice.Count > 0;
            DismissAll();
            return hadAny;
        }

        if (TryFindExisting(normalized, normalized, out var entry))
        {
            DismissEntry(entry);
            return true;
        }

        return false;
    }

    public void DismissAll()
    {
        if (_byDevice.Count == 0)
        {
            return;
        }

        var entries = _byDevice.Values.ToArray();
        foreach (var entry in entries)
        {
            DismissEntry(entry);
        }
    }

    public void RefreshBounds()
    {
        if (_byDevice.Count == 0)
        {
            return;
        }

        var liveMonitors = MonitorController.GetLogicalMonitorBounds()
            .ToDictionary(static m => m.DeviceName, static m => m.Bounds, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _byDevice.Values.ToArray())
        {
            if (!liveMonitors.TryGetValue(entry.DeviceName, out var bounds))
            {
                DismissEntry(entry);
                continue;
            }

            NativeMethods.SetWindowPos(
                entry.Hwnd,
                NativeMethods.HwndTopMost,
                bounds.Left,
                bounds.Top,
                bounds.Width,
                bounds.Height,
                NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
        }
    }

    public void Dispose()
    {
        DismissAll();
        if (ReferenceEquals(_current, this))
        {
            _current = null;
        }
    }

    private bool TryFindExisting(string primaryKey, string aliasKey, out OverlayEntry entry)
    {
        if (_byDevice.TryGetValue(primaryKey, out entry!))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(aliasKey) && _byDevice.TryGetValue(aliasKey, out entry!))
        {
            return true;
        }

        foreach (var candidate in _byDevice.Values)
        {
            if (!string.IsNullOrEmpty(candidate.AliasTarget) &&
                (candidate.AliasTarget.Equals(primaryKey, StringComparison.OrdinalIgnoreCase) ||
                 candidate.AliasTarget.Equals(aliasKey, StringComparison.OrdinalIgnoreCase)))
            {
                entry = candidate;
                return true;
            }
        }

        entry = null!;
        return false;
    }

    private bool ShowOverlay(string deviceName, NativeMethods.Rect bounds, string? aliasTarget)
    {
        EnsureWindowClassRegistered();

        var instance = NativeMethods.GetModuleHandle(null);
        var hwnd = NativeMethods.CreateWindowEx(
            NativeMethods.WsExTopMost | NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
            WindowClassName,
            string.Empty,
            NativeMethods.WsPopup | NativeMethods.WsVisible,
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var entry = new OverlayEntry(deviceName, aliasTarget, hwnd, Environment.TickCount64);
        _byDevice[deviceName] = entry;
        _byHwnd[hwnd] = entry;

        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HwndTopMost,
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);

        return true;
    }

    private void DismissEntry(OverlayEntry entry)
    {
        _byDevice.Remove(entry.DeviceName);
        _byHwnd.Remove(entry.Hwnd);

        if (entry.Hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(entry.Hwnd);
        }
    }

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered)
        {
            return;
        }

        var instance = NativeMethods.GetModuleHandle(null);
        var windowClass = new NativeMethods.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WndClassEx>(),
            lpfnWndProc = OverlayWindowProc,
            hInstance = instance,
            hbrBackground = NativeMethods.GetStockObject(NativeMethods.BlackBrush),
            lpszClassName = WindowClassName
        };

        var atom = NativeMethods.RegisterClassEx(ref windowClass);
        if (atom == 0)
        {
            throw new InvalidOperationException($"Could not register blackout overlay class: {NativeMethods.LastErrorMessage()}");
        }

        _classRegistered = true;
    }

    private nint HandleOverlayMessage(IntPtr hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case NativeMethods.WmEraseBkgnd:
                if (NativeMethods.GetClientRect(hwnd, out var eraseRect))
                {
                    NativeMethods.FillRect((IntPtr)wParam, ref eraseRect, NativeMethods.GetStockObject(NativeMethods.BlackBrush));
                }

                return 1;

            case NativeMethods.WmPaint:
                var hdc = NativeMethods.BeginPaint(hwnd, out var paint);
                if (hdc != IntPtr.Zero)
                {
                    NativeMethods.FillRect(hdc, ref paint.rcPaint, NativeMethods.GetStockObject(NativeMethods.BlackBrush));
                    NativeMethods.EndPaint(hwnd, ref paint);
                }

                return 0;

            case NativeMethods.WmSetCursor:
                // Keep the cursor invisible on the blacked-out OLED so no stray white arrow lights pixels.
                NativeMethods.SetCursor(IntPtr.Zero);
                return 1;

            case NativeMethods.WmMouseActivate:
                return NativeMethods.MaNoActivate;

            case NativeMethods.WmLButtonDown:
            case NativeMethods.WmRButtonDown:
            case NativeMethods.WmMButtonDown:
                if (_byHwnd.TryGetValue(hwnd, out var clickedEntry) &&
                    Environment.TickCount64 - clickedEntry.OpenedTick >= ClickDismissGraceMs)
                {
                    DismissEntry(clickedEntry);
                }

                return 0;

            case NativeMethods.WmKeyDown:
                if ((int)wParam == NativeMethods.VkEscape && _byHwnd.TryGetValue(hwnd, out var keyEntry))
                {
                    DismissEntry(keyEntry);
                }

                return 0;

            case NativeMethods.WmDestroy:
                if (_byHwnd.Remove(hwnd, out var destroyedEntry))
                {
                    _byDevice.Remove(destroyedEntry.DeviceName);
                }

                return 0;

            default:
                return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    private static nint WndProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam)
    {
        return _current?.HandleOverlayMessage(hwnd, msg, wParam, lParam)
               ?? NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private sealed record OverlayEntry(string DeviceName, string? AliasTarget, IntPtr Hwnd, long OpenedTick);
}
