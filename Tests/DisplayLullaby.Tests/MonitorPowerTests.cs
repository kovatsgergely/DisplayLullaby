using Xunit;

namespace DisplayLullaby.Tests;

public sealed class MonitorPowerPolicyTests
{
    [Fact]
    public void SleepAttemptsRetryPreferredModeBeforeFallingBackAndNeverIncludeSoftOff()
    {
        var standbyAttempts = MonitorPowerPolicy.BuildSleepModeAttempts(MonitorPowerMode.Standby);
        Assert.Equal(
            [MonitorPowerMode.Standby, MonitorPowerMode.Standby, MonitorPowerMode.Suspend, MonitorPowerMode.PowerOff],
            standbyAttempts);

        var suspendAttempts = MonitorPowerPolicy.BuildSleepModeAttempts(MonitorPowerMode.Suspend);
        Assert.Equal(
            [MonitorPowerMode.Suspend, MonitorPowerMode.Suspend, MonitorPowerMode.Standby, MonitorPowerMode.PowerOff],
            suspendAttempts);

        var powerOffAttempts = MonitorPowerPolicy.BuildSleepModeAttempts(MonitorPowerMode.PowerOff);
        Assert.Equal(
            [MonitorPowerMode.PowerOff, MonitorPowerMode.PowerOff, MonitorPowerMode.Standby, MonitorPowerMode.Suspend],
            powerOffAttempts);
    }

    [Fact]
    public void ExplicitSoftOffIsHonoredAndRetriedFirst()
    {
        var softOffAttempts = MonitorPowerPolicy.BuildSleepModeAttempts(MonitorPowerMode.SoftOff);
        Assert.Equal(
            [MonitorPowerMode.SoftOff, MonitorPowerMode.SoftOff, MonitorPowerMode.PowerOff, MonitorPowerMode.Standby, MonitorPowerMode.Suspend],
            softOffAttempts);
    }

    [Fact]
    public void ExecuteSleepRecoversFromSingleTransientFailureWithoutEscalating()
    {
        var sentModes = new List<MonitorPowerMode>();
        var sleeps = new List<int>();
        var callCount = 0;

        var result = MonitorPowerPolicy.ExecuteSleep(
            MonitorPowerMode.Standby,
            mode =>
            {
                sentModes.Add(mode);
                callCount++;
                return callCount == 2;
            },
            sleeps.Add);

        Assert.True(result.Succeeded);
        Assert.Equal(MonitorPowerMode.Standby, result.SentMode);
        Assert.Equal([MonitorPowerMode.Standby, MonitorPowerMode.Standby], sentModes);
        Assert.Equal([MonitorPowerPolicy.SleepRetryDelayMs], sleeps);
    }

    [Fact]
    public void ExecuteWakeSucceedsImmediatelyWhenReadBackConfirmsOn()
    {
        var setCalls = 0;
        var resetCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ =>
            {
                setCalls++;
                return true;
            },
            tryVerifyOn: () => WakeVerificationStatus.ConfirmedOn,
            tryResetSignal: () =>
            {
                resetCalls++;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.VerifiedOn, outcome);
        Assert.Equal(1, setCalls);
        Assert.Equal(0, resetCalls);
    }

    [Fact]
    public void ExecuteWakeRetriesWhenInitialSetFailsThenSucceeds()
    {
        var attempts = new List<int>();
        var resetCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: attempt =>
            {
                attempts.Add(attempt);
                return attempt >= 2;
            },
            tryVerifyOn: () => WakeVerificationStatus.ConfirmedOn,
            tryResetSignal: () =>
            {
                resetCalls++;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.VerifiedOn, outcome);
        Assert.Equal([0, 1, 2], attempts);
        Assert.Equal(0, resetCalls);
    }

    [Fact]
    public void ExecuteWakeRetriesWhenSetReturnsTrueButMonitorStillReportsSleeping()
    {
        var verifyCalls = 0;
        var resetCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ => true,
            tryVerifyOn: () =>
            {
                verifyCalls++;
                return verifyCalls < 3
                    ? WakeVerificationStatus.StillSleeping
                    : WakeVerificationStatus.ConfirmedOn;
            },
            tryResetSignal: () =>
            {
                resetCalls++;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.VerifiedOn, outcome);
        Assert.Equal(3, verifyCalls);
        Assert.Equal(0, resetCalls);
    }

    [Fact]
    public void ExecuteWakeSendsConfirmingWriteWhenReadBackIsUnsupportedWithoutResettingSignal()
    {
        var setCalls = 0;
        var resetCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ =>
            {
                setCalls++;
                return true;
            },
            tryVerifyOn: () => WakeVerificationStatus.ReadUnsupported,
            tryResetSignal: () =>
            {
                resetCalls++;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.SentUnverified, outcome);
        Assert.Equal(2, setCalls);
        Assert.Equal(0, resetCalls);
    }

    [Fact]
    public void ExecuteWakeFallsBackToSignalResetWhenAllDdcAttemptsFail()
    {
        var setCalls = 0;
        var resetCalls = 0;
        var signalWasReset = false;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ =>
            {
                setCalls++;
                return signalWasReset;
            },
            tryVerifyOn: () => signalWasReset
                ? WakeVerificationStatus.ConfirmedOn
                : WakeVerificationStatus.StillSleeping,
            tryResetSignal: () =>
            {
                resetCalls++;
                signalWasReset = true;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.VerifiedOn, outcome);
        Assert.Equal(MonitorPowerPolicy.WakeAttemptCount + 1, setCalls);
        Assert.Equal(1, resetCalls);
    }

    [Fact]
    public void ExecuteWakeReturnsRecoveredBySignalResetWhenResetWorksButDdcStaysSilent()
    {
        var resetCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ => false,
            tryVerifyOn: () => WakeVerificationStatus.ReadUnsupported,
            tryResetSignal: () =>
            {
                resetCalls++;
                return true;
            },
            sleep: _ => { });

        Assert.Equal(WakeOutcome.RecoveredBySignalReset, outcome);
        Assert.Equal(1, resetCalls);
    }

    [Fact]
    public void ExecuteWakeReturnsFailedWhenDdcAndSignalResetBothFail()
    {
        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ => false,
            tryVerifyOn: () => WakeVerificationStatus.ReadUnsupported,
            tryResetSignal: () => false,
            sleep: _ => { });

        Assert.Equal(WakeOutcome.Failed, outcome);
    }

    [Fact]
    public void ExecuteWakeStopsPromptlyWhenCancelled()
    {
        var cancelled = false;
        var setCalls = 0;

        var outcome = MonitorPowerPolicy.ExecuteWake(
            trySetOn: _ =>
            {
                setCalls++;
                return false;
            },
            tryVerifyOn: () => WakeVerificationStatus.ReadUnsupported,
            tryResetSignal: () => true,
            sleep: _ => cancelled = true,
            isCancelled: () => cancelled);

        Assert.Equal(WakeOutcome.Failed, outcome);
        Assert.Equal(1, setCalls);
    }

    [Theory]
    [InlineData((uint)MonitorPowerMode.On, WakeVerificationStatus.ConfirmedOn)]
    [InlineData((uint)MonitorPowerMode.Standby, WakeVerificationStatus.StillSleeping)]
    [InlineData((uint)MonitorPowerMode.Suspend, WakeVerificationStatus.StillSleeping)]
    [InlineData((uint)MonitorPowerMode.PowerOff, WakeVerificationStatus.StillSleeping)]
    [InlineData((uint)MonitorPowerMode.SoftOff, WakeVerificationStatus.StillSleeping)]
    [InlineData(0x00u, WakeVerificationStatus.ReadUnsupported)]
    [InlineData(0xFFu, WakeVerificationStatus.ReadUnsupported)]
    internal void ClassifiesReadBackPowerModesSafely(uint rawValue, WakeVerificationStatus expected) =>
        Assert.Equal(expected, MonitorPowerPolicy.ClassifyReadBackPowerMode(rawValue));
}

public sealed class TemporaryStandbyCoordinatorTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void IgnoresInputDuringGracePeriodThenWakesOnSubsequentInput()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        // Input within 1200ms grace period updates the baseline instead of waking immediately.
        var duringGrace = coordinator.Poll(T0.AddMilliseconds(500), lastInputTick: 200, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.None, duringGrace.Kind);
        Assert.True(coordinator.HasActiveStandby);

        // No new input after grace period: remains in standby.
        var stillIdle = coordinator.Poll(T0.AddSeconds(2), lastInputTick: 200, idleTime: TimeSpan.FromSeconds(1.5), temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.None, stillIdle.Kind);

        // New input after grace period: wakes target without needing post-DPMS follow-up.
        var woke = coordinator.Poll(T0.AddSeconds(3), lastInputTick: 300, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.WakeFromInput, woke.Kind);
        Assert.Equal("DISPLAY2", woke.Target);
        Assert.False(woke.ScheduleFollowUp);
        Assert.False(coordinator.HasActiveStandby);
    }

    [Fact]
    public void GlobalOffDuringTemporaryStandbyWakesMonitorFirstThenSendsGlobalOff()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var tPressF9 = T0.AddMinutes(3);
        var globalOff = coordinator.RequestGlobalOff(tPressF9, lastInputTick: 500, wakeDelaySeconds: 4);
        Assert.Equal(GlobalOffActionKind.StartHandoffWake, globalOff.Kind);
        Assert.Equal("DISPLAY2", globalOff.Target);
        Assert.False(coordinator.HasActiveStandby);
        Assert.True(coordinator.HasActiveHandoff);

        // Background wake finishes 200ms later; starts the 4s delay.
        var sendNow = coordinator.CompleteHandoffWake("DISPLAY2", WakeOutcome.VerifiedOn, tPressF9.AddMilliseconds(200), lastInputTick: 520);
        Assert.False(sendNow);

        // Accidental mouse nudge inside the 1200ms F9 grace period does not cancel handoff.
        var duringGrace = coordinator.Poll(tPressF9.AddMilliseconds(800), lastInputTick: 600, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.None, duringGrace.Kind);

        // Before 4s elapses from DelayStartedUtc: still waiting.
        var waiting = coordinator.Poll(tPressF9.AddSeconds(3.5), lastInputTick: 600, idleTime: TimeSpan.FromSeconds(2.7), temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.None, waiting.Kind);

        // After 4s delay: sends Windows global power-off.
        var ready = coordinator.Poll(tPressF9.AddSeconds(4.3), lastInputTick: 600, idleTime: TimeSpan.FromSeconds(3.5), temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.SendGlobalPowerOff, ready.Kind);
        Assert.False(coordinator.HasActiveHandoff);
        Assert.False(coordinator.NeedsPolling);
    }

    [Fact]
    public void SecondGlobalOffPressDuringHandoffSendsGlobalOffImmediatelyAndTracksUnverifiedWake()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var first = coordinator.RequestGlobalOff(T0.AddMinutes(1), lastInputTick: 200, wakeDelaySeconds: 4);
        Assert.Equal(GlobalOffActionKind.StartHandoffWake, first.Kind);

        var second = coordinator.RequestGlobalOff(T0.AddMinutes(1).AddSeconds(1), lastInputTick: 250, wakeDelaySeconds: 4);
        Assert.Equal(GlobalOffActionKind.SendGlobalPowerOffNow, second.Kind);
        Assert.False(coordinator.HasActiveHandoff);

        // When displays later come back on, DISPLAY2 is recovered automatically because its wake wasn't verified.
        coordinator.OnConsoleDisplayStateChanged(displayOn: false, T0.AddMinutes(1).AddSeconds(2));
        var recovery = coordinator.OnConsoleDisplayStateChanged(displayOn: true, T0.AddMinutes(10));
        Assert.Equal(ConsolePowerActionKind.WakeTargetNow, recovery.Kind);
        Assert.Equal("DISPLAY2", recovery.Target);
        Assert.True(coordinator.HasPendingWakeFollowUp);
    }

    [Fact]
    public void IdleDisplayOffDuringTemporaryStandbyHandsOffCleanlyInsteadOfDoubleSleeping()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var tIdle = T0.AddMinutes(10);
        var action = coordinator.OnIdleDisplayOffTriggered(tIdle, lastInputTick: 100, wakeDelaySeconds: 0);
        Assert.Equal(GlobalOffActionKind.StartHandoffWake, action.Kind);
        Assert.Equal("DISPLAY2", action.Target);

        // With 0s wake delay, completing the wake triggers immediate global power-off.
        var sendNow = coordinator.CompleteHandoffWake("DISPLAY2", WakeOutcome.VerifiedOn, tIdle.AddMilliseconds(300), lastInputTick: 100);
        Assert.True(sendNow);
        Assert.False(coordinator.HasActiveHandoff);
    }

    [Fact]
    public void UserInputDuringIdleHandoffWakeDelayCancelsGlobalPowerOff()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var tIdle = T0.AddMinutes(15);
        var startHandoff = coordinator.Poll(tIdle, lastInputTick: 100, idleTime: TimeSpan.FromMinutes(15), temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.StartIdleHandoffWake, startHandoff.Kind);

        var sendNow = coordinator.CompleteHandoffWake("DISPLAY2", WakeOutcome.VerifiedOn, tIdle.AddMilliseconds(250), lastInputTick: 100);
        Assert.False(sendNow);

        // User moves mouse 1 second into the 4-second wake delay -> cancels global power-off.
        var cancelled = coordinator.Poll(tIdle.AddSeconds(1.25), lastInputTick: 999, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.CancelHandoffDelay, cancelled.Kind);
        Assert.False(coordinator.HasActiveHandoff);
        Assert.False(coordinator.NeedsPolling);
    }

    [Fact]
    public void ConsoleDisplayTurningOffAndOnDuringStandbySchedulesDelayedFollowUpsAndStopsOnceVerified()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        // Windows idle timeout turns all console displays off.
        var offAction = coordinator.OnConsoleDisplayStateChanged(displayOn: false, T0.AddMinutes(5));
        Assert.Equal(ConsolePowerActionKind.None, offAction.Kind);

        // User returns and Windows powers console displays back on.
        var tResume = T0.AddMinutes(20);
        var onAction = coordinator.OnConsoleDisplayStateChanged(displayOn: true, tResume);
        Assert.Equal(ConsolePowerActionKind.WakeTargetNow, onAction.Kind);
        Assert.Equal("DISPLAY2", onAction.Target);
        Assert.True(onAction.ScheduleFollowUp);
        Assert.True(coordinator.HasPendingWakeFollowUp);

        // Early immediate wake fails because DisplayPort link is still retraining.
        coordinator.OnWakeFinished("DISPLAY2", WakeOutcome.Failed, scheduleFollowUpIfUnverified: false, tResume.AddMilliseconds(400));
        Assert.True(coordinator.HasPendingWakeFollowUp);

        // Follow-up #1 fires after FirstFollowUpDelay (1.5s).
        var beforeDue = coordinator.Poll(tResume.AddMilliseconds(1000), lastInputTick: 500, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.None, beforeDue.Kind);

        var followUp1 = coordinator.Poll(tResume.AddMilliseconds(1600), lastInputTick: 500, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.RunWakeFollowUp, followUp1.Kind);
        Assert.Equal("DISPLAY2", followUp1.Target);

        // Once follow-up #1 verifies the monitor is On, remaining follow-ups are cancelled.
        coordinator.OnWakeFinished("DISPLAY2", WakeOutcome.VerifiedOn, scheduleFollowUpIfUnverified: false, tResume.AddMilliseconds(1800));
        Assert.False(coordinator.HasPendingWakeFollowUp);
        Assert.False(coordinator.NeedsPolling);
    }

    [Fact]
    public void FollowUpRetriesTerminateAfterConfiguredAttemptsWithoutLoopingForever()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var tResume = T0.AddMinutes(5);
        var onAction = coordinator.OnSystemResume(tResume);
        Assert.Equal(ConsolePowerActionKind.WakeTargetNow, onAction.Kind);

        // Attempt 1
        var f1 = coordinator.Poll(tResume.AddSeconds(2), lastInputTick: 200, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.RunWakeFollowUp, f1.Kind);
        coordinator.OnWakeFinished("DISPLAY2", WakeOutcome.SentUnverified, scheduleFollowUpIfUnverified: false, tResume.AddSeconds(2.2));

        // Attempt 2 (final)
        var f2 = coordinator.Poll(tResume.AddSeconds(5), lastInputTick: 200, idleTime: TimeSpan.Zero, temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 4);
        Assert.Equal(StandbyPollActionKind.RunWakeFollowUp, f2.Kind);
        coordinator.OnWakeFinished("DISPLAY2", WakeOutcome.SentUnverified, scheduleFollowUpIfUnverified: false, tResume.AddSeconds(5.2));

        // No further follow-ups scheduled.
        Assert.False(coordinator.HasPendingWakeFollowUp);
        Assert.False(coordinator.NeedsPolling);
    }

    [Fact]
    public void FailedHandoffWakeStillProtectsOtherMonitorsAndRecoversOnDisplayWake()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY2", T0, lastInputTick: 100);

        var tIdle = T0.AddMinutes(15);
        var start = coordinator.Poll(tIdle, lastInputTick: 100, idleTime: TimeSpan.FromMinutes(15), temporaryStandbyIdleMinutes: 15, wakeDelaySeconds: 0);
        Assert.Equal(StandbyPollActionKind.StartIdleHandoffWake, start.Kind);

        // Even though DDC wake failed, handoff still allows global power-off so the primary monitor doesn't stay on.
        var sendNow = coordinator.CompleteHandoffWake("DISPLAY2", WakeOutcome.Failed, tIdle.AddSeconds(2), lastInputTick: 100);
        Assert.True(sendNow);

        // Later when console displays come back on, DisplayLullaby retries DISPLAY2 automatically.
        coordinator.OnConsoleDisplayStateChanged(displayOn: false, tIdle.AddSeconds(3));
        var recovery = coordinator.OnConsoleDisplayStateChanged(displayOn: true, tIdle.AddMinutes(30));
        Assert.Equal(ConsolePowerActionKind.WakeTargetNow, recovery.Kind);
        Assert.Equal("DISPLAY2", recovery.Target);
    }

    [Fact]
    public void ActiveStandbyMatchesConfiguredAliasEvenWhenResolvedDisplayChanges()
    {
        var coordinator = new TemporaryStandbyCoordinator();
        coordinator.BeginTemporaryStandby("DISPLAY5", T0, lastInputTick: 100, aliasTarget: "DISPLAY2");

        Assert.True(coordinator.MatchesActiveStandby("DISPLAY5"));
        Assert.True(coordinator.MatchesActiveStandby("DISPLAY2"));
        Assert.Equal("DISPLAY5", coordinator.ActiveStandbyTarget);
        Assert.False(coordinator.MatchesActiveStandby("DISPLAY1"));
    }
}

public sealed class DisplayTargetResolverTests
{
    private static readonly ConnectedDisplay AorusDisplay1 = new(
        "DISPLAY1",
        "AORUS FO32U2",
        @"\\?\DISPLAY#GBT3214#5&22cf5044&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
        IsPrimary: true);

    private static readonly ConnectedDisplay DellDisplay5 = new(
        "DISPLAY5",
        "Dell U2725QE (DP HDR)",
        @"\\?\DISPLAY#DEL4363#4&2c97a94a&0&UID12355#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
        IsPrimary: false);

    private static readonly ConnectedDisplay ThirdDisplay6 = new(
        "DISPLAY6",
        "LG UltraFine",
        @"\\?\DISPLAY#GSM5B7F#4&11111111&0&UID9999#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
        IsPrimary: false);

    [Fact]
    public void StaleDisplay2FallsBackToUnclaimedDisplay5OnHybridGpuSystem()
    {
        var resolved = DisplayTargetResolver.ResolveTargets(
            [
                new HotkeyTargetSlot("DISPLAY1", "", PreferPrimary: true),
                new HotkeyTargetSlot("DISPLAY2", "", PreferPrimary: false)
            ],
            [AorusDisplay1, DellDisplay5]);

        Assert.Equal(["DISPLAY1", "DISPLAY5"], resolved);
    }

    [Fact]
    public void StaleDisplay2DoesNotStealDisplay1WhenOnlyOneMonitorIsConnected()
    {
        var resolved = DisplayTargetResolver.ResolveTargets(
            [
                new HotkeyTargetSlot("DISPLAY1", "", PreferPrimary: true),
                new HotkeyTargetSlot("DISPLAY2", "", PreferPrimary: false)
            ],
            [AorusDisplay1]);

        Assert.Equal(["DISPLAY1", "DISPLAY2"], resolved);
    }

    [Fact]
    public void SavedMonitorIdFollowsPhysicalMonitorAcrossRenumberingWithThreeDisplays()
    {
        var renumberedThird = ThirdDisplay6 with { DeviceName = "DISPLAY3" };

        var resolved = DisplayTargetResolver.ResolveTargets(
            [
                new HotkeyTargetSlot("DISPLAY1", AorusDisplay1.MonitorId, PreferPrimary: true),
                new HotkeyTargetSlot("DISPLAY6", ThirdDisplay6.MonitorId, PreferPrimary: false)
            ],
            [AorusDisplay1, DellDisplay5, renumberedThird]);

        Assert.Equal(["DISPLAY1", "DISPLAY3"], resolved);
    }

    [Fact]
    public void NonDisplayNameTargetIsNotReassignedToAnotherMonitorWhenDisconnected()
    {
        var resolved = DisplayTargetResolver.ResolveTargets(
            [
                new HotkeyTargetSlot("DISPLAY1", "", PreferPrimary: true),
                new HotkeyTargetSlot("BenQ", "", PreferPrimary: false)
            ],
            [AorusDisplay1, DellDisplay5]);

        Assert.Equal(["DISPLAY1", "BenQ"], resolved);
    }

    [Fact]
    public void ChooseDefaultTargetsUsesDetectedHybridGpuNamesAndMonitorIds()
    {
        var defaults = DisplayTargetResolver.ChooseDefaultTargets([DellDisplay5, AorusDisplay1]);

        Assert.Equal("DISPLAY1", defaults.PrimaryTarget);
        Assert.Equal("DISPLAY5", defaults.SecondaryTarget);
        Assert.Equal(AorusDisplay1.MonitorId, defaults.PrimaryMonitorId);
        Assert.Equal(DellDisplay5.MonitorId, defaults.SecondaryMonitorId);
    }
}
