namespace DisplayLullaby;

internal enum StandbyPollActionKind
{
    None,
    WakeFromInput,
    StartIdleHandoffWake,
    SendGlobalPowerOff,
    CancelHandoffDelay,
    RunWakeFollowUp
}

internal readonly record struct StandbyPollAction(
    StandbyPollActionKind Kind,
    string Target = "",
    bool ScheduleFollowUp = false);

internal enum GlobalOffActionKind
{
    SendGlobalPowerOffNow,
    StartHandoffWake
}

internal readonly record struct GlobalOffAction(
    GlobalOffActionKind Kind,
    string Target = "");

internal enum ConsolePowerActionKind
{
    None,
    WakeTargetNow
}

internal readonly record struct ConsolePowerAction(
    ConsolePowerActionKind Kind,
    string Target = "",
    bool ScheduleFollowUp = false);

/// <summary>
/// Platform-neutral state machine for temporary DDC/CI standby, idle/global-off handoffs,
/// wake-delay cancellation on user input, and post-DPMS wake recovery.
/// </summary>
internal sealed class TemporaryStandbyCoordinator
{
    public const int InputGraceMs = 1200;
    public const int DefaultFollowUpAttempts = 2;

    public static readonly TimeSpan FirstFollowUpDelay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan SecondFollowUpDelay = TimeSpan.FromMilliseconds(2000);

    private ActiveStandby? _standby;
    private HandoffState? _handoff;
    private WakeFollowUpState? _wakeFollowUp;
    private string? _unverifiedWakeTarget;
    private bool _consoleDisplayOff;

    public string? ActiveStandbyTarget => _standby?.Target;

    public bool HasActiveStandby => _standby is not null;

    public bool HasActiveHandoff => _handoff is not null;

    public bool HasPendingWakeFollowUp => _wakeFollowUp is not null;

    public bool NeedsPolling => _standby is not null || _handoff is not null || _wakeFollowUp is not null;

    public bool MatchesActiveStandby(string target)
    {
        if (_standby is not { } standby)
        {
            return false;
        }

        return target.Equals("all", StringComparison.OrdinalIgnoreCase) ||
               standby.Target.Equals(target, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrEmpty(standby.AliasTarget) &&
                standby.AliasTarget.Equals(target, StringComparison.OrdinalIgnoreCase));
    }

    public void BeginTemporaryStandby(string target, DateTime nowUtc, uint? lastInputTick, string? aliasTarget = null)
    {
        _handoff = null;
        ClearFollowUpIfMatching(target);
        ClearUnverifiedIfMatching(target);
        var normalizedAlias = !string.IsNullOrWhiteSpace(aliasTarget) &&
                              !aliasTarget.Equals(target, StringComparison.OrdinalIgnoreCase)
            ? aliasTarget.Trim()
            : null;
        _standby = new ActiveStandby(target, normalizedAlias, nowUtc, lastInputTick ?? 0, _consoleDisplayOff);
    }

    public void ClearAll()
    {
        _standby = null;
        _handoff = null;
        _wakeFollowUp = null;
        _unverifiedWakeTarget = null;
    }

    public void OnManualSleep(string target)
    {
        if (MatchesTarget(_handoff?.Target, target))
        {
            _handoff = null;
        }

        ClearFollowUpIfMatching(target);
        ClearUnverifiedIfMatching(target);
    }

    public void OnManualWakeStarted(string target)
    {
        if (MatchesActiveStandby(target))
        {
            _standby = null;
        }

        if (MatchesTarget(_handoff?.Target, target))
        {
            _handoff = null;
        }

        ClearFollowUpIfMatching(target);
    }

    public void OnWakeFinished(string target, WakeOutcome outcome, bool scheduleFollowUpIfUnverified, DateTime nowUtc)
    {
        if (outcome == WakeOutcome.VerifiedOn)
        {
            ClearFollowUpIfMatching(target);
            ClearUnverifiedIfMatching(target);
            return;
        }

        if (outcome == WakeOutcome.Failed)
        {
            _unverifiedWakeTarget = target;
            if (scheduleFollowUpIfUnverified && !HasFollowUpFor(target))
            {
                ScheduleFollowUp(target, nowUtc, DefaultFollowUpAttempts);
            }

            return;
        }

        // SentUnverified or RecoveredBySignalReset: usually awake, but when waking right after DPMS
        // link retrain a single delayed follow-up catches monitors that ignored the early wake packet.
        ClearUnverifiedIfMatching(target);
        if (scheduleFollowUpIfUnverified && !HasFollowUpFor(target))
        {
            ScheduleFollowUp(target, nowUtc, attemptsRemaining: 1);
        }
    }

    public GlobalOffAction RequestGlobalOff(DateTime nowUtc, uint? lastInputTick, int wakeDelaySeconds)
    {
        if (_handoff is { } existingHandoff)
        {
            // A second explicit global-off press while handoff is already in progress forces immediate off.
            var handoffTarget = existingHandoff.Target;
            if (!existingHandoff.WakeVerified)
            {
                _unverifiedWakeTarget = handoffTarget;
            }

            _handoff = null;
            return new GlobalOffAction(GlobalOffActionKind.SendGlobalPowerOffNow);
        }

        if (_standby is { } standby)
        {
            _standby = null;
            ClearFollowUpIfMatching(standby.Target);
            _handoff = new HandoffState(
                standby.Target,
                TriggeredByGlobalOff: true,
                WakeDelaySeconds: Math.Max(0, wakeDelaySeconds),
                StartedUtc: nowUtc,
                LastInputTick: lastInputTick ?? 0,
                WaitingForDelay: false,
                DelayStartedUtc: DateTime.MinValue,
                WakeVerified: false);

            return new GlobalOffAction(GlobalOffActionKind.StartHandoffWake, standby.Target);
        }

        return new GlobalOffAction(GlobalOffActionKind.SendGlobalPowerOffNow);
    }

    public GlobalOffAction OnIdleDisplayOffTriggered(DateTime nowUtc, uint? lastInputTick, int wakeDelaySeconds)
    {
        if (_handoff is not null)
        {
            // Handoff is already waking the DDC monitor and will send global power-off next.
            return new GlobalOffAction(GlobalOffActionKind.StartHandoffWake, Target: string.Empty);
        }

        if (_standby is { } standby)
        {
            _standby = null;
            ClearFollowUpIfMatching(standby.Target);
            _handoff = new HandoffState(
                standby.Target,
                TriggeredByGlobalOff: false,
                WakeDelaySeconds: Math.Max(0, wakeDelaySeconds),
                StartedUtc: nowUtc,
                LastInputTick: lastInputTick ?? 0,
                WaitingForDelay: false,
                DelayStartedUtc: DateTime.MinValue,
                WakeVerified: false);

            return new GlobalOffAction(GlobalOffActionKind.StartHandoffWake, standby.Target);
        }

        return new GlobalOffAction(GlobalOffActionKind.SendGlobalPowerOffNow);
    }

    /// <summary>
    /// Called when the background DDC wake started for a handoff finishes.
    /// Returns true if global power-off should be sent immediately (0s delay),
    /// false if either cancelled by user input or waiting for the configured delay.
    /// </summary>
    public bool CompleteHandoffWake(string target, WakeOutcome outcome, DateTime nowUtc, uint? lastInputTick)
    {
        if (_handoff is not { } handoff ||
            !handoff.Target.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            handoff.WaitingForDelay)
        {
            return false;
        }

        var verified = outcome == WakeOutcome.VerifiedOn;
        if (outcome == WakeOutcome.Failed)
        {
            // Still turn off the other monitor(s) so idle power-off isn't defeated,
            // but remember this monitor needs wake recovery once displays power back on.
            _unverifiedWakeTarget = target;
        }
        else
        {
            ClearUnverifiedIfMatching(target);
        }

        if (HasCancellingInput(handoff, nowUtc, lastInputTick))
        {
            _handoff = null;
            if (outcome == WakeOutcome.Failed && !HasFollowUpFor(target))
            {
                ScheduleFollowUp(target, nowUtc, DefaultFollowUpAttempts);
            }

            return false;
        }

        if (handoff.WakeDelaySeconds <= 0)
        {
            _handoff = null;
            return true;
        }

        _handoff = handoff with
        {
            WaitingForDelay = true,
            DelayStartedUtc = nowUtc,
            LastInputTick = handoff.TriggeredByGlobalOff &&
                            (nowUtc - handoff.StartedUtc).TotalMilliseconds < InputGraceMs &&
                            lastInputTick.HasValue
                ? lastInputTick.Value
                : handoff.LastInputTick,
            WakeVerified = verified
        };

        return false;
    }

    public ConsolePowerAction OnConsoleDisplayStateChanged(bool displayOn, DateTime nowUtc)
    {
        _consoleDisplayOff = !displayOn;

        if (!displayOn)
        {
            if (_standby is { } active)
            {
                _standby = active with { ConsoleWentOffDuringStandby = true };
            }

            return new ConsolePowerAction(ConsolePowerActionKind.None);
        }

        // Console displays just powered back on (e.g., after Windows idle timeout or F9).
        if (_standby is { } standby)
        {
            _standby = null;
            ScheduleFollowUp(standby.Target, nowUtc, DefaultFollowUpAttempts);
            return new ConsolePowerAction(ConsolePowerActionKind.WakeTargetNow, standby.Target, ScheduleFollowUp: true);
        }

        if (_unverifiedWakeTarget is { } recoveryTarget)
        {
            _unverifiedWakeTarget = null;
            ScheduleFollowUp(recoveryTarget, nowUtc, DefaultFollowUpAttempts);
            return new ConsolePowerAction(ConsolePowerActionKind.WakeTargetNow, recoveryTarget, ScheduleFollowUp: true);
        }

        return new ConsolePowerAction(ConsolePowerActionKind.None);
    }

    public ConsolePowerAction OnSystemResume(DateTime nowUtc)
    {
        _consoleDisplayOff = false;

        if (_standby is { } standby)
        {
            _standby = null;
            ScheduleFollowUp(standby.Target, nowUtc, DefaultFollowUpAttempts);
            return new ConsolePowerAction(ConsolePowerActionKind.WakeTargetNow, standby.Target, ScheduleFollowUp: true);
        }

        if (_unverifiedWakeTarget is { } recoveryTarget)
        {
            _unverifiedWakeTarget = null;
            ScheduleFollowUp(recoveryTarget, nowUtc, DefaultFollowUpAttempts);
            return new ConsolePowerAction(ConsolePowerActionKind.WakeTargetNow, recoveryTarget, ScheduleFollowUp: true);
        }

        return new ConsolePowerAction(ConsolePowerActionKind.None);
    }

    public StandbyPollAction Poll(
        DateTime nowUtc,
        uint? lastInputTick,
        TimeSpan? idleTime,
        int temporaryStandbyIdleMinutes,
        int wakeDelaySeconds)
    {
        if (_handoff is { } handoff)
        {
            if (handoff.TriggeredByGlobalOff &&
                (nowUtc - handoff.StartedUtc).TotalMilliseconds < InputGraceMs)
            {
                if (lastInputTick.HasValue)
                {
                    _handoff = handoff with { LastInputTick = lastInputTick.Value };
                }
            }
            else if (HasCancellingInput(handoff, nowUtc, lastInputTick))
            {
                _handoff = null;
                return new StandbyPollAction(StandbyPollActionKind.CancelHandoffDelay, handoff.Target);
            }

            if (handoff.WaitingForDelay &&
                (nowUtc - handoff.DelayStartedUtc).TotalSeconds >= handoff.WakeDelaySeconds)
            {
                _handoff = null;
                return new StandbyPollAction(StandbyPollActionKind.SendGlobalPowerOff, handoff.Target);
            }
        }

        if (_standby is { } standby)
        {
            var elapsedSinceStart = nowUtc - standby.StartedUtc;
            if (elapsedSinceStart.TotalMilliseconds < InputGraceMs)
            {
                if (lastInputTick.HasValue)
                {
                    _standby = standby with { LastInputTick = lastInputTick.Value };
                }
            }
            else if (lastInputTick.HasValue && lastInputTick.Value != standby.LastInputTick)
            {
                _standby = null;
                var needFollowUp = standby.ConsoleWentOffDuringStandby || _consoleDisplayOff;
                if (needFollowUp)
                {
                    ScheduleFollowUp(standby.Target, nowUtc, DefaultFollowUpAttempts);
                }

                return new StandbyPollAction(
                    StandbyPollActionKind.WakeFromInput,
                    standby.Target,
                    ScheduleFollowUp: needFollowUp);
            }
            else if (temporaryStandbyIdleMinutes > 0 &&
                     idleTime.HasValue &&
                     idleTime.Value >= TimeSpan.FromMinutes(temporaryStandbyIdleMinutes))
            {
                _standby = null;
                ClearFollowUpIfMatching(standby.Target);
                _handoff = new HandoffState(
                    standby.Target,
                    TriggeredByGlobalOff: false,
                    WakeDelaySeconds: Math.Max(0, wakeDelaySeconds),
                    StartedUtc: nowUtc,
                    LastInputTick: lastInputTick ?? standby.LastInputTick,
                    WaitingForDelay: false,
                    DelayStartedUtc: DateTime.MinValue,
                    WakeVerified: false);

                return new StandbyPollAction(StandbyPollActionKind.StartIdleHandoffWake, standby.Target);
            }
        }

        if (_wakeFollowUp is { } followUp && nowUtc >= followUp.NextRunUtc)
        {
            var remaining = followUp.AttemptsRemaining - 1;
            _wakeFollowUp = remaining > 0
                ? followUp with
                {
                    AttemptsRemaining = remaining,
                    NextRunUtc = nowUtc + SecondFollowUpDelay
                }
                : null;

            return new StandbyPollAction(StandbyPollActionKind.RunWakeFollowUp, followUp.Target);
        }

        return new StandbyPollAction(StandbyPollActionKind.None);
    }

    private void ScheduleFollowUp(string target, DateTime nowUtc, int attemptsRemaining)
    {
        if (attemptsRemaining <= 0)
        {
            return;
        }

        _wakeFollowUp = new WakeFollowUpState(target, attemptsRemaining, nowUtc + FirstFollowUpDelay);
    }

    private bool HasFollowUpFor(string target) =>
        _wakeFollowUp is { } followUp &&
        followUp.Target.Equals(target, StringComparison.OrdinalIgnoreCase);

    private void ClearFollowUpIfMatching(string target)
    {
        if (_wakeFollowUp is { } followUp && MatchesTarget(followUp.Target, target))
        {
            _wakeFollowUp = null;
        }
    }

    private void ClearUnverifiedIfMatching(string target)
    {
        if (_unverifiedWakeTarget is { } unverified && MatchesTarget(unverified, target))
        {
            _unverifiedWakeTarget = null;
        }
    }

    private static bool MatchesTarget(string? candidate, string target)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        return target.Equals("all", StringComparison.OrdinalIgnoreCase) ||
               candidate.Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCancellingInput(HandoffState handoff, DateTime nowUtc, uint? lastInputTick)
    {
        if (!lastInputTick.HasValue || lastInputTick.Value == handoff.LastInputTick)
        {
            return false;
        }

        if (handoff.TriggeredByGlobalOff &&
            (nowUtc - handoff.StartedUtc).TotalMilliseconds < InputGraceMs)
        {
            return false;
        }

        return true;
    }

    private sealed record ActiveStandby(
        string Target,
        string? AliasTarget,
        DateTime StartedUtc,
        uint LastInputTick,
        bool ConsoleWentOffDuringStandby);

    private sealed record HandoffState(
        string Target,
        bool TriggeredByGlobalOff,
        int WakeDelaySeconds,
        DateTime StartedUtc,
        uint LastInputTick,
        bool WaitingForDelay,
        DateTime DelayStartedUtc,
        bool WakeVerified);

    private sealed record WakeFollowUpState(
        string Target,
        int AttemptsRemaining,
        DateTime NextRunUtc);
}
