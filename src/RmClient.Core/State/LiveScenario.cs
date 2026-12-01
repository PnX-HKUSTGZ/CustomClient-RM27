namespace RmClient.Core.State;

/// <summary>
/// Clean baseline MatchState factory for live MQTT telemetry without synthetic demo numbers.
/// Keeps the HUD robot card slots {1, 2, 3, 4, 6, 7} initialized to offline zeroed state.
/// </summary>
public static class LiveScenario
{
    public static readonly int[] CardRobotIds = { 1, 2, 3, 4, 6, 7 };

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
            GameResult = 255,
            EndReason = 0,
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
            state.ActiveRobotId = 3;
        }

        state.Modules["chassis"] = false;
        state.Modules["gimbal"] = false;
        state.Modules["shooter"] = false;
        state.Modules["referee"] = false;
        state.Modules["video"] = false;
        state.Modules["custom_terminal"] = false;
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
            var title = id switch
            {
                1 => "重装",
                2 => "保留",
                3 or 4 => "步兵",
                6 => "空中",
                7 => "哨兵",
                _ => "机器人",
            };

            team.Robots.Add(new RobotState
            {
                Id = id,
                Title = title,
                Health = 0,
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
                ExpRatio = 0f,
                MapPosition = NormalizedPoint.Zero,
                Online = false,
            });
        }

        return team;
    }
}
