using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Match;

namespace RmClient.App.Ui.Panels;

public partial class StagePanel : TerminalPanel
{
    [Export]
    public StringName ActionName { get; set; } = new("rune");

    private Label _stage = null!;
    private Label _example = null!;
    private Button _actionButton = null!;
    private RuneStatusUpdatedEvent? _lastRuneStatus;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<MatchClockUpdatedEvent>();
        SubscribeRefresh<MatchStageUpdatedEvent>();
        Subscribe<RuneStatusUpdatedEvent>(e =>
        {
            _lastRuneStatus = e;
            RefreshIfReady();
        });
        Subscribe<DemoStateResetEvent>(_ =>
        {
            _lastRuneStatus = null;
            RefreshIfReady();
        });
    }

    protected override void BuildContent()
    {
        var section = Body.GetNode<Control>("Stage");
        _stage = TextAt(section, "等待比赛数据", new Rect2(20f, 12f, 672f, 36f), 23, UiKit.Cyan);
        _example = TextAt(section, string.Empty, new Rect2(20f, 58f, 672f, 100f), 19);
        _example.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        var buttonText = ActionName == "rune" ? "激活能量机关" : "请求部署";
        _actionButton = ButtonAt(section, buttonText, new Rect2(20f, 174f, 672f, 44f), ExecuteAction);
    }

    protected override Control? GetInitialFocusControl() => _actionButton.Disabled ? null : _actionButton;

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var state = Store.State;
        var isLive = state.IsLiveMode;

        if (isLive)
        {
            var stageLabel = state.CurrentStage switch
            {
                0 => "未开始",
                1 => "准备阶段",
                2 => "15s 自检",
                3 => "5s 倒计时",
                4 => "比赛进行中",
                5 => "结算中",
                _ => "状态未知",
            };
            _stage.Text = $"第 {state.RoundIndex} 局 · {stageLabel} · {FormatClock(state.RemainingSeconds)}";

            if (ActionName == "rune")
            {
                var runeText = _lastRuneStatus is null
                    ? "尚未收到能量机关状态同步（RuneStatusSync）。"
                    : $"能量机关状态：{FormatRuneStatus(_lastRuneStatus.RuneStatus)} · 已激活灯臂 {_lastRuneStatus.ActivatedArms} · 平均环数 {_lastRuneStatus.AverageRings:F1}";
                _example.Text = $"MQTT 实时模式：点击下方按钮将发送能量机关激活请求。\n{runeText}";
                _actionButton.Text = "发送能量机关激活指令 (MQTT)";
                _actionButton.Disabled = false;
            }
            else
            {
                _example.Text = "RM2027 协议已取消英雄部署模式指令（原 HeroDeployModeEventCommand / DeployModeStatusSync）。\n实时模式下不支持发送部署指令。";
                _actionButton.Text = "RM2027 已移除部署模式指令";
                _actionButton.Disabled = true;
            }
            return;
        }

        var phase = state.RemainingSeconds > 0 ? "倒计时阶段" : "已结束";
        _stage.Text = $"第 {state.RoundIndex} 局 · {phase} · {FormatClock(state.RemainingSeconds)}";
        _example.Text = ActionName == "rune"
            ? "发送能量机关激活请求。"
            : "发送英雄部署请求。";
        _actionButton.Text = ActionName == "rune" ? "激活能量机关" : "请求部署";
        _actionButton.Disabled = false;
    }

    private static string FormatRuneStatus(int status) => status switch
    {
        1 => "未激活",
        2 => "正在激活",
        3 => "已激活",
        _ => $"未知({status})",
    };

    private void ExecuteAction()
    {
        if (ActionName == "rune")
        {
            RunCommand(c => c.TriggerRune());
        }
        else
        {
            RunCommand(c => c.TriggerDeployment());
        }
    }
}
