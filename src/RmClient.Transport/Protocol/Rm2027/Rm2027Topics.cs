using System;
using System.Collections.Generic;

namespace RmClient.Transport.Protocol.Rm2027;

public enum TopicDirection
{
    Downlink,
    Uplink,
}

public sealed record TopicMetadata(
    string Topic,
    TopicDirection Direction,
    double ExpectedHz,
    double MaxHz,
    bool IsTriggered,
    double StaleTimeoutSeconds,
    bool IsCoreHeartbeat = false,
    bool CacheInRelaySnapshot = false);

/// <summary>
/// Canonical RM2027 V1.0.0 MQTT topic names (equal to proto message names) and frequency table.
/// </summary>
public static class Rm2027Topics
{
    // Uplink (Custom Terminal -> Server, 9 messages)
    public const string KeyboardMouseControl = "KeyboardMouseControl";
    public const string CustomControl = "CustomControl";
    public const string MapClickCmd = "MapClickCmd";
    public const string AssemblyCommand = "AssemblyCommand";
    public const string RobotPerformanceSelectionCommand = "RobotPerformanceSelectionCommand";
    public const string CommonCommand = "CommonCommand";
    public const string RuneActivateCommand = "RuneActivateCommand";
    public const string DartCommand = "DartCommand";
    public const string SentryCtrlCommand = "SentryCtrlCommand";

    // Downlink (Server -> Custom Terminal, 23 messages)
    public const string GameStatus = "GameStatus";
    public const string GlobalUnitStatus = "GlobalUnitStatus";
    public const string GlobalLogisticsStatus = "GlobalLogisticsStatus";
    public const string GlobalSpecialMechanism = "GlobalSpecialMechanism";
    public const string Event = "Event";
    public const string RobotInjuryStat = "RobotInjuryStat";
    public const string RobotRespawnStatus = "RobotRespawnStatus";
    public const string RobotStaticStatus = "RobotStaticStatus";
    public const string RobotDynamicStatus = "RobotDynamicStatus";
    public const string RobotModuleStatus = "RobotModuleStatus";
    public const string RobotPosition = "RobotPosition";
    public const string Buff = "Buff";
    public const string PenaltyInfo = "PenaltyInfo";
    public const string RobotPathPlanInfo = "RobotPathPlanInfo";
    public const string MapClickInfo = "MapClickInfo";
    public const string RadarInfoToClient = "RadarInfoToClient";
    public const string CustomByteBlock = "CustomByteBlock";
    public const string TechCoreMotionStateSync = "TechCoreMotionStateSync";
    public const string RobotPerformanceSelectionSync = "RobotPerformanceSelectionSync";
    public const string RuneStatusSync = "RuneStatusSync";
    public const string SentryStatusSync = "SentryStatusSync";
    public const string DartSelectTargetStatusSync = "DartSelectTargetStatusSync";
    public const string SentryCtrlResult = "SentryCtrlResult";

    public static readonly IReadOnlyList<string> UplinkTopics = new[]
    {
        KeyboardMouseControl,
        CustomControl,
        MapClickCmd,
        AssemblyCommand,
        RobotPerformanceSelectionCommand,
        CommonCommand,
        RuneActivateCommand,
        DartCommand,
        SentryCtrlCommand,
    };

    public static readonly IReadOnlyList<string> DownlinkTopics = new[]
    {
        GameStatus,
        GlobalUnitStatus,
        GlobalLogisticsStatus,
        GlobalSpecialMechanism,
        Event,
        RobotInjuryStat,
        RobotRespawnStatus,
        RobotStaticStatus,
        RobotDynamicStatus,
        RobotModuleStatus,
        RobotPosition,
        Buff,
        PenaltyInfo,
        RobotPathPlanInfo,
        MapClickInfo,
        RadarInfoToClient,
        CustomByteBlock,
        TechCoreMotionStateSync,
        RobotPerformanceSelectionSync,
        RuneStatusSync,
        SentryStatusSync,
        DartSelectTargetStatusSync,
        SentryCtrlResult,
    };

    public static readonly IReadOnlyDictionary<string, TopicMetadata> MetadataByTopic = BuildMetadata();

    public static bool TryGetMetadata(string topic, out TopicMetadata metadata)
    {
        return MetadataByTopic.TryGetValue(topic, out metadata!);
    }

    private static IReadOnlyDictionary<string, TopicMetadata> BuildMetadata()
    {
        TopicMetadata[] entries =
        {
            // Uplink
            Up(KeyboardMouseControl, 75.0, 75.0, isTriggered: false),
            Up(CustomControl, 75.0, 75.0, isTriggered: false),
            Up(MapClickCmd, 0.0, 0.0, isTriggered: true),
            Up(AssemblyCommand, 0.0, 10.0, isTriggered: true),
            Up(RobotPerformanceSelectionCommand, 0.0, 10.0, isTriggered: true),
            Up(CommonCommand, 0.0, 10.0, isTriggered: true),
            Up(RuneActivateCommand, 0.0, 10.0, isTriggered: true),
            Up(DartCommand, 0.0, 10.0, isTriggered: true),
            Up(SentryCtrlCommand, 0.0, 10.0, isTriggered: true),

            // Downlink
            Down(GameStatus, 5.0, 5.0, isTriggered: false, isCoreHeartbeat: true),
            Down(GlobalUnitStatus, 1.0, 1.0, isTriggered: false, isCoreHeartbeat: true),
            Down(GlobalLogisticsStatus, 1.0, 1.0, isTriggered: false),
            // Conditional/role-specific 1Hz sync topics stop outside active windows or across robot switches.
            Down(GlobalSpecialMechanism, 1.0, 1.0, isTriggered: true),
            Down(Event, 0.0, 0.0, isTriggered: true),
            Down(RobotInjuryStat, 1.0, 1.0, isTriggered: true),
            Down(RobotRespawnStatus, 1.0, 1.0, isTriggered: true),
            Down(RobotStaticStatus, 1.0, 1.0, isTriggered: false, isCoreHeartbeat: true),
            Down(RobotDynamicStatus, 10.0, 10.0, isTriggered: false, isCoreHeartbeat: true),
            Down(RobotModuleStatus, 1.0, 1.0, isTriggered: false),
            Down(RobotPosition, 1.0, 1.0, isTriggered: false),
            Down(Buff, 1.0, 1.0, isTriggered: true),
            Down(PenaltyInfo, 0.0, 0.0, isTriggered: true),
            Down(RobotPathPlanInfo, 0.0, 0.0, isTriggered: true),
            Down(MapClickInfo, 0.0, 0.0, isTriggered: true),
            Down(RadarInfoToClient, 0.0, 0.0, isTriggered: true),
            Down(CustomByteBlock, 0.0, 50.0, isTriggered: true),
            Down(TechCoreMotionStateSync, 1.0, 1.0, isTriggered: true),
            Down(RobotPerformanceSelectionSync, 1.0, 1.0, isTriggered: true),
            Down(RuneStatusSync, 1.0, 1.0, isTriggered: true),
            Down(SentryStatusSync, 1.0, 1.0, isTriggered: true),
            Down(DartSelectTargetStatusSync, 1.0, 1.0, isTriggered: true),
            Down(SentryCtrlResult, 0.0, 0.0, isTriggered: true),
        };

        var map = new Dictionary<string, TopicMetadata>(entries.Length, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            map[entry.Topic] = entry;
        }
        return map;
    }

    private static TopicMetadata Up(string topic, double expectedHz, double maxHz, bool isTriggered) =>
        new(topic, TopicDirection.Uplink, expectedHz, maxHz, isTriggered, 0.0);

    private static TopicMetadata Down(
        string topic,
        double expectedHz,
        double maxHz,
        bool isTriggered,
        bool isCoreHeartbeat = false,
        bool? cacheInRelaySnapshot = null)
    {
        var timeout = isTriggered || expectedHz <= 0.0 ? 0.0 : Math.Max(3.0, 3.5 / expectedHz);
        return new(topic, TopicDirection.Downlink, expectedHz, maxHz, isTriggered, timeout, isCoreHeartbeat, cacheInRelaySnapshot ?? !isTriggered);
    }
}
