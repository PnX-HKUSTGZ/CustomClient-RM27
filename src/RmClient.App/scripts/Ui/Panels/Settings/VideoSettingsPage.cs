using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Video stream decoding, UDP network binding, and commander/aerial quick port switching page.
/// </summary>
public sealed partial class VideoSettingsPage : SettingsPageBase
{
    public override string PageId => "video";
    public override string NavTitle => "图传与解码";
    public override string NavSubtitle => "UDP 端口、硬解与快切";

    private CheckButton _videoEnabled = null!;
    private OptionButton _videoDecoder = null!;
    private OptionButton _videoTransfer = null!;
    private LineEdit _videoBindAddress = null!;
    private LineEdit _videoPort = null!;
    private LineEdit _videoSourceAddress = null!;
    private Label _videoStatus = null!;

    private LineEdit _commanderVideoPort = null!;
    private Button _switchVideoPortBtn = null!;
    private Label _commanderVideoStatus = null!;

    public override Control? GetInitialFocusControl() => _videoEnabled;

    protected override void BuildUi()
    {
        var columns = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        columns.AddThemeConstantOverride("separation", 16);
        AddChild(columns);

        // Left card: Decoder & UDP stream
        var (_, left) = SettingsUiBuilder.CreateCard(columns, "图传接收与解码", "配置本地 UDP 监听端口、硬解后端与 GPU/YUV 传输格式");

        _videoEnabled = SettingsUiBuilder.CreateToggle(left, "图传接收 · UDP", OnVideoEnabledToggled);

        _videoDecoder = SettingsUiBuilder.CreateChoice(
            left,
            new[] { "解码 · 自动（硬解优先）", "解码 · CUDA", "解码 · VAAPI (Linux)", "解码 · D3D11VA (Win)", "解码 · 软件" },
            OnSelectDecoder);
        SettingsUiBuilder.CreateLabeledRow(left, "解码器", _videoDecoder, 112f);

        _videoTransfer = SettingsUiBuilder.CreateChoice(
            left,
            new[] { "传输 · 自动", "传输 · YUV", "传输 · RGBA", "传输 · GPU 直通 (CUDA)" },
            OnSelectTransfer);
        SettingsUiBuilder.CreateLabeledRow(left, "传输格式", _videoTransfer, 112f);

        var netRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        netRow.AddThemeConstantOverride("separation", 10);
        left.AddChild(netRow);

        _videoBindAddress = SettingsUiBuilder.CreateLineEdit(netRow, "0.0.0.0", ApplyVideoNetworkFields);
        _videoBindAddress.SizeFlagsStretchRatio = 0.65f;
        _videoPort = SettingsUiBuilder.CreateLineEdit(netRow, "3334", ApplyVideoNetworkFields);
        _videoPort.SizeFlagsStretchRatio = 0.35f;

        SettingsUiBuilder.CreateHintLabel(left, "上方依次为：监听地址 (IPv4) / 机库 UDP 端口；下方可指定来源过滤 IPv4（留空接收任意来源）。");

        _videoSourceAddress = SettingsUiBuilder.CreateLineEdit(left, "来源过滤 IPv4（留空不限）", ApplyVideoNetworkFields);

        var statusBox = SettingsUiBuilder.CreateStatusBox(left, 64f);
        _videoStatus = new Label
        {
            Text = string.Empty,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ClipText = true,
        };
        _videoStatus.AddThemeFontOverride("font", UiKit.Font());
        _videoStatus.AddThemeFontSizeOverride("font_size", 13);
        _videoStatus.AddThemeColorOverride("font_color", UiKit.Muted);
        statusBox.AddChild(_videoStatus);

        // Right card: Commander / Aerial quick port switch
        var (_, right) = SettingsUiBuilder.CreateCard(columns, "指挥手 / 空中系统图传快切", "用于在常规机库端口与空中系统备用端口之间一键切换");

        _commanderVideoPort = SettingsUiBuilder.CreateLineEdit(
            right,
            UserSettingsData.DefaultCommanderVideoPort.ToString(),
            ApplyCommanderVideoPortField);
        SettingsUiBuilder.CreateLabeledRow(right, "备用图传端口", _commanderVideoPort, 128f);

        _switchVideoPortBtn = SettingsUiBuilder.CreateActionButton(right, "一键切换机库 / 空中系统图传端口", OnSwitchCommanderVideoPort, primary: true);

        var cmdStatusBox = SettingsUiBuilder.CreateStatusBox(right, 86f);
        _commanderVideoStatus = new Label
        {
            Text = string.Empty,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            ClipText = true,
        };
        _commanderVideoStatus.AddThemeFontOverride("font", UiKit.Font());
        _commanderVideoStatus.AddThemeFontSizeOverride("font_size", 14);
        _commanderVideoStatus.AddThemeColorOverride("font_color", UiKit.Muted);
        _commanderVideoStatus.AddThemeConstantOverride("line_spacing", 3);
        cmdStatusBox.AddChild(_commanderVideoStatus);

        var spacer = new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        right.AddChild(spacer);
    }

    protected override void SyncUi(UserSettingsData cfg, MatchState state)
    {
        _videoEnabled.SetPressedNoSignal(cfg.VideoEnabled);
        UiKit.SelectOption(_videoDecoder, Math.Max(Array.IndexOf(UserSettingsData.ValidVideoDecoders, cfg.VideoDecoder), 0));
        UiKit.SelectOption(_videoTransfer, Math.Max(Array.IndexOf(UserSettingsData.ValidVideoTransfers, cfg.VideoTransfer), 0));

        if (!_videoBindAddress.HasFocus() && _videoBindAddress.Text != cfg.VideoBindAddress)
        {
            _videoBindAddress.Text = cfg.VideoBindAddress;
        }
        var portText = cfg.StandardVideoPort.ToString();
        if (!_videoPort.HasFocus() && _videoPort.Text != portText)
        {
            _videoPort.Text = portText;
        }
        if (!_videoSourceAddress.HasFocus() && _videoSourceAddress.Text != cfg.VideoSourceAddress)
        {
            _videoSourceAddress.Text = cfg.VideoSourceAddress;
        }

        ApplyVideoLinkState(cfg);
        RefreshVideoStatus(state.VideoLabel, cfg.VideoPort);

        var cmdPortText = cfg.CommanderVideoPort.ToString();
        if (!_commanderVideoPort.HasFocus() && _commanderVideoPort.Text != cmdPortText)
        {
            _commanderVideoPort.Text = cmdPortText;
        }

        RefreshCommanderVideoUi(cfg);
    }

    private void RefreshCommanderVideoUi(UserSettingsData cfg)
    {
        var roleLabel = cfg.IsCommanderClient ? "指挥手终端（拥有全队广播与图传快切权限）" : "普通操作手终端";
        var broadcastLabel = cfg.CommanderOnlyBroadcast ? "仅指挥手可全队广播" : "全员均可全队广播";
        UiKit.SetLabelText(
            _commanderVideoStatus,
            $"当前角色：{roleLabel}\n广播策略：{broadcastLabel}\n当前图传端口：UDP {cfg.VideoPort}（机库 {cfg.StandardVideoPort} / 备用 {cfg.CommanderVideoPort}）");

        _switchVideoPortBtn.Text = cfg.UseCommanderVideo
            ? $"切回机库图传端口 ({cfg.StandardVideoPort})"
            : $"切至空中系统图传端口 ({cfg.CommanderVideoPort})";
    }

    public void RefreshVideoStatus(string? videoLabel, int videoPort)
    {
        var label = videoLabel ?? string.Empty;
        var text = label.Contains("UDP", StringComparison.OrdinalIgnoreCase) || label.Contains("fps", StringComparison.OrdinalIgnoreCase)
            ? label
            : $"{label} · 配置端口 UDP {videoPort}";
        UiKit.SetLabelText(_videoStatus, text);
    }

    private void ApplyVideoLinkState(UserSettingsData cfg)
    {
        var enabled = cfg.VideoEnabled;
        _videoDecoder.Disabled = !enabled;
        _videoTransfer.Disabled = !enabled;
        _videoBindAddress.Editable = enabled;
        _videoPort.Editable = enabled;
        _videoSourceAddress.Editable = enabled;

        var cudaSelected = string.Equals(cfg.VideoDecoder, "cuda", StringComparison.Ordinal);
        _videoTransfer.SetItemDisabled(3, !cudaSelected);
    }

    private void OnVideoEnabledToggled(bool enabled)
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
        settings.Current.VideoEnabled = enabled;
        ApplyVideoLinkState(settings.Current);
        Ctx.ScheduleSave();
    }

    private void OnSelectDecoder(long index)
    {
        if (IsSyncing || index < 0 || index >= UserSettingsData.ValidVideoDecoders.Length)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var cfg = settings.Current;
        cfg.VideoDecoder = UserSettingsData.ValidVideoDecoders[index];
        if (cfg.VideoTransfer == "gpu" && cfg.VideoDecoder != "cuda")
        {
            cfg.VideoTransfer = "auto";
            UiKit.SelectOption(_videoTransfer, 0);
        }
        ApplyVideoLinkState(cfg);
        Ctx.ScheduleSave();
    }

    private void OnSelectTransfer(long index)
    {
        if (IsSyncing || index < 0 || index >= UserSettingsData.ValidVideoTransfers.Length)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var cfg = settings.Current;
        var selected = UserSettingsData.ValidVideoTransfers[index];
        if (selected == "gpu" && cfg.VideoDecoder != "cuda")
        {
            UiKit.SelectOption(_videoTransfer, Math.Max(Array.IndexOf(UserSettingsData.ValidVideoTransfers, cfg.VideoTransfer), 0));
            Ctx.SetFeedback("GPU 直通需要明确选择 CUDA 解码器。", true);
            return;
        }
        cfg.VideoTransfer = selected;
        Ctx.ScheduleSave();
    }

    private void ApplyVideoNetworkFields()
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
            _videoBindAddress, settings.Current.VideoBindAddress, UserSettingsData.IsValidIpv4,
            v => settings.Current.VideoBindAddress = v, Ctx, "图传监听地址须为有效 IPv4（如 0.0.0.0）。");
        changed |= SettingsUiBuilder.TryApplyPortField(
            _videoPort, settings.Current.StandardVideoPort,
            v => settings.Current.StandardVideoPort = v, Ctx, "机库图传 UDP 端口须在 1..65535。");
        changed |= SettingsUiBuilder.TryApplyStringField(
            _videoSourceAddress, settings.Current.VideoSourceAddress,
            s => string.IsNullOrEmpty(s) || UserSettingsData.IsValidIpv4(s),
            v => settings.Current.VideoSourceAddress = v, Ctx, "图传来源过滤地址须为空或有效 IPv4。");

        if (changed)
        {
            RefreshCommanderVideoUi(settings.Current);
            Ctx.ScheduleSave();
        }
    }

    private void ApplyCommanderVideoPortField()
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
        if (SettingsUiBuilder.TryApplyPortField(
            _commanderVideoPort, settings.Current.CommanderVideoPort,
            v => settings.Current.CommanderVideoPort = v, Ctx, "指挥手备用图传端口须在 1..65535。"))
        {
            RefreshCommanderVideoUi(settings.Current);
            Ctx.ScheduleSave();
        }
    }

    private void OnSwitchCommanderVideoPort()
    {
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        var cfg = settings.Current;
        var nextPort = cfg.ToggleCommanderVideo();
        if (Ctx.GetStore() is { } store)
        {
            Sync(cfg, store.State);
        }
        Ctx.ScheduleSave();
        Ctx.FlushSave(true);
        Ctx.SetFeedback($"已切换图传端口至 UDP {nextPort}。", false);
    }
}
