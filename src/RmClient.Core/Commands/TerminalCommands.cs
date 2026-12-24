using System;
using System.Collections.Generic;
using RmClient.Core.Events;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Tactical;
using RmClient.Core.State;

namespace RmClient.Core.Commands;

/// <summary>
/// Command validator and router across Demo, Live MQTT, and Multi-Client Replica modes.
/// Validates all preconditions before mutating state and emits CommandFeedbackEvent.
/// </summary>
public sealed class TerminalCommands
{
    public const int Ammo17UnitCost = 1;
    public const int Ammo42UnitCost = 10;
    public const int MaxPurchaseAmount = 500;
    public const int MaxAmmo = 1000;
    public const int RemoteAmmoAmount = 50;
    public const int RemoteHealthAmount = 100;
    public const int TeamReceiver = -1;
    public const int TeamReceiverExcludeSentry = -2;
    public const int MaxCustomControlBytes = 60;

    private static readonly Dictionary<RemoteExchangeKind, int> RemoteCosts = new()
    {
        [RemoteExchangeKind.Ammo] = 100,
        [RemoteExchangeKind.Health] = 200,
    };

    private readonly TerminalStore _store;
    private readonly IEventBus _bus;
    private volatile ICommandTransport? _transport;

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

    public bool PurchaseAmmo(int amount, int caliber)
    {
        var cost = GetPurchaseCost(amount, caliber);
        if (cost < 0)
        {
            return Reject($"弹量须在 1..{MaxPurchaseAmount}，口径仅支持 17 或 42");
        }
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            if (caliber == 17 && amount % 10 != 0)
            {
                return Reject("RM2027 17 mm 补弹数量必须为 10 的倍数");
            }
            return DispatchLive(transport.PurchaseAmmo(amount, caliber));
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return Reject("尚未选择有效机器人");
        }
        if (robot.Ammo < 0 || robot.Ammo > MaxAmmo - amount)
        {
            return Reject($"补弹将超过携弹上限 {MaxAmmo}");
        }
        if (_store.State.Credits < cost)
        {
            return Reject($"金币不足，需要 {cost}");
        }

        // Validate everything before mutating credits or ammo.
        _store.UpdateCredits(_store.State.Credits - cost);
        _store.UpdateRobotAmmo(_store.State.ActiveTeam, robot.Id, robot.Ammo + amount);
        _store.SetRobotMessage($"补弹 +{amount}");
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
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            if (kind == RemoteExchangeKind.Ammo && !_store.State.CanRemoteAmmo)
            {
                return Reject("当前不可远程补弹（裁判系统未允许或条件未就绪）");
            }
            if (kind == RemoteExchangeKind.Health && !_store.State.CanRemoteHeal)
            {
                return Reject("当前不可远程回血（裁判系统未允许或条件未就绪）");
            }
            return DispatchLive(transport.RemoteExchange(kind));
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
                    return Reject("弹药空间不足，不能兑换");
                }
                break;
            case RemoteExchangeKind.Health:
                if (robot.Health <= 0 || _store.State.IsPendingRespawn)
                {
                    return Reject("当前机器人已阵亡或待复活，无法远程回血");
                }
                if (robot.MaxHealth <= 0 || robot.Health >= robot.MaxHealth)
                {
                    return Reject("血量已满，不能兑换");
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
        }

        var kindCode = kind.ToCode();
        _store.SetRobotMessage($"远程兑换：{kindCode}");
        return Accept($"远程兑换 {kindCode}，花费 {cost} 金币");
    }

    public bool SubmitMapMarker(NormalizedPoint position, string? kindCode, int receiverId)
    {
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
        if (!Enum.IsDefined(typeof(MapMarkerKind), kind))
        {
            return Reject("无效的地图标记类型");
        }
        if (!position.IsFinite)
        {
            return Reject("地图坐标必须是有限数");
        }
        if (!position.IsInBounds)
        {
            return Reject("地图坐标必须在 0..1 内");
        }

        var team = _store.State.GetTeam(_store.State.ActiveTeam);
        if (receiverId is not (TeamReceiver or TeamReceiverExcludeSentry) && team.FindRobot(receiverId) is null)
        {
            return Reject("接收者必须是当前队机器人 ID、-2（全队不含哨兵）或 -1（全队含哨兵）");
        }

        var safeEnemyId = Math.Clamp(enemyId, 0, 255);
        var safeAscii = Math.Clamp(ascii, 0, 255);

        var transport = _transport;
        if (transport is { IsLive: true })
        {
            var result = DispatchLiveMapMarker(transport, position, kind, receiverId, safeEnemyId, safeAscii);
            if (!result.Accepted)
            {
                return RejectLive(result.Message);
            }
            return AcceptLive(result.Message);
        }

        var receiverLabel = FormatMapReceiverLabel(receiverId);
        var kindCode = kind.ToCode();
        _store.SetRobotMessage($"地图标记：{kindCode}");
        _bus.Publish(new MapMarkerSubmittedEvent(position, kind, receiverId, safeEnemyId, safeAscii));
        return Accept($"地图标记 {kindCode}，位置 ({position.X:F2}, {position.Y:F2})，接收者 {receiverLabel}");
    }

    public bool SendTacticalMacro(
        TacticalMacroKind macro,
        NormalizedPoint position,
        int enemyId = 0,
        int receiverId = TeamReceiverExcludeSentry,
        bool isHighSpeedSpin = false)
    {
        if (macro == TacticalMacroKind.None || !Enum.IsDefined(typeof(TacticalMacroKind), macro))
        {
            return Reject("无效战术宏类型");
        }
        if (!position.IsFinite || !position.IsInBounds)
        {
            return Reject("战术坐标必须在 0..1 内");
        }

        var team = _store.State.GetTeam(_store.State.ActiveTeam);
        if (receiverId is not (TeamReceiver or TeamReceiverExcludeSentry) && team.FindRobot(receiverId) is null)
        {
            return Reject("接收者必须是当前队机器人 ID、-2（全队不含哨兵）或 -1（全队含哨兵）");
        }

        var markerKind = macro switch
        {
            TacticalMacroKind.FocusTarget or TacticalMacroKind.EnemyLowOrEmpty => MapMarkerKind.Attack,
            TacticalMacroKind.NeedSupport => MapMarkerKind.Defend,
            TacticalMacroKind.NeedEconomy => MapMarkerKind.Alert,
            _ => MapMarkerKind.Alert,
        };

        var clampedEnemyId = Math.Clamp(enemyId, 0, 255);
        var senderId = _store.State.ActiveRobotId;
        var label = TacticalMacroKinds.ToDisplayLabel(macro);
        var spinTag = isHighSpeedSpin ? " [陀螺]" : string.Empty;
        var note = clampedEnemyId > 0 ? $"{label} #{clampedEnemyId}{spinTag}" : $"{label}{spinTag}";

        void ApplyAcceptedMacro()
        {
            var now = _store.NowUnixSeconds();
            var signal = new TacticalMacroSignal(
                Kind: macro,
                SenderRobotId: senderId,
                EnemyId: clampedEnemyId,
                Position: position,
                LogicalClock: _store.State.TeamCoordination.LogicalClock + 1,
                ExpiresAtUnixSeconds: now + 10.0,
                Note: note,
                IsHighSpeedSpin: isHighSpeedSpin);
            _store.ApplyTacticalMacro(signal, now);
            _bus.Publish(new TacticalMacroReceivedEvent(signal, IsLocalOrigin: true));
        }

        var transport = _transport;
        if (transport is { IsLive: true })
        {
            var result = DispatchLiveMapMarker(
                transport,
                position,
                markerKind,
                receiverId,
                clampedEnemyId,
                (int)macro,
                extraOnAccepted: ApplyAcceptedMacro);
            if (!result.Accepted)
            {
                return RejectLive(result.Message);
            }
            return AcceptLive(string.IsNullOrWhiteSpace(result.Message) ? $"战术宏 {note}" : result.Message);
        }

        ApplyAcceptedMacro();
        _bus.Publish(new MapMarkerSubmittedEvent(position, markerKind, receiverId, clampedEnemyId, (int)macro));
        _store.SetRobotMessage($"战术宏：{note}");
        return Accept($"战术宏 {note} ({position.X:F2}, {position.Y:F2})");
    }

    private CommandDispatchResult DispatchLiveMapMarker(
        ICommandTransport transport,
        NormalizedPoint position,
        MapMarkerKind kind,
        int receiverId,
        int enemyId,
        int ascii,
        Action? extraOnAccepted = null)
    {
        var expectedState = _store.State;
        var expectedTeam = expectedState.ActiveTeam;
        var expectedRobot = expectedState.ActiveRobotId;
        return transport.SubmitMapMarker(
            position, kind, receiverId, expectedTeam, enemyId, ascii,
            () =>
            {
                if (ReferenceEquals(_transport, transport)
                    && ReferenceEquals(_store.State, expectedState)
                    && _store.State.ActiveTeam == expectedTeam
                    && _store.State.ActiveRobotId == expectedRobot)
                {
                    extraOnAccepted?.Invoke();
                    _bus.Publish(new MapMarkerSubmittedEvent(position, kind, receiverId, enemyId, ascii));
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
        _store.SetRobotMessage($"已切换至 {team.Title} {robotId} 号");
        return Accept($"已选择 {team.Title} {robotId} 号机器人");
    }

    public bool TriggerRune()
    {
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            return DispatchLive(transport.TriggerRune());
        }
        _store.SetModuleStatus("rune", true);
        _store.SetRobotMessage("能量机关已激活");
        return Accept("已激活能量机关");
    }

    public bool RequestRespawn(bool paid)
    {
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            if (paid && !_store.State.CanPayRespawn)
            {
                return Reject("当前不可金币立即复活（裁判系统未允许或条件未就绪）");
            }
            if (!paid && !_store.State.CanFreeRespawn)
            {
                return Reject("当前不可免费复活（复活进度未完成或条件未就绪）");
            }
            return DispatchLive(transport.RequestRespawn(paid));
        }
        var robot = _store.State.GetActiveRobot();
        if (robot is null)
        {
            return Reject("尚未选择有效机器人");
        }
        if (robot.MaxHealth <= 0)
        {
            return Reject("机器人最大血量无效，无法复活");
        }
        if (robot.Health > 0 && !_store.State.IsPendingRespawn)
        {
            return Reject("当前机器人存活，无需复活");
        }
        if (_store.State.IsPendingRespawn)
        {
            if (paid && !_store.State.CanPayRespawn)
            {
                return Reject("当前不可金币复活");
            }
            if (!paid && !_store.State.CanFreeRespawn)
            {
                return Reject("当前不可免费复活");
            }
        }
        var cost = paid ? Math.Max(0, _store.State.RespawnGoldCost) : 0;
        if (paid && _store.State.Credits < cost)
        {
            return Reject($"金币不足，需要 {cost}");
        }
        if (paid && cost > 0)
        {
            _store.UpdateCredits(_store.State.Credits - cost);
        }
        _store.UpdateRobotHealth(_store.State.ActiveTeam, robot.Id, robot.MaxHealth, robot.MaxHealth, online: true);
        _store.UpdateRobotInvincibility(_store.State.ActiveTeam, robot.Id, isInvincible: true, aliveState: 1);
        _store.UpdateRobotRespawnStatus(false, 0, 0, false, 0, false);
        _store.SetRobotMessage(paid ? $"金币复活（-{cost} 金币）" : "免费复活");
        return Accept(paid ? $"金币立即复活（消耗 {cost} 金币）" : "免费复活");
    }

    public bool SendAssembly(int operation, int difficulty)
    {
        var localId = NormalizeLocalRobotId(_store.State.ActiveRobotId);
        if (localId != 1)
        {
            return Reject("仅 1 号重装机器人支持装配能量单元指令");
        }
        if (operation < 0 || operation > 2)
        {
            return Reject("装配操作码必须在 0..2");
        }
        if (difficulty < 1 || difficulty > 4)
        {
            return Reject("装配难度必须在 1..4");
        }
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            return DispatchLive(transport.SendAssembly(operation, difficulty));
        }
        var (basicState, putIn, move, rotate, remainAll, remainStep) = operation switch
        {
            0 => (3, 0, 0, 0, difficulty == 4 ? 45 : 30, 10),
            1 => (2, 1, difficulty >= 2 ? 1 : 0, difficulty >= 3 ? 1 : 0, difficulty == 4 ? 45 : 0, difficulty == 4 ? 5 : 0),
            _ => (1, 0, 0, 0, 0, 0),
        };
        var opLabel = operation switch
        {
            0 => "开始装配",
            1 => "确认装配",
            _ => "退出装配",
        };
        _store.UpdateTechCoreMotion(4, basicState, putIn, move, rotate, 0, remainAll, remainStep);
        _store.SetRobotMessage($"装配指令：{opLabel} · 难度 {difficulty}");
        return Accept($"重装{opLabel}（难度 {difficulty} 级）");
    }

    public bool SendPerformanceSelection(int shooter, int chassis, int sentryControl)
    {
        if (shooter is < 0 or > 2 || chassis is < 0 or > 2 || sentryControl is < 0 or > 1)
        {
            return Reject("性能体系参数超出有效范围（发射/底盘须为 0..2，哨兵为 0..1）");
        }
        var localId = NormalizeLocalRobotId(_store.State.ActiveRobotId);
        var isInfantry = localId is 3 or 4 or 5;
        var isHeavy = localId == 1;
        if (isInfantry)
        {
            if ((shooter == 0) != (chassis == 0))
            {
                return Reject("步兵发射与底盘性能体系须同时选择 1..2，或均设为 0 仅同步哨兵控制");
            }
        }
        else if (isHeavy)
        {
            if (chassis != 0 && chassis != shooter)
            {
                return Reject("1 号重装仅支持选择近战/远程优先（1..2）或 0 保持不变");
            }
        }
        else if (shooter != 0 || chassis != 0)
        {
            return Reject("非步兵/重装车型仅支持下发哨兵控制模式（发射与底盘须为 0）");
        }

        var effectiveSentryControl = sentryControl;
        var sentryLockedInSelfCheck = false;
        if (_store.State.IsLiveMode)
        {
            var stage = _store.State.CurrentStage;
            if (stage > 2)
            {
                return Reject("比赛已进入倒计时或进行中（阶段 > 2），裁判系统已锁定性能体系修改");
            }
            if (stage == 2)
            {
                const string selfCheckSentryLockMessage = "自检阶段已锁定哨兵控制模式，仅可修改发射/底盘体系";
                if ((!isInfantry && !isHeavy) || (shooter == 0 && chassis == 0))
                {
                    return Reject(selfCheckSentryLockMessage);
                }
                var currentSentry = _store.State.PerformanceSelection.SentryControl;
                if (sentryControl != currentSentry)
                {
                    effectiveSentryControl = currentSentry;
                    sentryLockedInSelfCheck = true;
                }
            }
        }

        var sentryLockSuffix = sentryLockedInSelfCheck
            ? "（自检阶段已锁定哨兵控制模式，仅可修改发射/底盘体系）"
            : string.Empty;

        var transport = _transport;
        if (transport is { IsLive: true })
        {
            var result = transport.SendPerformanceSelection(shooter, chassis, effectiveSentryControl);
            return result.Accepted
                ? AcceptLive($"{result.Message}{sentryLockSuffix}")
                : RejectLive(result.Message);
        }
        _store.UpdatePerformanceSelection(shooter, chassis, effectiveSentryControl);
        var sentryLabel = effectiveSentryControl == 1 ? "半自动" : "自动";
        if (shooter == 0 && chassis == 0)
        {
            _store.SetRobotMessage($"性能体系：哨兵控制 {sentryLabel}");
            return Accept($"应用哨兵控制模式（{sentryLabel}）");
        }
        if (isHeavy)
        {
            var heavyLabel = shooter == 1 ? "近战优先" : "远程优先";
            _store.SetRobotMessage($"性能体系：重装 {heavyLabel} / 哨兵 {sentryLabel}");
            return Accept($"应用重装性能体系（{heavyLabel} / 哨兵 {sentryLabel}）{sentryLockSuffix}");
        }
        _store.SetRobotMessage($"性能体系：发射 {shooter} / 底盘 {chassis} / 哨兵 {effectiveSentryControl}");
        return Accept($"应用性能体系（发射 {shooter} / 底盘 {chassis} / 哨兵 {effectiveSentryControl}）{sentryLockSuffix}");
    }

    private static string FormatMapReceiverLabel(int receiverId) => receiverId switch
    {
        TeamReceiverExcludeSentry => "全队(不含哨兵)",
        TeamReceiver => "全队(含哨兵)",
        _ => $"{receiverId} 号机器人",
    };

    private static int NormalizeLocalRobotId(int robotId) =>
        robotId >= 100 ? robotId - 100 : robotId;

    public bool SendSentryControl(int commandId)
    {
        if (commandId != 1 && (commandId < 3 || commandId > 12))
        {
            return Reject("哨兵控制指令 ID 须为 1 或 3..12");
        }
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            return DispatchLive(transport.SendSentryControl(commandId));
        }
        var posture = commandId switch
        {
            7 or 10 => 1,
            8 or 11 => 2,
            9 or 12 => 3,
            _ => _store.State.Sentry.PostureId,
        };
        var isPowered = commandId switch
        {
            >= 10 and <= 12 => true,
            >= 7 and <= 9 => false,
            _ => _store.State.Sentry.IsPowered,
        };
        _store.UpdateSentryStatus(posture, _store.State.Sentry.IsWeakened, isPowered);
        _store.UpdateSentryControlResult(commandId, 0);
        _store.SetRobotMessage($"哨兵控制指令 #{commandId}");
        return Accept($"哨兵控制指令 #{commandId}");
    }

    public bool SendDartCommand(int targetId, bool open, bool launchConfirm)
    {
        if (targetId < 1 || targetId > 5)
        {
            return Reject("飞镖目标 ID 必须在 1..5");
        }
        var transport = _transport;
        if (transport is { IsLive: true })
        {
            return DispatchLive(transport.SendDartCommand(targetId, open, launchConfirm));
        }
        _store.UpdateDartStatus(targetId, open);
        var action = launchConfirm ? "确认发射" : (open ? "开启闸门" : "关闭闸门/切换目标");
        _store.SetRobotMessage($"飞镖：{action} · 目标 {targetId}");
        return Accept($"飞镖指令：{action}（目标 {targetId}）");
    }

    /// <summary>
    /// Returns transport acceptance. Automatic input streams can opt out of rejection feedback.
    /// </summary>
    public bool SendKeyboardMouse(
        int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown,
        bool reportFeedback = true)
    {
        var transport = _transport;
        if (transport is not { IsLive: true })
        {
            return reportFeedback ? Reject("未连接服务器，键鼠控制流未发送") : false;
        }
        var result = transport.SendKeyboardMouse(mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown);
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
        if (data.Length == 0 || data.Length > MaxCustomControlBytes)
        {
            return reportFeedback ? Reject($"自定义控制数据长度须在 1..{MaxCustomControlBytes} 字节") : false;
        }
        var transport = _transport;
        if (transport is not { IsLive: true })
        {
            return reportFeedback ? Reject("未连接服务器，自定义控制数据未发送") : false;
        }
        var result = transport.SendCustomControl(data);
        return reportFeedback ? DispatchLive(result) : result.Accepted;
    }

    public bool ResetDemo()
    {
        if (IsLiveTransport)
        {
            return Reject("在线模式下不可重置状态");
        }
        _store.ResetDemo();
        return Accept("已重置状态");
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
        var formatted = message;
        _store.AppendSystemEvent(formatted);
        _bus.Publish(new CommandFeedbackEvent(formatted, true));
        return true;
    }

    private bool Reject(string message)
    {
        var prefix = IsLiveTransport ? "指令未发送" : "操作未执行";
        // Failure emits feedback only: no charges, partial state changes, or event log churn.
        _bus.Publish(new CommandFeedbackEvent($"{prefix}：{message}", false));
        return false;
    }
}
