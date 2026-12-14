using System;
using System.Collections.Generic;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Publishes automatic tactical uplink frames (focus target, invincible mask) and throttled peer aim summaries,
/// independent of UI modal/edit suppression.
/// </summary>
public sealed class TacticalUplinkPublisher : IDisposable
{
    private readonly TerminalStore _store;
    private readonly TerminalCommands _commands;
    private readonly Action<string> _showFeedback;
    private readonly Action<PeerAimSummary>? _publishLocalAim;
    private readonly List<IDisposable> _subscriptions = new();

    private AimOverlayFrame? _latestAimFrame;
    private double _latestAimReceivedUnix;
    private double _tacticalSyncTimer;
    private double _peerAimPublishTimer;
    private double _uplinkTimer;
    private TacticalUplinkPayload? _pendingTactical;
    private TacticalUplinkPayload? _lastSentTactical;
    private bool _hasAttemptedPending;
    private byte _uplinkSeq;
    private bool _disposed;

    public TacticalUplinkPublisher(
        TerminalStore store,
        TerminalCommands commands,
        Action<string> showFeedback,
        Action<PeerAimSummary>? publishLocalAim = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _showFeedback = showFeedback ?? throw new ArgumentNullException(nameof(showFeedback));
        _publishLocalAim = publishLocalAim;

        _subscriptions.Add(_store.Bus.Subscribe<AimOverlayFrameReceivedEvent>(OnAimOverlayFrameReceived));
        _subscriptions.Add(_store.Bus.Subscribe<ActiveRobotChangedEvent>(_ => ResetState()));
        _subscriptions.Add(_store.Bus.Subscribe<DemoStateResetEvent>(_ => ResetState()));
    }

    private void ResetState()
    {
        _latestAimFrame = null;
        _latestAimReceivedUnix = 0.0;
        _pendingTactical = null;
        _lastSentTactical = null;
        _hasAttemptedPending = false;
        _tacticalSyncTimer = 0.0;
        _uplinkTimer = 0.0;
    }

    public long TacticalFramesSent { get; private set; }

    public void Tick(double delta)
    {
        if (_disposed || !double.IsFinite(delta) || delta <= 0.0)
        {
            return;
        }

        _tacticalSyncTimer += delta;
        _peerAimPublishTimer += delta;
        if (_tacticalSyncTimer >= 0.2)
        {
            _tacticalSyncTimer = 0.0;
            var now = _store.NowUnixSeconds();
            _store.RefreshEnemyInvincibleMask(now);

            var tc = _store.State.TeamCoordination;
            var focus = tc.ActiveFocus;
            byte focusId = 0;
            byte focusTtlDs = 0;
            ushort tacticalFlags = 0;
            if (focus is not null && focus.ExpiresAtUnixSeconds > now)
            {
                focusId = (byte)Math.Clamp(focus.EnemyId, 0, 255);
                focusTtlDs = (byte)Math.Clamp((int)Math.Ceiling((focus.ExpiresAtUnixSeconds - now) * 10.0), 0, 255);
                if (focus.IsHighSpeedSpin)
                {
                    tacticalFlags |= 0x0001;
                }
            }
            var nextPending = new TacticalUplinkPayload(
                FocusTargetId: focusId,
                FocusPolicy: TacticalUplinkPayload.PolicyBoostPriority,
                InvincibleMask: tc.EnemyInvincibleMask,
                AimModeHint: 0,
                FocusTtlDs: focusTtlDs,
                TacticalFlags: tacticalFlags);
            if (_pendingTactical != nextPending)
            {
                _pendingTactical = nextPending;
                _hasAttemptedPending = false;
            }
        }

        FlushTacticalUplink(delta);
    }

    public void TriggerAimFocusMacro()
    {
        var now = _store.NowUnixSeconds();
        if (_latestAimFrame is null
            || _latestAimFrame.AimState == 0
            || _latestAimFrame.TargetId == 0
            || (now - _latestAimReceivedUnix) > 0.5)
        {
            _showFeedback("当前无有效自瞄锁定目标");
            return;
        }

        var enemySide = _store.State.ActiveTeam == TeamSide.Red ? TeamSide.Blue : TeamSide.Red;
        var enemyRobot = _store.State.GetTeam(enemySide).FindRobot(_latestAimFrame.TargetId);
        var activeRobot = _store.State.GetActiveRobot();
        var pos = enemyRobot is not null && enemyRobot.MapPosition.IsInBounds
            ? enemyRobot.MapPosition
            : (activeRobot is not null && activeRobot.MapPosition.IsInBounds
                ? activeRobot.MapPosition
                : new NormalizedPoint(0.5f, 0.5f));
        var isSpin = _latestAimFrame.Mpc?.IsHighSpeedSpin ?? false;
        _commands.SendTacticalMacro(TacticalMacroKind.FocusTarget, pos, _latestAimFrame.TargetId, isHighSpeedSpin: isSpin);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        _pendingTactical = null;
        _lastSentTactical = null;
    }

    private void OnAimOverlayFrameReceived(AimOverlayFrameReceivedEvent e)
    {
        var frame = e.Frame;
        if (frame.AimState == 0)
        {
            _latestAimFrame = null;
            _latestAimReceivedUnix = 0.0;
            return;
        }
        var now = _store.NowUnixSeconds();
        _latestAimFrame = frame;
        _latestAimReceivedUnix = now;

        if (_publishLocalAim is not null && _peerAimPublishTimer >= 0.15)
        {
            _peerAimPublishTimer = 0.0;
            _publishLocalAim(new PeerAimSummary(
                RobotId: _store.State.ActiveRobotId,
                LockedEnemyId: frame.TargetId,
                TargetOmegaRadS: frame.Mpc?.TargetOmegaRadPerSec ?? 0f,
                IsFiring: frame.Mpc?.CanFire ?? false,
                UpdatedUnixSeconds: now));
        }
    }

    private void FlushTacticalUplink(double deltaSeconds)
    {
        if (!_commands.IsLiveTransport || _pendingTactical is not { } tactical)
        {
            return;
        }
        _uplinkTimer += deltaSeconds;
        if ((tactical == _lastSentTactical || _hasAttemptedPending) && _uplinkTimer < 0.1)
        {
            return;
        }
        if (PnxBinCodec.TryEncodeTacticalUplink(_uplinkSeq, tactical, out var frame, out _))
        {
            _uplinkTimer = 0.0;
            _hasAttemptedPending = true;
            if (_commands.SendCustomControl(frame, reportFeedback: false))
            {
                _uplinkSeq = unchecked((byte)(_uplinkSeq + 1));
                TacticalFramesSent++;
                _lastSentTactical = tactical;
            }
        }
    }
}
