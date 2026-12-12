using RmClient.Core.State;

namespace RmClient.App.Ui;

public static class MatchTextFormatter
{
    public static string FormatClock(int remainingSeconds)
    {
        var safe = System.Math.Max(remainingSeconds, 0);
        return $"{safe / 60}:{safe % 60:D2}";
    }

    public static string FormatStage(int stage) => stage switch
    {
        0 => "未开始",
        1 => "准备阶段",
        2 => "15s 自检",
        3 => "5s 倒计时",
        4 => "比赛进行中",
        5 => "结算中",
        _ => "状态未知",
    };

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
        "rfid" => "RFID 识别",
        "light_strip" => "灯条模块",
        "small_shooter" => "17 mm 测速模块",
        "big_shooter" => "42 mm 测速模块",
        "uwb" => "UWB 定位",
        "armor" => "装甲模块",
        "video_transmission" => "图传模块",
        "capacitor" => "电容模块",
        "main_controller" => "主控模块",
        "modular_42mm" => "模块化 42 mm 权限",
        "rune" => "能量机关",
        _ => key,
    };

    public static string FormatVehicleKind(int robotId) =>
        LiveScenario.IsSupportedLiveRobotId(robotId) ? LiveScenario.RobotTitle(robotId) : $"#{robotId}";
}
