using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// MQTT connection, team tactical sync, multi-client relay, and commander permission page.
/// </summary>
public sealed partial class NetworkMultiClientSettingsPage : SettingsPageBase
{
    public override string PageId => "network";
    public override string NavTitle => "网络与多端";
    public override string NavSubtitle => "官方 MQTT 与队内协同扩展";

    private CheckButton _mqttEnabled = null!;
    private LineEdit _mqttHost = null!;
    private LineEdit _mqttPort = null!;
    private OptionButton _mqttRadarFormat = null!;
    private OptionButton _teamSyncMode = null!;

    private VBoxContainer _lanHubGroup = null!;
    private LineEdit _lanHubHost = null!;
    private LineEdit _lanHubPort = null!;
    private CheckButton _lanHubIsHost = null!;

    private OptionButton _clientRoleChoice = null!;
    private bool _mqttNetworkErrorPending;
    private LineEdit _relayHost = null!;
    private LineEdit _relayPort = null!;
    private Label _relayStatus = null!;
    private CheckButton _isCommanderToggle = null!;
    private CheckButton _commanderOnlyBroadcastToggle = null!;

    public OptionButton ClientRoleChoice => _clientRoleChoice;
    public LineEdit RelayPortEdit => _relayPort;
    public Label RelayStatusLabel => _relayStatus;
    public OptionButton TeamSyncModeChoice => _teamSyncMode;
    public LineEdit MqttHostEdit => _mqttHost;

    public override Control? GetInitialFocusControl() => _mqttEnabled;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: MQTT & Team Sync
        var (_, left) = SettingsUiBuilder.CreateCard(columns, "MQTT 通信与跨车协同", "区分官方比赛服务器连接与队内格式兼容/跨车同步扩展");

        SettingsUiBuilder.CreateSectionLabel(left, "官方基础配置 · 比赛服务器", UiKit.Cyan);

        _mqttEnabled = SettingsUiBuilder.CreateToggle(left, "启用 MQTT 实时通信", OnMqttEnabledToggled);

        var mqttRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        mqttRow.AddThemeConstantOverride("separation", 10);
        left.AddChild(mqttRow);

        _mqttHost = SettingsUiBuilder.CreateLineEdit(mqttRow, "192.168.12.1", () => ApplyMqttNetworkFields());
        _mqttHost.SizeFlagsStretchRatio = 0.7f;
        _mqttPort = SettingsUiBuilder.CreateLineEdit(mqttRow, "3333", () => ApplyMqttNetworkFields());
        _mqttPort.SizeFlagsStretchRatio = 0.3f;

        SettingsUiBuilder.CreateSectionLabel(left, "队内自定义扩展 · 格式与跨车同步", UiKit.Gold);

        _mqttRadarFormat = SettingsUiBuilder.CreateChoice(
            left,
            new[] { "嵌套格式（官方默认）", "扁平格式（旧版兼容）" },
            OnSelectRadarFormat);
        SettingsUiBuilder.CreateLabeledRow(left, "雷达线格式", _mqttRadarFormat, 124f);

        _teamSyncMode = SettingsUiBuilder.CreateChoice(
            left,
            new[] { "关闭", "官方地图标记 (MapClick)", "队内局域网 (LanHub)" },
            OnSelectTeamSyncMode);
        SettingsUiBuilder.CreateLabeledRow(left, "跨车战术协同", _teamSyncMode, 124f);

        _lanHubGroup = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Visible = false,
        };
        _lanHubGroup.AddThemeConstantOverride("separation", 8);
        left.AddChild(_lanHubGroup);

        var lanRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        lanRow.AddThemeConstantOverride("separation", 10);
        _lanHubGroup.AddChild(lanRow);

        _lanHubHost = SettingsUiBuilder.CreateLineEdit(lanRow, "127.0.0.1", ApplyLanHubFields, compact: true);
        _lanHubHost.SizeFlagsStretchRatio = 0.7f;
        _lanHubPort = SettingsUiBuilder.CreateLineEdit(lanRow, "13334", ApplyLanHubFields, compact: true);
        _lanHubPort.SizeFlagsStretchRatio = 0.3f;
        _lanHubIsHost = SettingsUiBuilder.CreateToggle(
            _lanHubGroup,
            "本机作为队内 LanHub 主机",
            pressed => UpdateSetting(cfg => cfg.LanHubIsHost = pressed),
            fontSize: 15);

        // Right card: Multi-client relay & Commander permissions
        var (_, right) = SettingsUiBuilder.CreateCard(columns, "多端中继与指挥手 · 队内扩展", "【队内自定义扩展】用于多屏观战调试与全队标记权限管控，不影响官方单机连接");

        _clientRoleChoice = SettingsUiBuilder.CreateChoice(
            right,
            new[] { "单机独立（默认）", "主控主机（转发遥测）", "副屏从机（接收转发）" },
            OnSelectClientRole);
        SettingsUiBuilder.CreateLabeledRow(right, "客户端角色", _clientRoleChoice, 112f);

        var relayRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        relayRow.AddThemeConstantOverride("separation", 10);
        right.AddChild(relayRow);

        _relayHost = SettingsUiBuilder.CreateLineEdit(relayRow, "127.0.0.1", ApplyRelayFields);
        _relayHost.SizeFlagsStretchRatio = 0.68f;
        _relayPort = SettingsUiBuilder.CreateLineEdit(relayRow, "13333", ApplyRelayFields);
        _relayPort.SizeFlagsStretchRatio = 0.32f;

        var statusBox = SettingsUiBuilder.CreateStatusBox(right, 70f);
        _relayStatus = new Label
        {
            Text = string.Empty,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ClipText = true,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _relayStatus.AddThemeFontOverride("font", UiKit.Font());
        _relayStatus.AddThemeFontSizeOverride("font_size", 13);
        _relayStatus.AddThemeColorOverride("font_color", UiKit.Muted);
        _relayStatus.AddThemeConstantOverride("line_spacing", 2);
        statusBox.AddChild(_relayStatus);

        var divider = new ColorRect
        {
            Color = UiKit.Line,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        right.AddChild(divider);

        _isCommanderToggle = SettingsUiBuilder.CreateToggle(
            right,
            "本机设为队内指挥手终端",
            pressed => UpdateSetting(cfg => cfg.IsCommanderClient = pressed),
            fontSize: 16);
        _commanderOnlyBroadcastToggle = SettingsUiBuilder.CreateToggle(
            right,
            "仅指挥手可发起小地图全队广播",
            pressed => UpdateSetting(cfg => cfg.CommanderOnlyBroadcast = pressed),
            fontSize: 16);
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        _mqttEnabled.SetPressedNoSignal(cfg.MqttEnabled);
        if (!_mqttHost.HasFocus() && _mqttHost.Text != cfg.MqttHost)
        {
            _mqttHost.Text = cfg.MqttHost;
        }
        var mqttPortText = cfg.MqttPort.ToString();
        if (!_mqttPort.HasFocus() && _mqttPort.Text != mqttPortText)
        {
            _mqttPort.Text = mqttPortText;
        }
        UiKit.SelectOption(_mqttRadarFormat, Math.Max(Array.IndexOf(UserSettingsData.ValidRadarWireFormats, cfg.MqttRadarWireFormat), 0));
        UiKit.SelectOption(_teamSyncMode, (int)cfg.TeamSyncMode);

        _lanHubGroup.Visible = cfg.TeamSyncMode == TeamSyncMode.LanHub;
        if (!_lanHubHost.HasFocus() && _lanHubHost.Text != cfg.LanHubHost)
        {
            _lanHubHost.Text = cfg.LanHubHost;
        }
        var lanPortText = cfg.LanHubPort.ToString();
        if (!_lanHubPort.HasFocus() && _lanHubPort.Text != lanPortText)
        {
            _lanHubPort.Text = lanPortText;
        }
        _lanHubIsHost.SetPressedNoSignal(cfg.LanHubIsHost);

        UiKit.SelectOption(_clientRoleChoice, (int)cfg.ClientRole);
        var displayedHost = cfg.ClientRole == ClientRole.Primary ? "127.0.0.1" : cfg.RelayHost;
        if (!_relayHost.HasFocus() && _relayHost.Text != displayedHost)
        {
            _relayHost.Text = displayedHost;
        }
        var relayPortText = cfg.RelayPort.ToString();
        if (!_relayPort.HasFocus() && _relayPort.Text != relayPortText)
        {
            _relayPort.Text = relayPortText;
        }
        _relayHost.Editable = cfg.ClientRole == ClientRole.Secondary;
        _relayPort.Editable = cfg.ClientRole != ClientRole.Standalone;

        RefreshRelayStatus(cfg);

        _isCommanderToggle.SetPressedNoSignal(cfg.IsCommanderClient);
        _commanderOnlyBroadcastToggle.SetPressedNoSignal(cfg.CommanderOnlyBroadcast);
    }

    private void RefreshRelayStatus(UserSettingsData cfg)
    {
        var effectiveRole = Ctx.GetEffectiveRole?.Invoke() ?? cfg.ClientRole;
        var overrideSuffix = effectiveRole != cfg.ClientRole ? "（启动参数覆盖）" : string.Empty;
        string roleSummary;
        var statusColor = UiKit.Muted;
        switch (effectiveRole)
        {
            case ClientRole.Primary:
            {
                var relayState = Ctx.GetRelayState();
                var endpoint = Ctx.GetRelayListenEndpoint();
                if (string.IsNullOrWhiteSpace(endpoint))
                {
                    endpoint = $"127.0.0.1:{cfg.RelayPort}";
                }
                if (relayState == RelayRuntimeState.Listening)
                {
                    roleSummary = $"主控监听 {endpoint} · 副端 {Ctx.GetConnectedReplicas()}{overrideSuffix}";
                }
                else if (relayState == RelayRuntimeState.Failed)
                {
                    var err = Ctx.GetRelayError();
                    roleSummary = $"主控监听失败 ({endpoint})：{(string.IsNullOrWhiteSpace(err) ? "端口不可用" : err)}{overrideSuffix}";
                    statusColor = UiKit.Red;
                }
                else
                {
                    roleSummary = $"主控未监听 ({endpoint}){overrideSuffix}";
                    statusColor = UiKit.Gold;
                }
                break;
            }
            case ClientRole.Secondary:
                roleSummary = $"副屏连接 {cfg.RelayHost}:{cfg.RelayPort}{overrideSuffix}";
                break;
            default:
                roleSummary = $"单机模式 · 中继端口 {cfg.RelayPort}{overrideSuffix}";
                break;
        }

        var rawOwner = Ctx.GetCustomControlOwnerId();
        var ownerDisplay = string.IsNullOrWhiteSpace(rawOwner) ? "-" : rawOwner;
        _relayStatus.AddThemeColorOverride("font_color", statusColor);
        UiKit.SetLabelText(_relayStatus, $"会话 ID: {Ctx.GetLocalInstanceId()} · 控制权: {ownerDisplay}\n{roleSummary}");
    }

    private void OnMqttEnabledToggled(bool enabled)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        if (enabled && (_mqttNetworkErrorPending || !ApplyMqttNetworkFields()))
        {
            _mqttNetworkErrorPending = false;
            _mqttEnabled.SetPressedNoSignal(false);
            return;
        }
        _mqttNetworkErrorPending = false;
        settings.Current.MqttEnabled = enabled;
        Ctx.ScheduleSave();
    }

    private bool ApplyMqttNetworkFields()
    {
        if (IsSyncing)
        {
            return true;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return false;
        }
        var rawHost = _mqttHost.Text.Trim();
        var rawPortValid = int.TryParse(_mqttPort.Text.Trim(), out var parsedPort) && parsedPort is >= 1 and <= 65535;
        var allValid = UserSettingsData.IsValidHost(rawHost) && rawPortValid;
        _mqttNetworkErrorPending = !allValid;
        var changed = false;
        changed |= SettingsUiBuilder.TryApplyStringField(
            _mqttHost, settings.Current.MqttHost, UserSettingsData.IsValidHost,
            v => settings.Current.MqttHost = v, Ctx, "MQTT 服务器地址无效。");
        changed |= SettingsUiBuilder.TryApplyPortField(
            _mqttPort, settings.Current.MqttPort,
            v => settings.Current.MqttPort = v, Ctx, "MQTT 端口须在 1..65535。");

        if (changed)
        {
            Ctx.ScheduleSave();
        }
        return allValid;
    }

    private void OnSelectRadarFormat(long index)
    {
        if (IsSyncing || index < 0 || index >= UserSettingsData.ValidRadarWireFormats.Length)
        {
            return;
        }
        UpdateSetting(cfg => cfg.MqttRadarWireFormat = UserSettingsData.ValidRadarWireFormats[index]);
    }

    private void OnSelectTeamSyncMode(long index)
    {
        if (IsSyncing || index < 0 || index > (long)TeamSyncMode.LanHub)
        {
            return;
        }
        var mode = (TeamSyncMode)index;
        _lanHubGroup.Visible = mode == TeamSyncMode.LanHub;
        UpdateSetting(cfg => cfg.TeamSyncMode = mode);
    }

    private void ApplyLanHubFields()
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var changed = false;
        changed |= SettingsUiBuilder.TryApplyStringField(
            _lanHubHost, settings.Current.LanHubHost, UserSettingsData.IsValidHost,
            v => settings.Current.LanHubHost = v, Ctx, "LanHub 主机地址无效。");
        changed |= SettingsUiBuilder.TryApplyPortField(
            _lanHubPort, settings.Current.LanHubPort,
            v => settings.Current.LanHubPort = v, Ctx, "LanHub 端口须在 1..65535。");

        if (changed)
        {
            Ctx.ScheduleSave();
        }
    }

    private void OnSelectClientRole(long index)
    {
        if (IsSyncing || index < 0 || index > (long)ClientRole.Secondary)
        {
            return;
        }
        var role = (ClientRole)index;
        _relayHost.Editable = role == ClientRole.Secondary;
        _relayPort.Editable = role != ClientRole.Standalone;
        UpdateSetting(cfg =>
        {
            cfg.ClientRole = role;
            if (role == ClientRole.Primary)
            {
                _relayHost.Text = "127.0.0.1";
            }
            else if (_relayHost.Text != cfg.RelayHost)
            {
                _relayHost.Text = cfg.RelayHost;
            }
        });
    }

    private void ApplyRelayFields()
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var changed = false;
        if (settings.Current.ClientRole == ClientRole.Secondary)
        {
            changed |= SettingsUiBuilder.TryApplyStringField(
                _relayHost, settings.Current.RelayHost, UserSettingsData.IsValidHost,
                v => settings.Current.RelayHost = v, Ctx, "中继主机地址无效。");
        }
        changed |= SettingsUiBuilder.TryApplyPortField(
            _relayPort, settings.Current.RelayPort,
            v => settings.Current.RelayPort = v, Ctx, "中继端口须在 1..65535。");

        if (changed)
        {
            RefreshRelayStatus(settings.Current);
            Ctx.ScheduleSave();
        }
    }
}
