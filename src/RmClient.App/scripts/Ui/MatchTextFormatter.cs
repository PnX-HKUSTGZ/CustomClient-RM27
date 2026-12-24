using RmClient.Core.State;

namespace RmClient.App.Ui;

public static class MatchTextFormatter
{
    public static string FormatClock(int remainingSeconds)
    {
        var safe = System.Math.Max(remainingSeconds, 0);
        return $"{safe / 60}:{safe % 60:D2}";
    }

    public static string FormatStage(int stage) => DomainLabels.MatchStageLabel(stage);

    public static string FormatEndReason(int endReason, string fallback = "比赛结束") => endReason switch
    {
        1 => "基地被摧毁",
        2 => "控制度领先",
        3 => "全队总伤害领先",
        4 => "全队总剩余血量领先",
        5 => "双方平局",
        6 => "比赛异常终止",
        7 => "主裁判手动判定",
        _ => fallback,
    };

    public static string FormatModuleName(string key) => key switch
    {
        "chassis" => "底盘",
        "gimbal" => "云台",
        "shooter" => "测速模块",
        "referee" => "裁判系统",
        "video" => "图传",
        "custom_terminal" => "自定义终端",
        "power_manager" => "电源管理",
        "rfid" => "RFID识别",
        "light_strip" => "灯条",
        "small_shooter" => "17mm测速",
        "big_shooter" => "42mm测速",
        "uwb" => "UWB",
        "armor" => "装甲板",
        "video_transmission" => "图传模块",
        "capacitor" => "电容",
        "main_controller" => "主控",
        "modular_42mm" => "模块化 42mm 权限",
        "rune" => "能量机关",
        _ => key,
    };

    public static string FormatTechCoreBasicState(int state) => state switch
    {
        0 => "初始态/待复位",
        1 => "已到清理点",
        2 => "去清理点",
        3 => "装配中",
        4 => "去装配点",
        5 => "已到复位点",
        6 => "去复位点",
        7 => "急停中",
        8 => "已到对侧复位点",
        9 => "去对侧复位点",
        10 => "初始化中",
        _ => $"未知({state})",
    };

    public static string FormatTechCoreMoveState(int state) => state switch
    {
        0 => "待机/未移动",
        1 => "已到清理点",
        2 => "去清理点",
        3 => "装配位",
        4 => "去装配位",
        5 => "已到复位点",
        6 => "去复位点",
        7 => "急停中",
        8 => "已到对侧复位点",
        9 => "去对侧复位点",
        10 => "初始化中",
        _ => $"未知({state})",
    };

    public static string FormatTechCorePutInState(int state) => state switch
    {
        0 => "初始态/待放入",
        1 => "已放入",
        2 => "放入中",
        3 => "退出/清理中",
        4 => "异常/超时",
        5 => "已复位",
        6 => "复位中",
        7 => "急停中",
        10 => "初始化中",
        _ => $"未知({state})",
    };

    public static string FormatTechCoreRotateState(int state) => state switch
    {
        0 => "待机/未旋转",
        1 => "已到位",
        2 => "旋转中",
        3 => "装配位",
        4 => "去装配位",
        5 => "已复位",
        6 => "复位中",
        7 => "急停中",
        10 => "初始化中",
        _ => $"未知({state})",
    };

    public static string FormatEnemyCoreStatus(int status) => status switch
    {
        0 => "初始态/待复位",
        1 => "敌方已到清理点",
        2 => "敌方去清理点",
        3 => "敌方装配中",
        4 => "敌方去装配点",
        5 => "敌方已到复位点",
        6 => "敌方去复位点",
        7 => "敌方急停中",
        8 => "敌方已到对侧复位点",
        9 => "敌方去对侧复位点",
        10 => "敌方初始化中",
        _ => $"未知({status})",
    };

    public static string FormatSentryResultCode(int resultCode) => resultCode switch
    {
        0 => "指令执行成功",
        1 => "指令参数无效 (代码 1)",
        2 => "当前条件不满足 (代码 2)",
        3 => "金币/资源不足 (代码 3)",
        4 => "指令冷却或频率受限 (代码 4)",
        5 => "哨兵离线或已战亡 (代码 5)",
        _ => $"指令执行失败 (代码 {resultCode})",
    };

    public static string FormatRobotProtocolId(int protocolId)
    {
        if (protocolId == 0)
        {
            return "无";
        }
        if (protocolId is >= 1 and <= 11)
        {
            return protocolId switch
            {
                2 => "红方 2号 预留",
                10 => "红方 基地",
                11 => "红方 前哨站",
                _ => $"红方 {protocolId}号 {FormatVehicleKind(protocolId)}",
            };
        }
        if (protocolId is >= 101 and <= 111)
        {
            var localId = protocolId - 100;
            return localId switch
            {
                2 => "蓝方 2号 预留",
                10 => "蓝方 基地",
                11 => "蓝方 前哨站",
                _ => $"蓝方 {localId}号 {FormatVehicleKind(localId)}",
            };
        }
        return $"未知({protocolId})";
    }

    public static string FormatPenaltyType(int penaltyType) => penaltyType switch
    {
        1 => "黄牌警告",
        2 => "双黄牌警告",
        3 => "红牌罚下",
        4 => "判负",
        5 => "超功率/热量判罚",
        6 => "其他违规判罚",
        _ => $"判罚 #{penaltyType}",
    };

    public static string FormatVehicleKind(int robotId) =>
        LiveScenario.IsSupportedLiveRobotId(robotId) ? LiveScenario.RobotTitle(robotId) : $"#{robotId}";
}
