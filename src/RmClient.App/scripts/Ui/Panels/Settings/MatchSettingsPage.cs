using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Match, team/robot binding, and robot performance profile page.
/// </summary>
public sealed partial class MatchSettingsPage : SettingsPageBase
{
    public override string PageId => "match";
    public override string NavTitle => "比赛与机器人";
    public override string NavSubtitle => "官方阵营绑定与性能体系";

    private OptionButton _teamChoice = null!;
    private OptionButton _robotChoice = null!;
    private Button _loginButton = null!;
    private Label _modeHintLabel = null!;
    private Label _loginStatusLabel = null!;

    private OptionButton _perfShooter = null!;
    private OptionButton _perfChassis = null!;
    private OptionButton _perfSentry = null!;
    private Label _perfShooterLabel = null!;
    private Label _perfStageHint = null!;
    private Button _applyPerfButton = null!;

    private readonly List<int> _robotIds = new();
    private string _lastTeam = string.Empty;
    private int _lastRobotId = -1;
    private bool _performanceDraftDirty;
    private bool _mqttChoices;
    private bool? _lastPerfHeavyLayout;
    private PerformanceSelectionState _lastPerformanceSelection;

    public OptionButton TeamChoice => _teamChoice;
    public Label LoginStatusLabel => _loginStatusLabel;
    public OptionButton PerfShooterChoice => _perfShooter;
    public OptionButton PerfChassisChoice => _perfChassis;
    public OptionButton PerfSentryChoice => _perfSentry;

    public override Control? GetInitialFocusControl() => _teamChoice;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: Team & Robot binding
        var (_, left) = SettingsUiBuilder.CreateCard(columns, "阵营与机器人绑定 · 官方", "【官方基础配置】绑定本机操控的阵营与机器人编号，同步至本地或 MQTT 会话");

        var teamRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        teamRow.AddThemeConstantOverride("separation", 10);
        left.AddChild(teamRow);

        _teamChoice = SettingsUiBuilder.CreateChoice(teamRow, new[] { "红方", "蓝方" }, OnSelectTeam);
        _teamChoice.SizeFlagsStretchRatio = 0.35f;
        _robotChoice = SettingsUiBuilder.CreateChoice(teamRow, new[] { "等待机器人数据" }, _ => { });
        _robotChoice.SizeFlagsStretchRatio = 0.65f;

        var modeRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        modeRow.AddThemeConstantOverride("separation", 10);
        left.AddChild(modeRow);

        _modeHintLabel = SettingsUiBuilder.CreateHintLabel(modeRow, "通信模式：未启用 MQTT", UiKit.Cyan);
        _modeHintLabel.VerticalAlignment = VerticalAlignment.Center;
        var gotoNetworkBtn = SettingsUiBuilder.CreateActionButton(modeRow, "网络设置 ›", () => Ctx.NavigateToPage("network"));
        gotoNetworkBtn.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
        gotoNetworkBtn.CustomMinimumSize = new Vector2(138f, 34f);

        _loginButton = SettingsUiBuilder.CreateActionButton(left, "应用连接 / 切换机器人", OnLogin, primary: true);

        var statusBox = SettingsUiBuilder.CreateStatusBox(left, 84f);
        _loginStatusLabel = new Label
        {
            Text = "未绑定",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ClipText = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _loginStatusLabel.AddThemeFontOverride("font", UiKit.Font());
        _loginStatusLabel.AddThemeFontSizeOverride("font_size", 13);
        _loginStatusLabel.AddThemeColorOverride("font_color", UiKit.Muted);
        _loginStatusLabel.AddThemeConstantOverride("line_spacing", 3);
        statusBox.AddChild(_loginStatusLabel);

        // Right card: Robot performance profile
        var (_, right) = SettingsUiBuilder.CreateCard(columns, "机器人性能体系 · 官方", "【官方基础配置】准备与 15s 自检阶段可修改发射/底盘体系，哨兵控制须在自检前设置");

        _perfStageHint = SettingsUiBuilder.CreateHintLabel(right, "当前处于准备阶段，可修改性能体系。", UiKit.Green);

        _perfShooter = SettingsUiBuilder.CreateChoice(right, new[] { "发射: 初始设置", "发射: 冷却优先", "发射: 爆发优先" }, OnPerformanceEdited);
        var shooterRow = SettingsUiBuilder.CreateLabeledRow(right, "发射体系", _perfShooter, 108f);
        _perfShooterLabel = (Label)shooterRow.GetChild(0);

        _perfChassis = SettingsUiBuilder.CreateChoice(right, new[] { "底盘: 初始设置", "底盘: 血量优先", "底盘: 功率优先" }, OnPerformanceEdited);
        SettingsUiBuilder.CreateLabeledRow(right, "底盘体系", _perfChassis, 108f);

        _perfSentry = SettingsUiBuilder.CreateChoice(right, new[] { "哨兵: 自动模式", "哨兵: 半自动控制" }, OnPerformanceEdited);
        SettingsUiBuilder.CreateLabeledRow(right, "哨兵控制", _perfSentry, 108f);

        var spacer = new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        right.AddChild(spacer);

        _applyPerfButton = SettingsUiBuilder.CreateActionButton(right, "应用性能体系", OnApplyPerformance, primary: true);
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        var teamCode = state.ActiveTeam.ToCode();
        var robotChanged = _lastTeam != teamCode || _lastRobotId != state.ActiveRobotId;
        if (robotChanged || _robotIds.Count == 0 || _mqttChoices != cfg.MqttEnabled)
        {
            _mqttChoices = cfg.MqttEnabled;
            UiKit.SelectOption(_teamChoice, state.ActiveTeam == TeamSide.Red ? 0 : 1);
            PopulateRobots(state);
            _lastTeam = teamCode;
            _lastRobotId = state.ActiveRobotId;
        }

        var cliMqttOverride = state.IsLiveMode && !cfg.MqttEnabled;
        _loginButton.Text = cfg.MqttEnabled ? "应用 MQTT 连接" : "应用连接 / 切换机器人";
        _modeHintLabel.Text = cliMqttOverride
            ? "通信模式：启动参数覆盖（未写入本地开关）"
            : cfg.MqttEnabled
                ? $"通信模式：MQTT 实时 ({cfg.MqttHost}:{cfg.MqttPort})"
                : "通信模式：未启用 MQTT";
        _modeHintLabel.AddThemeColorOverride("font_color", (cfg.MqttEnabled || cliMqttOverride) ? UiKit.Cyan : UiKit.Muted);

        var teamLabel = state.ActiveTeam.ToDisplayTitle();
        var configSummary = cliMqttOverride
            ? $"本地配置: {cfg.MqttHost}:{cfg.MqttPort} · 客户端 ID {cfg.MqttClientId}（已由启动参数覆盖）"
            : $"MQTT 服务器: {cfg.MqttHost}:{cfg.MqttPort} · 客户端 ID: {cfg.MqttClientId}";
        UiKit.SetLabelText(
            _loginStatusLabel,
            $"{state.ConnectionLabel}\n{configSummary}\n当前：{teamLabel} {state.ActiveRobotId}号");

        var perf = state.PerformanceSelection;
        if (robotChanged || (!_performanceDraftDirty && perf != _lastPerformanceSelection))
        {
            ShowPerformanceSelection(perf);
            _performanceDraftDirty = false;
        }
        _lastPerformanceSelection = perf;

        var perfLocked = state.IsLiveMode && state.CurrentStage > 2;
        var sentryLocked = state.IsLiveMode && state.CurrentStage > 1;
        var localId = state.ActiveRobotId >= 100 ? state.ActiveRobotId - 100 : state.ActiveRobotId;
        var isInfantry = localId is 3 or 4 or 5;
        var isHeavy = localId == 1;
        UpdatePerformanceProfileLabels(isHeavy);

        _perfShooter.Disabled = perfLocked || (!isInfantry && !isHeavy);
        _perfChassis.Disabled = perfLocked || !isInfantry;
        _perfSentry.Disabled = sentryLocked;
        var canApplyAny = (!perfLocked && (isInfantry || isHeavy)) || !sentryLocked;

        if (perfLocked)
        {
            _perfStageHint.Text = "比赛已进入倒计时/进行阶段（阶段 > 2），裁判系统已锁定全部性能体系与哨兵控制修改。";
            _perfStageHint.AddThemeColorOverride("font_color", UiKit.Red);
        }
        else if (sentryLocked)
        {
            _perfStageHint.Text = isInfantry
                ? "当前处于 15s 自检阶段，仍可修改步兵发射/底盘体系（哨兵控制模式已锁定）。"
                : isHeavy
                    ? "当前处于 15s 自检阶段，1 号重装仍可修改近战/远程体系（哨兵控制模式已锁定）。"
                    : "当前处于 15s 自检阶段，哨兵控制模式已锁定，当前车型无其他可修改项。";
            _perfStageHint.AddThemeColorOverride("font_color", (isInfantry || isHeavy) ? UiKit.Gold : UiKit.Red);
        }
        else
        {
            _perfStageHint.Text = isInfantry
                ? "当前处于准备阶段，可下发步兵发射/底盘体系与哨兵控制模式。"
                : isHeavy
                    ? "当前处于准备阶段，1 号重装可选择近战/远程优先体系与哨兵控制模式。"
                    : "非步兵/重装车型仅下发哨兵控制模式（发射与底盘保持不变）。";
            _perfStageHint.AddThemeColorOverride("font_color", (isInfantry || isHeavy) ? UiKit.Green : UiKit.Gold);
        }
        _applyPerfButton.Disabled = !canApplyAny;
    }

    private void PopulateRobots(MatchState state)
    {
        _robotIds.Clear();
        _robotChoice.Clear();
        var side = _teamChoice.Selected == 0 ? TeamSide.Red : TeamSide.Blue;
        var team = state.GetTeam(side);
        foreach (var id in LiveScenario.SupportedRobotIds)
        {
            if (!_mqttChoices && team.FindRobot(id) is null) continue;
            _robotIds.Add(id);
            _robotChoice.AddItem($"{id}号 · {LiveScenario.RobotTitle(id)}");
        }
        var selected = _robotIds.IndexOf(state.ActiveRobotId);
        if (selected >= 0)
        {
            _robotChoice.Select(selected);
        }
    }

    private void OnSelectTeam(long _)
    {
        var store = Ctx.GetStore();
        if (!IsSyncing && store is not null)
        {
            PopulateRobots(store.State);
        }
    }

    private void OnLogin()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var index = _robotChoice.Selected;
        if (index < 0 || index >= _robotIds.Count)
        {
            Ctx.SetFeedback("请选择有效机器人。", true);
            return;
        }

        var robotId = _robotIds[index];
        var side = _teamChoice.Selected == 0 ? TeamSide.Red : TeamSide.Blue;
        if (settings.Current.MqttEnabled)
        {
            if (!UserSettingsData.IsValidHost(settings.Current.MqttHost) || settings.Current.MqttPort is < 1 or > 65535)
            {
                Ctx.SetFeedback("MQTT 服务器地址或端口无效，请先在「网络与多端」中修正。", true);
                return;
            }
            var clientId = side == TeamSide.Blue ? (robotId + 100).ToString() : robotId.ToString();
            settings.Current.MqttClientId = clientId;
            UiKit.SetLabelText(_loginStatusLabel, $"MQTT 模式 · {settings.Current.MqttHost}:{settings.Current.MqttPort} (ID {clientId})");
            Ctx.ScheduleSave();
            if (Ctx.FlushSave(true) != 0) return;
            Ctx.SetFeedback($"已应用 MQTT 连接：{settings.Current.MqttHost}:{settings.Current.MqttPort} (ID {clientId})", false);
            return;
        }

        Ctx.RunCommand(c => c.SelectLogin(robotId, side));
    }

    private void OnPerformanceEdited(long _)
    {
        if (!IsSyncing) _performanceDraftDirty = true;
    }

    private void ShowPerformanceSelection(PerformanceSelectionState selection)
    {
        UiKit.SelectOption(_perfShooter, Math.Clamp(selection.Shooter, 0, 2));
        UiKit.SelectOption(_perfChassis, Math.Clamp(selection.Chassis, 0, 2));
        UiKit.SelectOption(_perfSentry, Math.Clamp(selection.SentryControl, 0, 1));
    }

    private void UpdatePerformanceProfileLabels(bool isHeavy)
    {
        if (_lastPerfHeavyLayout == isHeavy)
        {
            return;
        }
        _lastPerfHeavyLayout = isHeavy;
        _perfShooterLabel.Text = isHeavy ? "重装体系" : "发射体系";
        if (isHeavy)
        {
            _perfShooter.SetItemText(0, "重装: 初始设置");
            _perfShooter.SetItemText(1, "重装: 近战优先");
            _perfShooter.SetItemText(2, "重装: 远程优先");
        }
        else
        {
            _perfShooter.SetItemText(0, "发射: 初始设置");
            _perfShooter.SetItemText(1, "发射: 冷却优先");
            _perfShooter.SetItemText(2, "发射: 爆发优先");
        }
    }

    private void OnApplyPerformance()
    {
        var state = Ctx.GetStore()?.State;
        var activeId = state?.ActiveRobotId ?? 0;
        var localId = activeId >= 100 ? activeId - 100 : activeId;
        var isInfantry = localId is 3 or 4 or 5;
        var isHeavy = localId == 1;

        var sentryLocked = state?.IsLiveMode == true && state.CurrentStage > 1;
        var sentry = sentryLocked
            ? state!.PerformanceSelection.SentryControl
            : Math.Clamp(_perfSentry.Selected, 0, 1);
        if (isInfantry)
        {
            var shooter = Math.Clamp(_perfShooter.Selected, 0, 2);
            var chassis = Math.Clamp(_perfChassis.Selected, 0, 2);
            if ((shooter == 0) != (chassis == 0))
            {
                Ctx.SetFeedback("步兵发射与底盘体系须同时选择具体项，或均保持初始设置以仅同步哨兵控制。", true);
                return;
            }
            ApplyPerformance(new PerformanceSelectionState(shooter, chassis, sentry));
            return;
        }
        if (isHeavy)
        {
            var heavyProfile = Math.Clamp(_perfShooter.Selected, 0, 2);
            ApplyPerformance(new PerformanceSelectionState(heavyProfile, 0, sentry));
            return;
        }
        ApplyPerformance(new PerformanceSelectionState(0, 0, sentry));
    }

    internal bool ApplyPerformance(PerformanceSelectionState selection)
    {
        if (Ctx.RunCommand(c => c.SendPerformanceSelection(selection.Shooter, selection.Chassis, selection.SentryControl)))
        {
            _performanceDraftDirty = false;
            ShowPerformanceSelection(selection);
            return true;
        }
        return false;
    }
}
