using System;
using System.Collections.Generic;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.Transport.Demo;

/// <summary>
/// Deterministic local clock and robot telemetry source without UI or network dependencies.
/// Publishes single-purpose domain events through TerminalStore.
/// </summary>
public sealed class DemoTelemetrySource : ITelemetrySource
{
    private const int DemoRespawnInvincibleSeconds = 10;

    private readonly TerminalStore _store;
    private readonly Dictionary<(TeamSide Side, int RobotId), int> _invincibleRemainingSeconds = new();
    private double _accumulatedSeconds;
    private byte _demoCustomSeq;

    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }

    public DemoTelemetrySource(TerminalStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>
    /// Publishes the initial clock state immediately; countdown ticks on each elapsed whole second.
    /// </summary>
    public void Start()
    {
        if (IsRunning)
        {
            return;
        }
        _accumulatedSeconds = 0.0;
        IsRunning = _store.State.RemainingSeconds > 0;
        _store.Bus.Publish(new MatchClockUpdatedEvent(_store.State.RoundIndex, _store.State.RemainingSeconds));
    }

    public void Stop()
    {
        IsRunning = false;
        _accumulatedSeconds = 0.0;
        _invincibleRemainingSeconds.Clear();
    }

    public void SetPaused(bool paused)
    {
        IsPaused = paused;
    }

    public void Tick(double deltaSeconds)
    {
        if (!IsRunning || IsPaused || !double.IsFinite(deltaSeconds) || deltaSeconds <= 0.0)
        {
            return;
        }

        _accumulatedSeconds += deltaSeconds;
        // Catch up whole seconds deterministically without frame-rate dependence.
        while (IsRunning && _accumulatedSeconds >= 1.0)
        {
            _accumulatedSeconds -= 1.0;
            AdvanceOneSecond();
        }
    }

    private void AdvanceOneSecond()
    {
        var state = _store.State;
        if (state.RemainingSeconds <= 0)
        {
            Stop();
            return;
        }

        var nextSeconds = state.RemainingSeconds - 1;
        _store.UpdateClock(nextSeconds);

        var elapsed = Math.Max(0, DemoScenario.DurationSeconds - nextSeconds);
        UpdateTeamTelemetry(state.Red, elapsed);
        UpdateTeamTelemetry(state.Blue, elapsed);
        UpdateDemoCombatAndBuffs(state, elapsed);
        UpdateDemoInvincibility(state.Red);
        UpdateDemoInvincibility(state.Blue);
        PublishDemoCustomBlock(state.ActiveRobotId, elapsed);

        // Never move map markers, spend credits, consume purchased ammo, or fake video.
        if (nextSeconds == 0)
        {
            _store.AppendSystemEvent("比赛倒计时结束。");
            Stop();
        }
    }

    private void UpdateDemoCombatAndBuffs(MatchState state, int elapsed)
    {
        var combatPhase = elapsed % 20;
        var isOutOfCombat = combatPhase >= 10;
        var countdown = isOutOfCombat ? 0 : 10 - combatPhase;
        _store.UpdateRobotCombatState(isOutOfCombat, countdown, canRemoteHeal: isOutOfCombat, canRemoteAmmo: isOutOfCombat);

        var defenseLeft = 30 - (elapsed % 30);
        _store.UpdateRobotBuff(state.ActiveTeam, state.ActiveRobotId, buffType: 2, buffLevel: 25, maxTimeSeconds: 30, leftTimeSeconds: defenseLeft);
    }

    private void UpdateDemoInvincibility(TeamState team)
    {
        foreach (var robot in team.Robots)
        {
            var key = (team.Side, robot.Id);
            if (!robot.IsInvincible)
            {
                _invincibleRemainingSeconds.Remove(key);
                continue;
            }

            if (!_invincibleRemainingSeconds.TryGetValue(key, out var remaining))
            {
                remaining = DemoRespawnInvincibleSeconds;
            }

            remaining--;
            if (remaining <= 0)
            {
                _invincibleRemainingSeconds.Remove(key);
                _store.UpdateRobotInvincibility(team.Side, robot.Id, isInvincible: false, aliveState: robot.AliveState);
            }
            else
            {
                _invincibleRemainingSeconds[key] = remaining;
            }
        }
    }

    private void UpdateTeamTelemetry(TeamState team, int elapsed)
    {
        foreach (var robot in team.Robots)
        {
            if (!robot.Online)
            {
                continue;
            }
            var heatPulse = elapsed % 8 == 0 ? 6.0f : 0.0f;
            var nextHeat = Math.Clamp(robot.Heat - 2.5f + heatPulse, 0.0f, robot.HeatLimit);
            var nextPower = Math.Min(robot.PowerLimit, 48.0f + ((elapsed + robot.Id * 3) % 12));
            _store.UpdateRobotHeatAndPower(team.Side, robot.Id, nextHeat, nextPower);
        }
    }

    private void PublishDemoCustomBlock(int activeRobotId, int elapsed)
    {
        var capPct = (byte)(65 + ((elapsed * 7) % 35));
        var capMv = (ushort)(21000 + capPct * 35);
        var yawCdeg = (short)(Math.Sin(elapsed * 0.45) * 4500);
        var pitchCdeg = (short)(Math.Cos(elapsed * 0.35) * 1800);
        var chassisMode = (byte)((elapsed / 4 % 2) + 1);
        var common = new CommonVehicleExtension(
            CapVoltageMv: capMv,
            CapEnergyPct: capPct,
            ChassisMode: chassisMode,
            ChassisRelYawCdeg: yawCdeg,
            GimbalPitchCdeg: pitchCdeg,
            StatusBits: 0x01u);

        var cx = (ushort)Math.Clamp(5000 + (int)(Math.Sin(elapsed * 0.6) * 650), 1200, 8800);
        var cy = (ushort)Math.Clamp(5000 + (int)(Math.Cos(elapsed * 0.5) * 400), 1500, 8500);
        var predX = (ushort)Math.Clamp(cx + (int)(Math.Cos(elapsed * 0.6) * 260), 1000, 9000);
        var predY = (ushort)Math.Clamp(cy - (int)(Math.Sin(elapsed * 0.5) * 160), 1200, 8800);
        var omegaCradS = (short)(350 + (elapsed % 6) * 110);
        var isHighSpeed = (elapsed % 8) >= 4;
        var fireFlags = (byte)(0x01 | (elapsed % 3 != 0 ? 0x02 : 0) | (isHighSpeed ? 0x04 : 0));
        var mpc = new AimMpcTelemetry(
            PredXNorm: predX,
            PredYNorm: predY,
            TargetOmegaCradS: omegaCradS,
            TrackerMeta: (byte)((1 << 4) | 2),
            FireFlags: fireFlags);
        var aim = new AimOverlayFrame(
            AimState: (byte)(elapsed % 5 == 0 ? 1 : 2),
            TargetId: (byte)(activeRobotId == 7 ? 3 : 4),
            BoxCxNorm: cx,
            BoxCyNorm: cy,
            BoxWNorm: 28,
            BoxHNorm: 36,
            DistanceCm: (ushort)(320 + (elapsed % 7) * 45),
            Sequence: _demoCustomSeq,
            ReceivedUnixSeconds: 0.0,
            Mpc: mpc);

        byte schemaId;
        HeavyCustomTelemetry? heavy = null;
        InfantryCustomTelemetry? infantry = null;
        SentryCustomTelemetry? sentry = null;
        DartCustomTelemetry? dart = null;

        switch (activeRobotId)
        {
            case 1:
                schemaId = PnxBinCodec.SchemaHeavy;
                heavy = new HeavyCustomTelemetry(
                    LobPitchCdeg: (short)(2450 + (elapsed % 8) * 120),
                    FricLeftRpm: (ushort)(4850 + (elapsed % 5) * 40),
                    FricRightRpm: (ushort)(4860 + (elapsed % 5) * 40),
                    FeederJammed: elapsed % 15 == 14,
                    ZoomLevel: (byte)((elapsed % 3) + 1),
                    BallisticOffsetX: (short)((elapsed % 5) - 2),
                    BallisticOffsetY: (short)((elapsed % 7) - 3));
                break;
            case 3 or 4 or 5:
                schemaId = PnxBinCodec.SchemaInfantry;
                infantry = new InfantryCustomTelemetry(
                    SpinRpm: (short)(chassisMode == 2 ? 320 + (elapsed % 6) * 20 : 0),
                    RuneConfidence: (byte)(72 + (elapsed * 3) % 27),
                    ShootFreqHz: (byte)(14 + (elapsed % 6)),
                    BoosterTempC: (byte)(42 + (elapsed % 12)));
                break;
            case 7:
                schemaId = PnxBinCodec.SchemaSentry;
                sentry = new SentryCustomTelemetry(
                    NavState: (byte)((elapsed % 3) + 1),
                    NavTargetXCm: (ushort)(1200 + (elapsed % 6) * 150),
                    NavTargetYCm: (ushort)(720 + (elapsed % 4) * 90),
                    SubGimbalLocked: elapsed % 2 == 0,
                    DecisionCode: (ushort)(101 + (elapsed % 4)));
                break;
            case 8:
                schemaId = PnxBinCodec.SchemaDart;
                dart = new DartCustomTelemetry(
                    TensionPosMm: (ushort)(180 + (elapsed % 8) * 15),
                    DartRemaining: (byte)(4 - (elapsed % 4)),
                    GuideOffsetPx: (short)((elapsed % 7) - 3),
                    GateState: (byte)((elapsed % 3) + 1));
                break;
            default:
                schemaId = PnxBinCodec.SchemaCommon;
                break;
        }

        if (PnxBinCodec.TryEncodeDownlink(
                schemaId,
                _demoCustomSeq,
                common,
                aim,
                heavy,
                infantry,
                sentry,
                dart,
                out var demoFrame,
                out _))
        {
            _demoCustomSeq = unchecked((byte)(_demoCustomSeq + 1));
            _store.Bus.Publish(new CustomByteBlockReceivedEvent(demoFrame));
        }
    }
}
