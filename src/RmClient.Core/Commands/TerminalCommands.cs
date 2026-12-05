using System;
using System.Collections.Generic;
using RmClient.Core.Events;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;

namespace RmClient.Core.Commands;

/// <summary>
/// Local demo command validator and executor.
/// Validates all preconditions atomically before mutating state and emits CommandFeedbackEvent.
/// </summary>
public sealed class TerminalCommands
{
    public const int Ammo17UnitCost = 1;
    public const int Ammo42UnitCost = 10;
    public const int MaxPurchaseAmount = 500;
    public const int MaxAmmo = 1000;
    public const int RemoteAmmoAmount = 50;
    public const int RemoteHealthAmount = 100;
    public const float RemoteEnergyAmount = 25f;
    public const float MaxChassisEnergy = 100f;
    public const int TeamReceiver = -1;

    private static readonly Dictionary<RemoteExchangeKind, int> RemoteCosts = new()
    {
        [RemoteExchangeKind.Ammo] = 100,
        [RemoteExchangeKind.Health] = 200,
        [RemoteExchangeKind.AirSupport] = 300,
        [RemoteExchangeKind.Energy] = 100,
    };

    private readonly TerminalStore _store;
    private readonly IEventBus _bus;
    private ICommandTransport? _transport;

    public bool IsLiveTransport => _transport is { IsLive: true };

    public TerminalCommands(TerminalStore store, ICommandTransport? transport = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _bus = store.Bus;
        _transport = transport;
    }

    public void SetTransport(ICommandTransport? transport)
    {
        _transport = transport;
    }

    public static int GetPurchaseCost(int amount, int caliber)
    {
        if (amount <= 0 || amount > MaxPurchaseAmount)
        {
            return -1;
        }
        return caliber switch
        {
            17 => amount * Ammo17UnitCost,
            42 => amount * Ammo42UnitCost,
            _ => -1,
        };
    }

    public static int GetRemoteCost(RemoteExchangeKind kind)
    {
        return RemoteCosts.TryGetValue(kind, out var cost) ? cost : -1;
    }

    public static int GetRemoteCost(string? kindCode)
    {
        return DomainLabels.TryParseExchangeKind(kindCode, out var kind) ? GetRemoteCost(kind) : -1;
    }

    public bool PurchaseAmmo(int amount, int caliber)
    {
        var cost = GetPurchaseCost(amount, caliber);
        if (cost < 0)
        {
            return Reject($"弹量须在 1..{MaxPurchaseAmount}，口径仅支持 17 或 42");
        }
        if (IsLiveTransport)
        {
            if (caliber == 17 && amount % 10 != 0)
            {
                return Reject("RM2027 17 mm 补弹数量必须为 10 的倍数");
            }
            return DispatchLive(_transport!.PurchaseAmmo(amount, caliber));
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return Reject("尚未选择有效机器人");
        }
        if (robot.Ammo < 0 || robot.Ammo > MaxAmmo - amount)
        {
            return Reject($"补弹将超过演示携弹上限 {MaxAmmo}");
        }
        if (_store.State.Credits < cost)
        {
            return Reject($"金币不足，需要 {cost}");
        }

        // Validate everything before mutating credits or ammo.
        _store.UpdateCredits(_store.State.Credits - cost);
        _store.UpdateRobotAmmo(_store.State.ActiveTeam, robot.Id, robot.Ammo + amount);
        _store.SetRobotMessage($"演示补弹 +{amount}");
        return Accept($"购买 {amount} 发 {caliber} mm 弹药，花费 {cost} 金币");
    }

    public bool RemoteExchange(string? kindCode)
    {
        if (!DomainLabels.TryParseExchangeKind(kindCode, out var kind))
        {
            return Reject("不支持的远程兑换类型");
        }
        return RemoteExchange(kind);
    }

    public bool RemoteExchange(RemoteExchangeKind kind)
    {
        var cost = GetRemoteCost(kind);
        if (cost < 0)
        {
            return Reject("不支持的远程兑换类型");
        }
        if (IsLiveTransport)
        {
            return DispatchLive(_transport!.RemoteExchange(kind));
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return Reject("尚未选择有效机器人");
        }

        switch (kind)
        {
            case RemoteExchangeKind.Ammo:
                if (robot.Ammo < 0 || robot.Ammo > MaxAmmo - RemoteAmmoAmount)
                {
                    return Reject("演示弹药空间不足，不能兑换");
                }
                break;
            case RemoteExchangeKind.Health:
                if (robot.MaxHealth <= 0 || robot.Health >= robot.MaxHealth)
                {
                    return Reject("演示血量已满，不能兑换");
                }
                break;
            case RemoteExchangeKind.Energy:
                if (!float.IsFinite(robot.ChassisEnergy) || robot.ChassisEnergy >= MaxChassisEnergy)
                {
                    return Reject("演示底盘能量已满或无效，不能兑换");
                }
                break;
            case RemoteExchangeKind.AirSupport:
                if (_store.State.Modules.TryGetValue("air_support", out var active) && active)
                {
                    return Reject("演示空中支援已经启用");
                }
                break;
        }

        if (_store.State.Credits < cost)
        {
            return Reject($"金币不足，需要 {cost}");
        }

        _store.UpdateCredits(_store.State.Credits - cost);
        switch (kind)
        {
            case RemoteExchangeKind.Ammo:
                _store.UpdateRobotAmmo(_store.State.ActiveTeam, robot.Id, robot.Ammo + RemoteAmmoAmount);
                break;
            case RemoteExchangeKind.Health:
                var nextHealth = Math.Min(robot.MaxHealth, robot.Health + RemoteHealthAmount);
                _store.UpdateRobotHealth(_store.State.ActiveTeam, robot.Id, nextHealth);
                break;
            case RemoteExchangeKind.Energy:
                var nextEnergy = Math.Min(MaxChassisEnergy, robot.ChassisEnergy + RemoteEnergyAmount);
                _store.UpdateRobotEnergy(_store.State.ActiveTeam, robot.Id, nextEnergy);
                break;
            case RemoteExchangeKind.AirSupport:
                _store.SetModuleStatus("air_support", true);
                break;
        }

        var kindCode = kind.ToCode();
        _store.SetRobotMessage($"演示远程兑换：{kindCode}");
        return Accept($"远程兑换 {kindCode}，花费 {cost} 金币");
    }

    public bool SubmitMapMarker(NormalizedPoint position, string? kindCode, int receiverId)
    {
        if (!position.IsFinite)
        {
            return Reject("地图坐标必须是有限数");
        }
        if (!position.IsInBounds)
        {
            return Reject("地图坐标必须在 0..1 内");
        }
        if (!DomainLabels.TryParseMarkerKind(kindCode, out var kind))
        {
            return Reject("标记类型仅支持 attack、defend、alert");
        }
        return SubmitMapMarker(position, kind, receiverId);
    }

    public bool SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId) =>
        SubmitMapMarker(position, kind, receiverId, enemyId: 0, ascii: 0);

    public bool SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, int enemyId, int ascii)
    {
        if (!position.IsFinite)
        {
            return Reject("地图坐标必须是有限数");
        }
        if (!position.IsInBounds)
        {
            return Reject("地图坐标必须在 0..1 内");
        }

        var team = _store.State.GetTeam(_store.State.ActiveTeam);
        if (receiverId != TeamReceiver && team.FindRobot(receiverId) is null)
        {
            return Reject("接收者必须是当前队机器人 ID 或 -1（演示全队）");
        }

        if (IsLiveTransport)
        {
            var result = DispatchLiveMapMarker(position, kind, receiverId, enemyId, ascii);
            if (!result.Accepted)
            {
                return Reject(result.Message);
            }
            return AcceptLive(result.Message);
        }

        var receiverLabel = receiverId == TeamReceiver ? "全队" : $"{receiverId} 号机器人";
        var kindCode = kind.ToCode();
        _store.SetRobotMessage($"演示地图标记：{kindCode}");
        _bus.Publish(new MapMarkerSubmittedEvent(position, kind, receiverId));
        return Accept($"地图标记 {kindCode}，位置 ({position.X:F2}, {position.Y:F2})，接收者 {receiverLabel}");
    }

    public bool SendTacticalMacro(
        TacticalMacroKind macro,
        NormalizedPoint position,
        int enemyId = 0,
        int receiverId = TeamReceiver,
        bool isHighSpeedSpin = false)
    {
        if (macro == TacticalMacroKind.None)
        {
            return Reject("无效战术宏类型");
        }
        if (!position.IsFinite || !position.IsInBounds)
        {
            return Reject("战术坐标必须在 0..1 内");
        }

        var team = _store.State.GetTeam(_store.State.ActiveTeam);
        if (receiverId != TeamReceiver && team.FindRobot(receiverId) is null)
        {
            return Reject("接收者必须是当前队机器人 ID 或 -1（全队）");
        }

        var markerKind = macro switch
        {
            TacticalMacroKind.FocusTarget or TacticalMacroKind.EnemyLowOrEmpty => MapMarkerKind.Attack,
            TacticalMacroKind.NeedSupport => MapMarkerKind.Defend,
            TacticalMacroKind.NeedEconomy => MapMarkerKind.Alert,
            _ => MapMarkerKind.Alert,
        };

        var now = _store.NowUnixSeconds();
        var nextClock = _store.State.TeamCoordination.LogicalClock + 1;
        var senderId = _store.State.ActiveRobotId;
        var label = TacticalMacroKinds.ToDisplayLabel(macro);
        var spinTag = isHighSpeedSpin ? " [陀螺]" : string.Empty;
        var note = enemyId > 0 ? $"{label} #{enemyId}{spinTag}" : $"{label}{spinTag}";
        var signal = new TacticalMacroSignal(
            Kind: macro,
            SenderRobotId: senderId,
            EnemyId: Math.Max(0, enemyId),
            Position: position,
            LogicalClock: nextClock,
            ExpiresAtUnixSeconds: now + 10.0,
            Note: note,
            IsHighSpeedSpin: isHighSpeedSpin);

        _store.ApplyTacticalMacro(signal, now);
        _bus.Publish(new TacticalMacroReceivedEvent(signal));

        if (IsLiveTransport)
        {
            var result = DispatchLiveMapMarker(position, markerKind, receiverId, Math.Max(0, enemyId), (int)macro);
            if (!result.Accepted)
            {
                return Reject(result.Message);
            }
            return AcceptLive($"战术宏 {note}");
        }

        _store.SetRobotMessage($"演示战术宏：{note}");
        return Accept($"战术宏 {note} ({position.X:F2}, {position.Y:F2})");
    }

    private CommandDispatchResult DispatchLiveMapMarker(
        NormalizedPoint position, MapMarkerKind kind, int receiverId, int enemyId, int ascii)
    {
        var transport = _transport!;
        return transport.SubmitMapMarker(
            position, kind, receiverId, _store.State.ActiveTeam, enemyId, ascii,
            () =>
            {
                if (ReferenceEquals(_transport, transport))
                {
                    _bus.Publish(new MapMarkerSubmittedEvent(position, kind, receiverId));
                }
            });
    }

    /// <summary>
    /// Selects a local simulated robot; does not perform real network authentication.
    /// </summary>
    public bool SelectLogin(int robotId, string? teamCode)
    {
        if (!DomainLabels.TryParseTeamSide(teamCode, out var side))
        {
            return Reject("无效队伍或机器人 ID");
        }
        return SelectLogin(robotId, side);
    }

    public bool SelectLogin(int robotId, TeamSide side)
    {
        if (IsLiveTransport)
        {
            return Reject("MQTT 实时模式下请通过设置面板应用连接切换机器人");
        }
        var team = _store.State.GetTeam(side);
        if (team.FindRobot(robotId) is null)
        {
            return Reject("无效队伍或机器人 ID");
        }
        _store.SelectRobot(robotId, side);
        _store.SetRobotMessage($"演示选择：{team.Title} {robotId} 号");
        return Accept($"选择 {team.Title} {robotId} 号机器人（并非真实登录）");
    }

    public bool TriggerDeployment()
    {
        if (IsLiveTransport)
        {
            return Reject("RM2027 协议已移除部署模式指令");
        }
        _store.SetModuleStatus("deployment", true);
        _store.SetRobotMessage("演示部署已记录");
        return Accept("部署请求已记录到本地");
    }

    public bool TriggerRune()
    {
        if (IsLiveTransport)
        {
            return DispatchLive(_transport!.TriggerRune());
        }
        _store.SetModuleStatus("rune", true);
        _store.SetRobotMessage("演示能量机关已激活");
        return Accept("模拟激活能量机关");
    }

    public bool RequestRespawn(bool paid)
    {
        if (!IsLiveTransport)
        {
            return Reject("本地演示模式不支持真实复活指令");
        }
        return DispatchLive(_transport!.RequestRespawn(paid));
    }

    public bool SendAssembly(int operation, int difficulty)
    {
        if (!IsLiveTransport)
        {
            return Reject("本地演示模式不支持装配指令");
        }
        return DispatchLive(_transport!.SendAssembly(operation, difficulty));
    }

    public bool SendPerformanceSelection(int shooter, int chassis, int sentryControl)
    {
        if (!IsLiveTransport)
        {
            return Reject("本地演示模式不支持性能体系选择指令");
        }
        return DispatchLive(_transport!.SendPerformanceSelection(shooter, chassis, sentryControl));
    }

    public bool SendSentryControl(int commandId)
    {
        if (!IsLiveTransport)
        {
            return Reject("本地演示模式不支持哨兵控制指令");
        }
        return DispatchLive(_transport!.SendSentryControl(commandId));
    }

    public bool SendDartCommand(int targetId, bool open, bool launchConfirm)
    {
        if (!IsLiveTransport)
        {
            return Reject("本地演示模式不支持飞镖指令");
        }
        return DispatchLive(_transport!.SendDartCommand(targetId, open, launchConfirm));
    }

    /// <summary>
    /// Returns transport acceptance. Automatic input streams can opt out of rejection feedback.
    /// </summary>
    public bool SendKeyboardMouse(
        int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown,
        bool reportFeedback = true)
    {
        if (!IsLiveTransport)
        {
            return reportFeedback ? Reject("本地演示模式不发送键鼠控制流") : false;
        }
        var result = _transport!.SendKeyboardMouse(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);
        if (!result.Accepted && reportFeedback)
        {
            return RejectLive(result.Message);
        }
        return result.Accepted;
    }

    /// <summary>
    /// Returns transport acceptance. Automatic frames should opt out of operator feedback and event logging.
    /// </summary>
    public bool SendCustomControl(byte[] data, bool reportFeedback = true)
    {
        if (data is null)
        {
            return reportFeedback ? Reject("自定义控制数据不能为空") : false;
        }
        if (!IsLiveTransport)
        {
            return reportFeedback ? Reject("本地演示模式不发送自定义控制数据") : false;
        }
        var result = _transport!.SendCustomControl(data);
        return reportFeedback ? DispatchLive(result) : result.Accepted;
    }

    public bool ResetDemo()
    {
        if (IsLiveTransport)
        {
            return Reject("MQTT 实时模式下不可重置本地演示");
        }
        _store.ResetDemo();
        return Accept("已重置演示数据");
    }

    private bool DispatchLive(CommandDispatchResult result)
    {
        return result.Accepted ? AcceptLive(result.Message) : RejectLive(result.Message);
    }

    private bool AcceptLive(string message)
    {
        var formatted = $"实时：{message}";
        _store.AppendSystemEvent(formatted);
        _bus.Publish(new CommandFeedbackEvent(formatted, true));
        return true;
    }

    private bool RejectLive(string message)
    {
        _bus.Publish(new CommandFeedbackEvent($"指令未发送：{message}", false));
        return false;
    }

    private bool Accept(string message)
    {
        var formatted = $"演示：{message}（未发送到网络）";
        _store.AppendSystemEvent(formatted);
        _bus.Publish(new CommandFeedbackEvent(formatted, true));
        return true;
    }

    private bool Reject(string message)
    {
        var prefix = IsLiveTransport ? "指令未发送" : "演示操作未执行";
        // Failure emits feedback only: no charges, partial state changes, or event log churn.
        _bus.Publish(new CommandFeedbackEvent($"{prefix}：{message}", false));
        return false;
    }
}
