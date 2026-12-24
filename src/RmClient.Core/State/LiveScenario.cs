using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RmClient.Core.State;

/// <summary>
/// Clean baseline MatchState factory for live RM2027 MQTT telemetry without synthetic demo numbers
/// (RM2027 robot IDs: 1=Heavy, 2=Reserved, 3/4/5=Infantry, 6=Aerial, 7=Sentry).
/// Keeps the HUD robot card slots {1, 3, 4, 6, 7} initialized to offline zeroed state.
/// </summary>
public static class LiveScenario
{
    public static readonly int[] CardRobotIds = { 1, 3, 4, 6, 7 };

    public static MatchState CreateInitialState(TeamSide activeTeam = TeamSide.Red, int activeRobotId = 3)
    {
        var state = new MatchState
        {
            RemainingSeconds = 0,
            RoundIndex = 1,
            TotalRounds = 1,
            CurrentStage = 0,
            StageElapsedSeconds = 0,
            MatchPaused = false,
            Credits = 0,
            IsOutOfCombat = false,
            ActiveTeam = activeTeam,
            ActiveRobotId = activeRobotId,
            Red = CreateTeam(TeamSide.Red),
            Blue = CreateTeam(TeamSide.Blue),
            RobotMessage = "等待裁判系统数据",
            ConnectionLabel = "MQTT · 等待连接",
            IsConnected = false,
            IsLiveMode = true,
        };

        if (state.GetTeam(activeTeam).FindRobot(activeRobotId) is null)
        {
            if (IsSupportedLiveRobotId(activeRobotId))
            {
                state.Red.Robots.Add(CreateOfflineRobot(activeRobotId));
                state.Blue.Robots.Add(CreateOfflineRobot(activeRobotId));
            }
            else
            {
                state.ActiveRobotId = 3;
            }
        }

        state.Modules["chassis"] = false;
        state.Modules["shooter"] = false;
        state.Modules["referee"] = false;
        state.Modules["video"] = false;
        state.Modules["custom_terminal"] = false;
        state.ModuleStates["chassis"] = ModuleConnectionState.Unknown;
        state.ModuleStates["shooter"] = ModuleConnectionState.Unknown;
        state.ModuleStates["referee"] = ModuleConnectionState.Unknown;
        state.ModuleStates["video"] = ModuleConnectionState.Unknown;
        state.ModuleStates["custom_terminal"] = ModuleConnectionState.Unknown;
        state.Events.Add("实时：已切换 MQTT 模式，等待连接裁判系统服务器。");
        return state;
    }

    private static TeamState CreateTeam(TeamSide side)
    {
        var team = new TeamState
        {
            Side = side,
            Title = side.ToDisplayTitle(),
            BaseHealth = 0,
            BaseMaxHealth = 5000,
            OutpostHealth = 0,
            Score = 0,
        };

        foreach (var id in CardRobotIds)
        {
            team.Robots.Add(CreateOfflineRobot(id));
        }

        return team;
    }

    // Login choices and the five fixed HUD cards have different membership.
    public static IReadOnlyList<int> SupportedRobotIds { get; } =
        Array.AsReadOnly(new[] { 1, 3, 4, 5, 6, 7, 8, 9 });

    public static bool IsSupportedLiveRobotId(int id) => SupportedRobotIds.Contains(id);

    public static bool TryParseClientId(string? value, out TeamSide side, out int localId)
    {
        var text = value?.Trim();
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && text == id.ToString(CultureInfo.InvariantCulture))
        {
            var local = id >= 100 ? id - 100 : id;
            if (IsSupportedLiveRobotId(local))
            {
                side = id >= 100 ? TeamSide.Blue : TeamSide.Red;
                localId = local;
                return true;
            }
        }
        side = default;
        localId = 0;
        return false;
    }

    public static RobotState CreateOfflineRobot(int id)
    {
        return new RobotState
        {
            Id = id,
            Title = RobotTitle(id),
            Health = 0,
            HasHealthSample = false,
            MaxHealth = 0,
            Ammo = 0,
            Level = 1,
            Heat = 0f,
            HeatLimit = 0f,
            MuzzleSpeed = 0f,
            Power = 0f,
            PowerLimit = 0f,
            BufferEnergy = 0f,
            ChassisEnergy = 0f,
            BufferEnergyLimit = 0f,
            ChassisEnergyLimit = 0f,
            ExpRatio = 0f,
            MapPosition = NormalizedPoint.Zero,
            Online = false,
        };
    }

    public static bool IsModuleApplicableToRobot(string moduleKey, int robotId)
    {
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            return false;
        }
        var localId = robotId >= 100 ? robotId - 100 : robotId;
        return localId switch
        {
            1 => moduleKey is not "small_shooter",
            3 or 4 or 5 or 7 => moduleKey is not ("big_shooter" or "modular_42mm"),
            6 => moduleKey is not ("armor" or "light_strip" or "rfid" or "capacitor" or "big_shooter" or "modular_42mm"),
            8 or 9 => moduleKey is "main_controller" or "referee" or "custom_terminal",
            _ => true,
        };
    }

    public static string RobotTitle(int id) => id switch
    {
        1 => "重装",
        3 or 4 or 5 => "步兵",
        6 => "空中系统",
        7 => "哨兵",
        8 => "飞镖",
        9 => "雷达",
        _ => "机器人",
    };
}
