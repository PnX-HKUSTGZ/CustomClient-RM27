namespace RmClient.Core.State;

/// <summary>
/// Deterministic local demo baseline constants and initial MatchState factory.
/// Aligned with RM2027 robot IDs (1=Heavy, 2=Reserved, 3/4=Infantry, 6=Aerial, 7=Sentry).
/// </summary>
public static class DemoScenario
{
    public const int DurationSeconds = 116;

    public static readonly int[] RobotIds = { 1, 3, 4, 6, 7 };

    public static readonly NormalizedPoint[] RedPositions =
    {
        new(0.18f, 0.76f),
        new(0.37f, 0.65f),
        new(0.47f, 0.78f),
        new(0.30f, 0.50f),
        new(0.14f, 0.55f),
    };

    public static MatchState CreateInitialState()
    {
        var state = new MatchState
        {
            RemainingSeconds = DurationSeconds,
            Red = CreateTeam(TeamSide.Red),
            Blue = CreateTeam(TeamSide.Blue),
        };

        // Simulated HUD module states, not real hardware/driver detection.
        state.Modules["chassis"] = true;
        state.Modules["gimbal"] = true;
        state.Modules["shooter"] = true;
        state.Modules["referee"] = true;
        state.Modules["video"] = false;
        state.Modules["custom_terminal"] = false;

        state.Events.Add("系统已就绪，红方 3 号步兵已上线。");
        return state;
    }

    private static TeamState CreateTeam(TeamSide side)
    {
        var team = new TeamState
        {
            Side = side,
            Title = side.ToDisplayTitle(),
        };

        for (var i = 0; i < RobotIds.Length; i++)
        {
            var id = RobotIds[i];
            var maxHealth = id switch
            {
                1 => 350,
                6 => 200,
                7 => 400,
                _ => 225,
            };

            var position = side == TeamSide.Blue
                ? RedPositions[i].Mirrored()
                : RedPositions[i];

            team.Robots.Add(new RobotState
            {
                Id = id,
                Title = LiveScenario.RobotTitle(id),
                ExpRatio = id is 3 or 4 or 5 ? 0.65f : 0f,
                MaxHealth = maxHealth,
                Health = maxHealth,
                MapPosition = position,
            });
        }

        return team;
    }
}
