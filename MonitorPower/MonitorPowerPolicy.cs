namespace DisplayLullaby;

internal enum MonitorPowerMode : uint
{
    On = 0x01,
    Standby = 0x02,
    Suspend = 0x03,
    PowerOff = 0x04,
    SoftOff = 0x05
}

internal enum WakeVerificationStatus
{
    ConfirmedOn,
    StillSleeping,
    ReadUnsupported
}

internal enum WakeOutcome
{
    VerifiedOn,
    SentUnverified,
    RecoveredBySignalReset,
    Failed
}

internal readonly record struct SleepAttemptResult(bool Succeeded, MonitorPowerMode SentMode);

/// <summary>
/// Platform-neutral retry, fallback, and verification policy for DDC/CI monitor power transitions.
/// </summary>
internal static class MonitorPowerPolicy
{
    public const int MinimumDdcGapMs = 60;
    public const int SleepRetryDelayMs = 100;
    public const int WakeVerifyDelayMs = 100;
    public const int WakeUnverifiedConfirmDelayMs = 200;
    public const int PostSignalResetDelayMs = 300;

    private static readonly int[] WakeBackoffDelaysMs = [200, 300, 450, 600];

    public static int WakeAttemptCount => WakeBackoffDelaysMs.Length + 1;

    public static bool IsSucceeded(WakeOutcome outcome) => outcome != WakeOutcome.Failed;

    /// <summary>
    /// Builds the ordered sleep modes to try. Retries the preferred mode first so a single transient
    /// DDC/CI bus NACK never escalates immediately to a deeper power state, and never falls back into
    /// SoftOff (0x05) unless the caller explicitly asked for SoftOff.
    /// </summary>
    public static IReadOnlyList<MonitorPowerMode> BuildSleepModeAttempts(MonitorPowerMode preferredMode)
    {
        if (preferredMode == MonitorPowerMode.On)
        {
            return [MonitorPowerMode.On];
        }

        var attempts = new List<MonitorPowerMode>(5)
        {
            preferredMode,
            preferredMode
        };

        MonitorPowerMode[] fallbacks = preferredMode switch
        {
            MonitorPowerMode.Standby => [MonitorPowerMode.Suspend, MonitorPowerMode.PowerOff],
            MonitorPowerMode.Suspend => [MonitorPowerMode.Standby, MonitorPowerMode.PowerOff],
            MonitorPowerMode.PowerOff => [MonitorPowerMode.Standby, MonitorPowerMode.Suspend],
            MonitorPowerMode.SoftOff => [MonitorPowerMode.PowerOff, MonitorPowerMode.Standby, MonitorPowerMode.Suspend],
            _ => [MonitorPowerMode.Standby, MonitorPowerMode.Suspend, MonitorPowerMode.PowerOff]
        };

        attempts.AddRange(fallbacks);
        return attempts;
    }

    public static WakeVerificationStatus ClassifyReadBackPowerMode(uint powerMode) =>
        powerMode switch
        {
            (uint)MonitorPowerMode.On => WakeVerificationStatus.ConfirmedOn,
            (uint)MonitorPowerMode.Standby or
            (uint)MonitorPowerMode.Suspend or
            (uint)MonitorPowerMode.PowerOff or
            (uint)MonitorPowerMode.SoftOff => WakeVerificationStatus.StillSleeping,
            _ => WakeVerificationStatus.ReadUnsupported
        };

    public static SleepAttemptResult ExecuteSleep(
        MonitorPowerMode preferredMode,
        Func<MonitorPowerMode, bool> trySetMode,
        Action<int> sleep,
        Func<bool>? isCancelled = null)
    {
        var attempts = BuildSleepModeAttempts(preferredMode);
        for (var i = 0; i < attempts.Count; i++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return new SleepAttemptResult(false, preferredMode);
            }

            var mode = attempts[i];
            if (trySetMode(mode))
            {
                return new SleepAttemptResult(true, mode);
            }

            if (i + 1 < attempts.Count)
            {
                sleep(SleepRetryDelayMs);
            }
        }

        return new SleepAttemptResult(false, preferredMode);
    }

    /// <summary>
    /// Attempts to wake a monitor over DDC/CI with retries, read-back confirmation, and an optional
    /// display-signal reset fallback when the monitor has stopped servicing DDC/CI in deep sleep.
    /// </summary>
    public static WakeOutcome ExecuteWake(
        Func<int, bool> trySetOn,
        Func<WakeVerificationStatus> tryVerifyOn,
        Func<bool> tryResetSignal,
        Action<int> sleep,
        Func<bool>? isCancelled = null)
    {
        for (var attempt = 0; attempt < WakeAttemptCount; attempt++)
        {
            if (isCancelled?.Invoke() == true)
            {
                return WakeOutcome.Failed;
            }

            if (trySetOn(attempt))
            {
                sleep(WakeVerifyDelayMs);
                if (isCancelled?.Invoke() == true)
                {
                    return WakeOutcome.Failed;
                }

                var verification = tryVerifyOn();
                if (verification == WakeVerificationStatus.ConfirmedOn)
                {
                    return WakeOutcome.VerifiedOn;
                }

                if (verification == WakeVerificationStatus.ReadUnsupported)
                {
                    // Some monitors support write-only VCP 0xD6 or drop the first write while their
                    // DDC controller wakes up; send one confirming write so a blind wake is reliable.
                    sleep(WakeUnverifiedConfirmDelayMs);
                    if (isCancelled?.Invoke() == true)
                    {
                        return WakeOutcome.Failed;
                    }

                    trySetOn(attempt + 1);
                    return WakeOutcome.SentUnverified;
                }
            }

            if (attempt < WakeBackoffDelaysMs.Length)
            {
                sleep(WakeBackoffDelaysMs[attempt]);
            }
        }

        if (isCancelled?.Invoke() == true)
        {
            return WakeOutcome.Failed;
        }

        if (!tryResetSignal())
        {
            return WakeOutcome.Failed;
        }

        sleep(PostSignalResetDelayMs);
        if (isCancelled?.Invoke() == true)
        {
            return WakeOutcome.Failed;
        }

        if (trySetOn(WakeAttemptCount))
        {
            sleep(WakeVerifyDelayMs);
            if (isCancelled?.Invoke() == true)
            {
                return WakeOutcome.Failed;
            }

            if (tryVerifyOn() == WakeVerificationStatus.ConfirmedOn)
            {
                return WakeOutcome.VerifiedOn;
            }
        }

        return WakeOutcome.RecoveredBySignalReset;
    }
}
