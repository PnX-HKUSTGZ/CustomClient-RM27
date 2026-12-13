using System;
using System.Collections.Generic;
using RmClient.Core.Commands;
using RmClient.Core.State;

namespace RmClient.Transport.MultiClient;

/// <summary>
/// Central command arbiter shared by Primary and forwarded Replica commands.
/// Enforces 1.5 s idempotency deduplication on high-value discrete actions and
/// exclusive ownership / TTL lease arbitration for 75 Hz high-frequency streams.
/// </summary>
public sealed class CommandArbiter
{
    public const double DefaultIdempotencyWindowSeconds = 1.5;
    public const double DefaultCustomControlLeaseTtlSeconds = 3.0;
    public const string DuplicateCommandRejectedMessage = "指令去重：1.5s 内已提交相同操作";

    private readonly ICommandTransport _innerTransport;
    private readonly Func<double> _clockSeconds;
    private readonly double _idempotencyWindowSeconds;
    private readonly double _leaseTtlSeconds;

    private readonly object _gate = new();
    private readonly Dictionary<string, double> _recentCommands = new(StringComparer.Ordinal);
    private readonly List<string> _expiredKeysBuffer = new();

    private string _customControlOwnerId;
    private double _leaseExpiresAt;

    public string PrimaryInstanceId { get; }
    public bool IsInnerLive => _innerTransport.IsLive;

    public event Action<string>? OwnerChanged;

    public CommandArbiter(
        ICommandTransport innerTransport,
        string primaryInstanceId,
        Func<double>? clockSeconds = null,
        double idempotencyWindowSeconds = DefaultIdempotencyWindowSeconds,
        double customControlLeaseTtlSeconds = DefaultCustomControlLeaseTtlSeconds)
    {
        _innerTransport = innerTransport ?? throw new ArgumentNullException(nameof(innerTransport));
        if (string.IsNullOrWhiteSpace(primaryInstanceId))
        {
            throw new ArgumentException("Primary instance ID cannot be empty.", nameof(primaryInstanceId));
        }

        PrimaryInstanceId = primaryInstanceId;
        _clockSeconds = clockSeconds ?? (() => Environment.TickCount64 / 1000.0);
        _idempotencyWindowSeconds = idempotencyWindowSeconds > 0 ? idempotencyWindowSeconds : DefaultIdempotencyWindowSeconds;
        _leaseTtlSeconds = customControlLeaseTtlSeconds > 0 ? customControlLeaseTtlSeconds : DefaultCustomControlLeaseTtlSeconds;
        _customControlOwnerId = primaryInstanceId;
        _leaseExpiresAt = double.PositiveInfinity;
    }

    public string CustomControlOwnerId => EvaluateLeaseExpiration();

    public string EvaluateLeaseExpiration()
    {
        string? changedTo = null;
        string currentOwner;
        var now = _clockSeconds();
        lock (_gate)
        {
            if (_customControlOwnerId != PrimaryInstanceId && now >= _leaseExpiresAt)
            {
                _customControlOwnerId = PrimaryInstanceId;
                _leaseExpiresAt = double.PositiveInfinity;
                changedTo = _customControlOwnerId;
            }
            currentOwner = _customControlOwnerId;
        }

        if (changedTo is not null)
        {
            OwnerChanged?.Invoke(changedTo);
        }
        return currentOwner;
    }

    public bool AcquireCustomControlLease(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        PublishOwnerChange(ChangeCustomControlLease(instanceId, acquire: true, out _));
        return true;
    }

    public bool ReleaseCustomControlLease(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var changedTo = ChangeCustomControlLease(instanceId, acquire: false, out _);
        PublishOwnerChange(changedTo);
        return changedTo is not null;
    }

    // Relay callers commit the session and lease changes together, then publish outside their lock.
    internal string? ChangeCustomControlLease(string instanceId, bool acquire, out string owner)
    {
        var now = acquire ? _clockSeconds() : 0;
        lock (_gate)
        {
            var previous = _customControlOwnerId;
            if (acquire)
            {
                _customControlOwnerId = instanceId;
                _leaseExpiresAt = instanceId == PrimaryInstanceId ? double.PositiveInfinity : now + _leaseTtlSeconds;
            }
            else if (_customControlOwnerId == instanceId && instanceId != PrimaryInstanceId)
            {
                _customControlOwnerId = PrimaryInstanceId;
                _leaseExpiresAt = double.PositiveInfinity;
            }
            owner = _customControlOwnerId;
            return previous != owner ? owner : null;
        }
    }

    internal string ReadLeaseOwner()
    {
        lock (_gate) return _customControlOwnerId;
    }

    internal void PublishOwnerChange(string? owner)
    {
        if (owner is not null) OwnerChanged?.Invoke(owner);
    }

    public static string BuildPurchaseAmmoKey(int amount, int caliber) => $"ammo:{caliber}:{amount}";
    public static string BuildRemoteExchangeKey(RemoteExchangeKind kind) => $"exchange:{kind}";
    public static string BuildRespawnKey(bool paid) => $"respawn:{paid}";
    public static string BuildDartCommandKey(int targetId, bool open, bool launchConfirm) => $"dart:{targetId}:{open}:{launchConfirm}";

    public CommandDispatchResult PurchaseAmmo(int amount, int caliber) =>
        PurchaseAmmo(_innerTransport, amount, caliber);

    private CommandDispatchResult PurchaseAmmo(ICommandTransport transport, int amount, int caliber) =>
        ExecuteIdempotent(BuildPurchaseAmmoKey(amount, caliber), () => transport.PurchaseAmmo(amount, caliber));

    public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) =>
        RemoteExchange(_innerTransport, kind);

    private CommandDispatchResult RemoteExchange(ICommandTransport transport, RemoteExchangeKind kind) =>
        ExecuteIdempotent(BuildRemoteExchangeKey(kind), () => transport.RemoteExchange(kind));

    public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
        _innerTransport.SubmitMapMarker(position, kind, receiverId, activeTeam);

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii) =>
        _innerTransport.SubmitMapMarker(position, kind, receiverId, activeTeam, enemyId, ascii);

    public CommandDispatchResult TriggerRune() =>
        _innerTransport.TriggerRune();

    public CommandDispatchResult RequestRespawn(bool paid) =>
        RequestRespawn(_innerTransport, paid);

    private CommandDispatchResult RequestRespawn(ICommandTransport transport, bool paid) =>
        ExecuteIdempotent(BuildRespawnKey(paid), () => transport.RequestRespawn(paid));

    public CommandDispatchResult SendAssembly(int operation, int difficulty) =>
        _innerTransport.SendAssembly(operation, difficulty);

    public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) =>
        _innerTransport.SendPerformanceSelection(shooter, chassis, sentryControl);

    public CommandDispatchResult SendSentryControl(int commandId) =>
        _innerTransport.SendSentryControl(commandId);

    public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) =>
        SendDartCommand(_innerTransport, targetId, open, launchConfirm);

    private CommandDispatchResult SendDartCommand(ICommandTransport transport, int targetId, bool open, bool launchConfirm) =>
        ExecuteIdempotent(BuildDartCommandKey(targetId, open, launchConfirm), () => transport.SendDartCommand(targetId, open, launchConfirm));

    public CommandDispatchResult SendKeyboardMouse(
        string senderInstanceId,
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown) =>
        SendKeyboardMouse(_innerTransport, senderInstanceId, mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);

    private CommandDispatchResult SendKeyboardMouse(
        ICommandTransport transport,
        string senderInstanceId,
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown)
    {
        if (!string.Equals(senderInstanceId, PrimaryInstanceId, StringComparison.Ordinal))
        {
            return new CommandDispatchResult(false, "仅主端允许发送键鼠控制流");
        }
        return transport.SendKeyboardMouse(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);
    }

    public CommandDispatchResult SendCustomControl(string senderInstanceId, byte[] data) =>
        SendCustomControl(_innerTransport, senderInstanceId, data);

    private CommandDispatchResult SendCustomControl(ICommandTransport transport, string senderInstanceId, byte[] data)
    {
        var currentOwner = EvaluateLeaseExpiration();
        if (!string.Equals(senderInstanceId, currentOwner, StringComparison.Ordinal))
        {
            return new CommandDispatchResult(false, $"自定义控制权归属于实例 {currentOwner}");
        }
        return transport.SendCustomControl(data);
    }

    public CommandDispatchResult DispatchEnvelope(CommandEnvelope envelope) =>
        DispatchEnvelope(envelope, _innerTransport);

    internal CommandDispatchResult DispatchEnvelope(
        CommandEnvelope envelope, long deadlineTickMs, out RelayCommandPublication? publication)
    {
        if (_innerTransport is IRelayCommandPublisher publisher)
        {
            publication = new RelayCommandPublication(envelope.CorrelationId, deadlineTickMs);
            return DispatchEnvelope(envelope, publisher.CreateCommandTransport(publication));
        }

        publication = null;
        return DispatchEnvelope(envelope);
    }

    private CommandDispatchResult DispatchEnvelope(CommandEnvelope envelope, ICommandTransport transport)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        switch (envelope.Kind)
        {
            case RelayCommandKind.PurchaseAmmo:
                return RelayProtocol.TryDecodePurchaseAmmoPayload(envelope.Payload, out var amount, out var caliber)
                    ? PurchaseAmmo(transport, amount, caliber)
                    : new CommandDispatchResult(false, "无效的补弹指令载荷");

            case RelayCommandKind.RemoteExchange:
                return RelayProtocol.TryDecodeRemoteExchangePayload(envelope.Payload, out var exchangeKind)
                    ? RemoteExchange(transport, exchangeKind)
                    : new CommandDispatchResult(false, "无效的远程兑换载荷");

            case RelayCommandKind.SubmitMapMarker:
                return RelayProtocol.TryDecodeMapMarkerPayload(
                        envelope.Payload,
                        out var pos,
                        out var markerKind,
                        out var receiverId,
                        out var side,
                        out var enemyId,
                        out var ascii)
                    ? transport.SubmitMapMarker(pos, markerKind, receiverId, side, enemyId, ascii)
                    : new CommandDispatchResult(false, "无效的地图标点载荷");

            case RelayCommandKind.TriggerRune:
                return transport.TriggerRune();

            case RelayCommandKind.RequestRespawn:
                return RelayProtocol.TryDecodeRespawnPayload(envelope.Payload, out var paid)
                    ? RequestRespawn(transport, paid)
                    : new CommandDispatchResult(false, "无效的复活指令载荷");

            case RelayCommandKind.SendAssembly:
                return RelayProtocol.TryDecodeAssemblyPayload(envelope.Payload, out var op, out var diff)
                    ? transport.SendAssembly(op, diff)
                    : new CommandDispatchResult(false, "无效的装配指令载荷");

            case RelayCommandKind.SendPerformanceSelection:
                return RelayProtocol.TryDecodePerformanceSelectionPayload(envelope.Payload, out var shooter, out var chassis, out var sentryCtrl)
                    ? transport.SendPerformanceSelection(shooter, chassis, sentryCtrl)
                    : new CommandDispatchResult(false, "无效的性能体系载荷");

            case RelayCommandKind.SendSentryControl:
                return RelayProtocol.TryDecodeSentryControlPayload(envelope.Payload, out var cmdId)
                    ? transport.SendSentryControl(cmdId)
                    : new CommandDispatchResult(false, "无效的哨兵指令载荷");

            case RelayCommandKind.SendDartCommand:
                return RelayProtocol.TryDecodeDartCommandPayload(envelope.Payload, out var targetId, out var open, out var launchConfirm)
                    ? SendDartCommand(transport, targetId, open, launchConfirm)
                    : new CommandDispatchResult(false, "无效的飞镖指令载荷");

            case RelayCommandKind.SendKeyboardMouse:
                return RelayProtocol.TryDecodeKeyboardMousePayload(
                        envelope.Payload,
                        out var mx,
                        out var my,
                        out var mz,
                        out var left,
                        out var right,
                        out var kbd,
                        out var mid)
                    ? SendKeyboardMouse(transport, envelope.SenderInstanceId, mx, my, mz, left, right, kbd, mid)
                    : new CommandDispatchResult(false, "无效的键鼠控制载荷");

            case RelayCommandKind.SendCustomControl:
                return SendCustomControl(transport, envelope.SenderInstanceId, envelope.Payload);

            default:
                return new CommandDispatchResult(false, $"不支持的中继指令类型: {envelope.Kind}");
        }
    }

    private CommandDispatchResult ExecuteIdempotent(string key, Func<CommandDispatchResult> execute)
    {
        var now = _clockSeconds();
        lock (_gate)
        {
            PurgeExpiredLocked(now);
            if (_recentCommands.TryGetValue(key, out var lastAt) && (now - lastAt) < _idempotencyWindowSeconds)
            {
                return new CommandDispatchResult(false, DuplicateCommandRejectedMessage);
            }
            _recentCommands[key] = now;
        }

        CommandDispatchResult result;
        try
        {
            result = execute();
        }
        catch
        {
            lock (_gate)
            {
                if (_recentCommands.TryGetValue(key, out var recordedAt) && recordedAt.Equals(now))
                {
                    _recentCommands.Remove(key);
                }
            }
            throw;
        }
        if (!result.Accepted)
        {
            lock (_gate)
            {
                if (_recentCommands.TryGetValue(key, out var recordedAt) && recordedAt.Equals(now))
                {
                    _recentCommands.Remove(key);
                }
            }
        }
        return result;
    }

    private void PurgeExpiredLocked(double now)
    {
        if (_recentCommands.Count == 0)
        {
            return;
        }

        _expiredKeysBuffer.Clear();
        foreach (var pair in _recentCommands)
        {
            if ((now - pair.Value) >= _idempotencyWindowSeconds)
            {
                _expiredKeysBuffer.Add(pair.Key);
            }
        }

        foreach (var expiredKey in _expiredKeysBuffer)
        {
            _recentCommands.Remove(expiredKey);
        }
    }
}

/// <summary>
/// ICommandTransport adapter bound to a specific instance ID (used by Primary's TerminalCommands)
/// so local and forwarded Replica commands pass through the same CommandArbiter.
/// </summary>
public sealed class ArbitratedCommandTransport : ICommandTransport
{
    private readonly CommandArbiter _arbiter;
    private readonly string _localInstanceId;

    public ArbitratedCommandTransport(CommandArbiter arbiter, string localInstanceId)
    {
        _arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
        if (string.IsNullOrWhiteSpace(localInstanceId))
        {
            throw new ArgumentException("Local instance ID cannot be empty.", nameof(localInstanceId));
        }
        _localInstanceId = localInstanceId;
    }

    public bool IsLive => _arbiter.IsInnerLive;

    public CommandDispatchResult PurchaseAmmo(int amount, int caliber) =>
        _arbiter.PurchaseAmmo(amount, caliber);

    public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) =>
        _arbiter.RemoteExchange(kind);

    public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) =>
        _arbiter.SubmitMapMarker(position, kind, receiverId, activeTeam);

    public CommandDispatchResult SubmitMapMarker(
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        TeamSide activeTeam,
        int enemyId,
        int ascii) =>
        _arbiter.SubmitMapMarker(position, kind, receiverId, activeTeam, enemyId, ascii);

    public CommandDispatchResult TriggerRune() =>
        _arbiter.TriggerRune();

    public CommandDispatchResult RequestRespawn(bool paid) =>
        _arbiter.RequestRespawn(paid);

    public CommandDispatchResult SendAssembly(int operation, int difficulty) =>
        _arbiter.SendAssembly(operation, difficulty);

    public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) =>
        _arbiter.SendPerformanceSelection(shooter, chassis, sentryControl);

    public CommandDispatchResult SendSentryControl(int commandId) =>
        _arbiter.SendSentryControl(commandId);

    public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) =>
        _arbiter.SendDartCommand(targetId, open, launchConfirm);

    public CommandDispatchResult SendKeyboardMouse(
        int mouseX,
        int mouseY,
        int mouseZ,
        bool leftDown,
        bool rightDown,
        uint keyboardValue,
        bool midDown) =>
        _arbiter.SendKeyboardMouse(_localInstanceId, mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);

    public CommandDispatchResult SendCustomControl(byte[] data) =>
        _arbiter.SendCustomControl(_localInstanceId, data);
}
