using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RmClient.Core.Commands;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;
using RmClient.Core.State;

namespace RmClient.Core.Settings;

public sealed record VideoStreamConfig(
    int Port,
    string BindAddress,
    string SourceAddress,
    string Decoder,
    string Transfer);

public sealed record MqttConnectionConfig(
    bool Enabled,
    string Host,
    int Port,
    string ClientId,
    string RadarWireFormat);

public sealed record CustomStreamConfig(
    bool Enabled,
    bool ShowDropStats,
    int InputUplinkHz);

public enum ClientRole
{
    Standalone = 0,
    Primary = 1,
    Secondary = 2,
}

public enum TeamSyncMode
{
    Off = 0,
    MapClickMacro = 1,
    LanHub = 2,
}

public sealed record MultiClientConfig(
    ClientRole Role,
    string RelayHost,
    int RelayPort,
    TeamSyncMode TeamSyncMode,
    string LanHubHost = "127.0.0.1",
    int LanHubPort = 13334,
    bool LanHubIsHost = false);

public sealed class QuickMacroBinding
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Hotkey { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string ActionType { get; set; } = string.Empty;
    public int Param1 { get; set; }
    public int Param2 { get; set; }

    public QuickMacroBinding Clone() => new()
    {
        Id = Id,
        Name = Name,
        Hotkey = Hotkey,
        Enabled = Enabled,
        ActionType = ActionType,
        Param1 = Param1,
        Param2 = Param2,
    };
}

/// <summary>
/// Pure C# user preferences model. Loading these values never selects a real control link.
/// </summary>
public sealed class UserSettingsData
{
    public const int MinInputUplinkHz = 10;
    public const int MaxInputUplinkHz = 75;
    public const float MinSensitivity = 1f;
    public const float MaxSensitivity = 100f;
    public const string ControlSourceHybrid = "自定义终端";
    public const string ControlSourceHybridAlias = "键鼠+外设";
    public const string ControlSourceKeyboardMouseOnly = "仅键鼠";
    public const string ControlSourcePeripheralOnly = "仅自定义控制器";
    public const int DefaultCommanderVideoPort = 3335;
    public const string VehicleSlotOverridePrefix = "vehicle_slot_override.";
    public const string CustomHotkeyPrefix = "custom_hotkey.";
    public const string QuickMacrosRawKey = "quick_macros";

    public static readonly string[] ValidMacroActionTypes = { "purchase_ammo", "remote_exchange", "tactical_macro" };

    public static readonly HashSet<string> CombatControlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "W", "S", "A", "D", "Shift", "Ctrl", "Q", "E", "R", "F", "G", "Z", "X", "C", "V", "B",
    };

    public static bool IsCombatControlKey(string? canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical) || canonical.Contains('+', StringComparison.Ordinal))
        {
            return false;
        }
        var normalized = HotkeyRules.NormalizeKeyToken(canonical);
        return CombatControlKeys.Contains(normalized);
    }

    public static readonly (string ActionId, string DefaultKey, string DisplayName)[] DefaultHotkeyDefinitions =
    {
        ("settings", "P", "系统设置"),
        ("map", "M", "战术地图"),
        ("supply17", "O", "17mm 补给"),
        ("supply42", "I", "42mm 补给"),
        ("exchange", "H", "远程兑换"),
        ("rune", "U", "能量机关"),
        ("scoreboard", "Tab", "战况总览"),
        ("modules", "Quoteleft", "模块状态"),
        ("help", "F12", "按键帮助"),
        ("fullscreen", "F11", "切换全屏"),
        ("focus_macro", "F7", "一键集火宏"),
        ("settlement", "F8", "比赛结算"),
    };

    public static readonly string[] ValidVideoDecoders = { "auto", "cuda", "vaapi", "d3d11va", "software" };
    public static readonly string[] ValidVideoTransfers = { "auto", "yuv", "rgba", "gpu" };
    public static readonly string[] ValidRadarWireFormats = { "nested", "flat" };
    public static readonly string[] ValidControlSources =
    {
        ControlSourceHybrid,
        ControlSourceHybridAlias,
        ControlSourceKeyboardMouseOnly,
        ControlSourcePeripheralOnly,
    };

    public static string ClientRoleToCode(ClientRole role) => role switch
    {
        ClientRole.Primary => "primary",
        ClientRole.Secondary => "secondary",
        _ => "standalone",
    };

    public static bool TryParseClientRole(string? code, out ClientRole role)
    {
        switch (code?.Trim().ToLowerInvariant())
        {
            case "standalone":
                role = ClientRole.Standalone;
                return true;
            case "primary":
                role = ClientRole.Primary;
                return true;
            case "secondary":
                role = ClientRole.Secondary;
                return true;
            default:
                role = ClientRole.Standalone;
                return false;
        }
    }

    public static string TeamSyncModeToCode(TeamSyncMode mode) => mode switch
    {
        TeamSyncMode.MapClickMacro => "map_click",
        TeamSyncMode.LanHub => "lan_hub",
        _ => "off",
    };

    public static bool TryParseTeamSyncMode(string? code, out TeamSyncMode mode)
    {
        switch (code?.Trim().ToLowerInvariant())
        {
            case "off":
                mode = TeamSyncMode.Off;
                return true;
            case "map_click":
                mode = TeamSyncMode.MapClickMacro;
                return true;
            case "lan_hub":
                mode = TeamSyncMode.LanHub;
                return true;
            default:
                mode = TeamSyncMode.Off;
                return false;
        }
    }

    public bool ShowCrosshair { get; set; } = true;
    public bool ShowCrosshairHeatRing { get; set; } = true;
    public bool ShowMinimap { get; set; } = true;
    public bool MinimapCollapsed { get; set; }
    public bool ShowCustomUi { get; set; } = true;
    public float Sensitivity { get; set; } = 36f;
    public float Volume { get; set; } = 50f;
    public float EffectVolume { get; set; } = 50f;
    public bool VoiceHintsEnabled { get; set; } = true;
    public int FpsLimit { get; set; } = 60;
    public bool VSync { get; set; }
    public bool Fullscreen { get; set; }
    public bool ReverseVideo { get; set; }
    public string ControlSource { get; set; } = ControlSourceHybrid;

    public bool VideoEnabled { get; set; } = true;
    public int StandardVideoPort { get; set; } = 3334;
    public bool UseCommanderVideo { get; private set; }
    public int VideoPort
    {
        get => UseCommanderVideo ? CommanderVideoPort : StandardVideoPort;
        set
        {
            if (UseCommanderVideo) CommanderVideoPort = value;
            else StandardVideoPort = value;
        }
    }

    public int ToggleCommanderVideo()
    {
        UseCommanderVideo = !UseCommanderVideo;
        return VideoPort;
    }
    public string VideoBindAddress { get; set; } = "0.0.0.0";
    public string VideoSourceAddress { get; set; } = string.Empty;
    public string VideoDecoder { get; set; } = "auto";
    public string VideoTransfer { get; set; } = "auto";

    public bool MqttEnabled { get; set; }
    public string MqttHost { get; set; } = "192.168.12.1";
    public int MqttPort { get; set; } = 3333;
    public string MqttClientId { get; set; } = "3";
    public string MqttRadarWireFormat { get; set; } = "nested";

    public bool CustomStreamEnabled { get; set; } = true;
    public bool CustomStreamShowDropStats { get; set; }
    public int InputUplinkHz { get; set; } = 60;
    public ClientRole ClientRole { get; set; } = ClientRole.Standalone;
    public string RelayHost { get; set; } = "127.0.0.1";
    public int RelayPort { get; set; } = 13333;
    public TeamSyncMode TeamSyncMode { get; set; } = TeamSyncMode.Off;
    public string LanHubHost { get; set; } = "127.0.0.1";
    public int LanHubPort { get; set; } = 13334;
    public bool LanHubIsHost { get; set; }
    public bool IsCommanderClient { get; set; }
    public bool CommanderOnlyBroadcast { get; set; }
    public int CommanderVideoPort { get; set; } = DefaultCommanderVideoPort;
    public Dictionary<string, string> VehicleSlotOverrides { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> CustomHotkeys { get; } = CreateDefaultHotkeys();
    public List<QuickMacroBinding> QuickMacros { get; } = CreateDefaultQuickMacros();

    public Dictionary<string, HudElementLayout> HudLayouts { get; } = CreateDefaultHudLayouts();

    public static Dictionary<string, string> CreateDefaultHotkeys()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (actionId, defaultKey, _) in DefaultHotkeyDefinitions)
        {
            map[actionId] = defaultKey;
        }
        return map;
    }

    public static List<QuickMacroBinding> CreateDefaultQuickMacros() =>
    [
        new QuickMacroBinding
        {
            Id = "macro_ammo17_50",
            Name = "一键买50发17mm",
            Hotkey = "F2",
            Enabled = true,
            ActionType = "purchase_ammo",
            Param1 = 50,
            Param2 = 17,
        },
        new QuickMacroBinding
        {
            Id = "macro_ammo17_100",
            Name = "一键买100发17mm",
            Hotkey = "F3",
            Enabled = true,
            ActionType = "purchase_ammo",
            Param1 = 100,
            Param2 = 17,
        },
        new QuickMacroBinding
        {
            Id = "macro_ammo42_10",
            Name = "一键买10发42mm",
            Hotkey = "F4",
            Enabled = true,
            ActionType = "purchase_ammo",
            Param1 = 10,
            Param2 = 42,
        },
        new QuickMacroBinding
        {
            Id = "macro_remote_health",
            Name = "一键远程回血",
            Hotkey = "Alt+1",
            Enabled = false,
            ActionType = "remote_exchange",
            Param1 = (int)RemoteExchangeKind.Health,
            Param2 = 0,
        },
        new QuickMacroBinding
        {
            Id = "macro_remote_ammo",
            Name = "一键远程补弹",
            Hotkey = "Alt+2",
            Enabled = false,
            ActionType = "remote_exchange",
            Param1 = (int)RemoteExchangeKind.Ammo,
            Param2 = 0,
        },
    ];

    public string GetHotkey(string actionId)
    {
        if (CustomHotkeys.TryGetValue(actionId, out var key) && !string.IsNullOrWhiteSpace(key))
        {
            return key;
        }
        foreach (var (id, defaultKey, _) in DefaultHotkeyDefinitions)
        {
            if (string.Equals(id, actionId, StringComparison.Ordinal))
            {
                return defaultKey;
            }
        }
        return string.Empty;
    }

    public void ResetCustomHotkeys()
    {
        CustomHotkeys.Clear();
        foreach (var (actionId, defaultKey, _) in DefaultHotkeyDefinitions)
        {
            CustomHotkeys[actionId] = defaultKey;
        }
    }

    public void ResetQuickMacros()
    {
        QuickMacros.Clear();
        QuickMacros.AddRange(CreateDefaultQuickMacros());
    }

    public static Dictionary<string, HudElementLayout> CreateDefaultHudLayouts()
    {
        var map = new Dictionary<string, HudElementLayout>(StringComparer.Ordinal);
        foreach (var (id, _) in HudElementIds.All)
        {
            map[id] = new HudElementLayout();
        }
        return map;
    }

    public HudElementLayout GetHudLayout(string id)
    {
        if (!HudLayouts.TryGetValue(id, out var layout))
        {
            layout = new HudElementLayout();
            HudLayouts[id] = layout;
        }
        return layout;
    }

    public void ResetHudLayout(string id)
    {
        GetHudLayout(id).Reset();
    }

    public void ResetAllHudLayouts()
    {
        HudLayouts.Clear();
        foreach (var (id, _) in HudElementIds.All)
        {
            HudLayouts[id] = new HudElementLayout();
        }
    }

    public void ResetToDefaults()
    {
        ResetUiAndControlDefaults(clearOverrides: true);

        VideoEnabled = true;
        StandardVideoPort = 3334;
        UseCommanderVideo = false;
        CommanderVideoPort = DefaultCommanderVideoPort;
        VideoBindAddress = "0.0.0.0";
        VideoSourceAddress = string.Empty;
        VideoDecoder = "auto";
        VideoTransfer = "auto";

        MqttEnabled = false;
        MqttHost = "192.168.12.1";
        MqttPort = 3333;
        MqttClientId = "3";
        MqttRadarWireFormat = "nested";

        ClientRole = ClientRole.Standalone;
        RelayHost = "127.0.0.1";
        RelayPort = 13333;
        TeamSyncMode = TeamSyncMode.Off;
        LanHubHost = "127.0.0.1";
        LanHubPort = 13334;
        LanHubIsHost = false;
    }

    public void ResetUiAndControlDefaults(bool clearOverrides = true)
    {
        ShowCrosshair = true;
        ShowCrosshairHeatRing = true;
        ShowMinimap = true;
        MinimapCollapsed = false;
        ShowCustomUi = true;
        Sensitivity = 36f;
        Volume = 50f;
        EffectVolume = 50f;
        VoiceHintsEnabled = true;
        FpsLimit = 60;
        VSync = false;
        Fullscreen = false;
        ReverseVideo = false;
        ControlSource = ControlSourceHybrid;
        UseCommanderVideo = false;

        CustomStreamEnabled = true;
        CustomStreamShowDropStats = false;
        InputUplinkHz = 60;
        IsCommanderClient = false;
        CommanderOnlyBroadcast = false;

        if (clearOverrides)
        {
            VehicleSlotOverrides.Clear();
        }
        ResetCustomHotkeys();
        ResetQuickMacros();
        ResetAllHudLayouts();
    }

    public VideoStreamConfig ToVideoConfig() => new(
        VideoPort,
        VideoBindAddress,
        VideoSourceAddress,
        VideoDecoder,
        VideoTransfer);

    public MqttConnectionConfig ToMqttConfig() => new(
        MqttEnabled,
        MqttHost,
        MqttPort,
        MqttClientId,
        MqttRadarWireFormat);

    public CustomStreamConfig ToCustomStreamConfig() => new(
        CustomStreamEnabled,
        CustomStreamShowDropStats,
        InputUplinkHz);

    public MultiClientConfig ToMultiClientConfig() => new(
        ClientRole,
        RelayHost,
        RelayPort,
        TeamSyncMode,
        LanHubHost,
        LanHubPort,
        LanHubIsHost);

    public void ApplyRawValues(IReadOnlyDictionary<string, object?> raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ShowCrosshair = ReadBool(raw, "show_crosshair", ShowCrosshair);
        ShowCrosshairHeatRing = ReadBool(raw, "show_crosshair_heat_ring", ShowCrosshairHeatRing);
        ShowMinimap = ReadBool(raw, "show_minimap", ShowMinimap);
        MinimapCollapsed = ReadBool(raw, "minimap_collapsed", MinimapCollapsed);
        ShowCustomUi = ReadBool(raw, "show_custom_ui", ShowCustomUi);
        Sensitivity = ReadFloat(raw, "sensitivity", Sensitivity, MinSensitivity, MaxSensitivity);
        Volume = ReadFloat(raw, "volume", Volume, 0f, 100f);
        EffectVolume = ReadFloat(raw, "effect_volume", EffectVolume, 0f, 100f);
        VoiceHintsEnabled = ReadBool(raw, "voice_hints_enabled", VoiceHintsEnabled);
        FpsLimit = ReadInt(raw, "fps_limit", FpsLimit, 0, 1000);
        VSync = ReadBool(raw, "vsync", VSync);
        Fullscreen = ReadBool(raw, "fullscreen", Fullscreen);
        ReverseVideo = ReadBool(raw, "reverse_video", ReverseVideo);
        ControlSource = ReadChoice(raw, "control_source", ControlSource, ValidControlSources);

        VideoEnabled = ReadBool(raw, "video_enabled", VideoEnabled);
        CommanderVideoPort = ReadPort(raw, "commander_video_port", CommanderVideoPort);
        var legacyVideoPort = ReadPort(raw, "video_port", 0);
        if (legacyVideoPort != 0)
        {
            // Older settings kept only the active port. Recover the standard port when available.
            UseCommanderVideo = legacyVideoPort == CommanderVideoPort;
            if (!UseCommanderVideo) StandardVideoPort = legacyVideoPort;
        }
        UseCommanderVideo = ReadBool(raw, "use_commander_video", UseCommanderVideo);
        StandardVideoPort = ReadPort(raw, "standard_video_port", StandardVideoPort);
        VideoBindAddress = ReadIpv4(raw, "video_bind_address", VideoBindAddress, allowEmpty: false);
        VideoSourceAddress = ReadIpv4(raw, "video_source_address", VideoSourceAddress, allowEmpty: true);
        VideoDecoder = ReadChoice(raw, "video_decoder", VideoDecoder, ValidVideoDecoders);
        VideoTransfer = ReadChoice(raw, "video_transfer", VideoTransfer, ValidVideoTransfers);
        if (VideoTransfer == "gpu" && VideoDecoder != "cuda")
        {
            VideoTransfer = "auto";
        }

        MqttEnabled = ReadBool(raw, "mqtt_enabled", MqttEnabled);
        MqttHost = ReadHost(raw, "mqtt_host", MqttHost);
        MqttPort = ReadPort(raw, "mqtt_port", MqttPort);
        if (raw.TryGetValue("mqtt_client_id", out var clientId))
        {
            if (clientId is string text && LiveScenario.TryParseClientId(text, out _, out _))
            {
                MqttClientId = text.Trim();
            }
            else
            {
                // Never auto-connect as a different robot after a bad profile import.
                MqttEnabled = false;
            }
        }
        MqttRadarWireFormat = ReadChoice(raw, "mqtt_radar_wire_format", MqttRadarWireFormat, ValidRadarWireFormats);

        CustomStreamEnabled = ReadBool(raw, "custom_stream_enabled", CustomStreamEnabled);
        CustomStreamShowDropStats = ReadBool(raw, "custom_stream_show_drop_stats", CustomStreamShowDropStats);
        InputUplinkHz = ReadInt(raw, "input_uplink_hz", InputUplinkHz, MinInputUplinkHz, MaxInputUplinkHz);

        if (raw.TryGetValue("client_role", out var roleObj) && roleObj is string roleRaw && TryParseClientRole(roleRaw, out var parsedRole))
        {
            ClientRole = parsedRole;
        }
        RelayHost = ReadHost(raw, "relay_host", RelayHost);
        RelayPort = ReadPort(raw, "relay_port", RelayPort);
        if (raw.TryGetValue("team_sync_mode", out var syncObj) && syncObj is string syncRaw && TryParseTeamSyncMode(syncRaw, out var parsedSyncMode))
        {
            TeamSyncMode = parsedSyncMode;
        }
        LanHubHost = ReadHost(raw, "lan_hub_host", LanHubHost);
        LanHubPort = ReadPort(raw, "lan_hub_port", LanHubPort);
        LanHubIsHost = ReadBool(raw, "lan_hub_is_host", LanHubIsHost);
        IsCommanderClient = ReadBool(raw, "is_commander_client", IsCommanderClient);
        CommanderOnlyBroadcast = ReadBool(raw, "commander_only_broadcast", CommanderOnlyBroadcast);

        ApplyCustomHotkeys(raw);
        ApplyQuickMacros(raw);

        foreach (var pair in raw)
        {
            if (!pair.Key.StartsWith(VehicleSlotOverridePrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var slotKey = pair.Key[VehicleSlotOverridePrefix.Length..].Trim();
            if (slotKey.Length == 0 || slotKey.Length > 64)
            {
                continue;
            }
            if (pair.Value is string widgetRaw)
            {
                var trimmed = widgetRaw.Trim();
                if (trimmed.Length == 0)
                {
                    VehicleSlotOverrides.Remove(slotKey);
                }
                else if (trimmed.Length <= 64)
                {
                    VehicleSlotOverrides[slotKey] = trimmed;
                }
            }
        }

        foreach (var (id, _) in HudElementIds.All)
        {
            var layout = GetHudLayout(id);
            var prefix = $"hud_layout.{id}.";
            layout.OffsetX = ReadFloat(raw, prefix + "dx", layout.OffsetX, HudElementLayout.MinOffset, HudElementLayout.MaxOffset);
            layout.OffsetY = ReadFloat(raw, prefix + "dy", layout.OffsetY, HudElementLayout.MinOffset, HudElementLayout.MaxOffset);
            layout.Scale = ReadFloat(raw, prefix + "scale", layout.Scale, HudElementLayout.MinScale, HudElementLayout.MaxScale);
            layout.Opacity = ReadFloat(raw, prefix + "opacity", layout.Opacity, HudElementLayout.MinOpacity, HudElementLayout.MaxOpacity);
            layout.Visible = ReadBool(raw, prefix + "visible", layout.Visible);
        }
    }

    public Dictionary<string, object> ToRawValues()
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["show_crosshair"] = ShowCrosshair,
            ["show_crosshair_heat_ring"] = ShowCrosshairHeatRing,
            ["show_minimap"] = ShowMinimap,
            ["minimap_collapsed"] = MinimapCollapsed,
            ["show_custom_ui"] = ShowCustomUi,
            ["sensitivity"] = SanitizeFloat(Sensitivity, 36f, MinSensitivity, MaxSensitivity),
            ["volume"] = SanitizeFloat(Volume, 50f, 0f, 100f),
            ["effect_volume"] = SanitizeFloat(EffectVolume, 50f, 0f, 100f),
            ["voice_hints_enabled"] = VoiceHintsEnabled,
            ["fps_limit"] = Math.Clamp(FpsLimit, 0, 1000),
            ["vsync"] = VSync,
            ["fullscreen"] = Fullscreen,
            ["reverse_video"] = ReverseVideo,
            ["control_source"] = ValidControlSources.Contains(ControlSource, StringComparer.Ordinal) ? ControlSource : ControlSourceHybrid,
            ["video_enabled"] = VideoEnabled,
            ["video_port"] = VideoPort,
            ["standard_video_port"] = StandardVideoPort,
            ["use_commander_video"] = UseCommanderVideo,
            ["video_bind_address"] = VideoBindAddress,
            ["video_source_address"] = VideoSourceAddress,
            ["video_decoder"] = VideoDecoder,
            ["video_transfer"] = VideoTransfer,
            ["mqtt_enabled"] = MqttEnabled,
            ["mqtt_host"] = MqttHost,
            ["mqtt_port"] = MqttPort,
            ["mqtt_client_id"] = MqttClientId,
            ["mqtt_radar_wire_format"] = MqttRadarWireFormat,
            ["custom_stream_enabled"] = CustomStreamEnabled,
            ["custom_stream_show_drop_stats"] = CustomStreamShowDropStats,
            ["input_uplink_hz"] = InputUplinkHz,
            ["client_role"] = ClientRoleToCode(ClientRole),
            ["relay_host"] = RelayHost,
            ["relay_port"] = RelayPort,
            ["team_sync_mode"] = TeamSyncModeToCode(TeamSyncMode),
            ["lan_hub_host"] = LanHubHost,
            ["lan_hub_port"] = LanHubPort,
            ["lan_hub_is_host"] = LanHubIsHost,
            ["is_commander_client"] = IsCommanderClient,
            ["commander_only_broadcast"] = CommanderOnlyBroadcast,
            ["commander_video_port"] = CommanderVideoPort,
            [QuickMacrosRawKey] = JsonSerializer.Serialize(QuickMacros),
        };
        foreach (var pair in CustomHotkeys)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                values[CustomHotkeyPrefix + pair.Key] = pair.Value.Trim();
            }
        }
        foreach (var pair in VehicleSlotOverrides)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                values[VehicleSlotOverridePrefix + pair.Key] = pair.Value;
            }
        }
        foreach (var (id, _) in HudElementIds.All)
        {
            var layout = GetHudLayout(id);
            var prefix = $"hud_layout.{id}.";
            values[prefix + "dx"] = SanitizeFloat(layout.OffsetX, 0f, HudElementLayout.MinOffset, HudElementLayout.MaxOffset);
            values[prefix + "dy"] = SanitizeFloat(layout.OffsetY, 0f, HudElementLayout.MinOffset, HudElementLayout.MaxOffset);
            values[prefix + "scale"] = SanitizeFloat(layout.Scale, 1f, HudElementLayout.MinScale, HudElementLayout.MaxScale);
            values[prefix + "opacity"] = SanitizeFloat(layout.Opacity, 1f, HudElementLayout.MinOpacity, HudElementLayout.MaxOpacity);
            values[prefix + "visible"] = layout.Visible;
        }
        return values;
    }

    private void ApplyCustomHotkeys(IReadOnlyDictionary<string, object?> raw)
    {
        var requested = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw)
        {
            if (!pair.Key.StartsWith(CustomHotkeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var actionId = pair.Key[CustomHotkeyPrefix.Length..].Trim();
            if (actionId.Length == 0 || actionId.Length > 64 || !CustomHotkeys.ContainsKey(actionId))
            {
                continue;
            }
            if (pair.Value is not string keyRaw)
            {
                continue;
            }
            var normalized = HotkeyRules.NormalizeCanonical(keyRaw);
            if (!HotkeyRules.IsDisallowedKey(normalized))
            {
                requested[actionId] = normalized;
            }
        }

        if (requested.Count == 0)
        {
            return;
        }

        // Preserve untouched bindings first so explicit overrides cannot steal an existing action's key,
        // while allowing two actions explicitly swapped in the same config (e.g. settings=M, map=P).
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (actionId, _, _) in DefaultHotkeyDefinitions)
        {
            if (requested.ContainsKey(actionId))
            {
                continue;
            }
            var existing = HotkeyRules.NormalizeCanonical(GetHotkey(actionId));
            if (existing.Length > 0)
            {
                usedKeys.Add(existing);
            }
        }

        var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (actionId, _, _) in DefaultHotkeyDefinitions)
        {
            if (!requested.TryGetValue(actionId, out var candidate))
            {
                continue;
            }
            if (usedKeys.Add(candidate))
            {
                accepted[actionId] = candidate;
            }
        }

        foreach (var (actionId, key) in accepted)
        {
            CustomHotkeys[actionId] = key;
        }

        // Keep enabled quick macros conflict-free against the resulting panel hotkeys.
        foreach (var macro in QuickMacros)
        {
            if (!macro.Enabled || string.IsNullOrWhiteSpace(macro.Hotkey))
            {
                continue;
            }
            if (HotkeyRules.FindConflict(this, macro.Hotkey, excludeMacroId: macro.Id) is not null)
            {
                macro.Enabled = false;
            }
        }
    }

    private void ApplyQuickMacros(IReadOnlyDictionary<string, object?> raw)
    {
        if (!raw.TryGetValue(QuickMacrosRawKey, out var macrosObj) || macrosObj is null)
        {
            return;
        }

        List<QuickMacroBinding>? candidate = null;
        if (macrosObj is string macrosJson)
        {
            try
            {
                candidate = JsonSerializer.Deserialize<List<QuickMacroBinding>>(macrosJson);
            }
            catch (JsonException)
            {
                return;
            }
        }
        else if (macrosObj is IEnumerable<QuickMacroBinding> list)
        {
            candidate = list.Where(m => m is not null).Select(m => m.Clone()).ToList();
        }

        if (candidate is null)
        {
            return;
        }

        var sanitized = new List<QuickMacroBinding>(Math.Min(candidate.Count, 64));
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (actionId, _, _) in DefaultHotkeyDefinitions)
        {
            var bound = HotkeyRules.NormalizeCanonical(GetHotkey(actionId));
            if (bound.Length > 0)
            {
                usedKeys.Add(bound);
            }
        }

        foreach (var item in candidate)
        {
            if (sanitized.Count >= 64)
            {
                break;
            }
            if (TrySanitizeQuickMacro(item, out var clean) && seenIds.Add(clean.Id))
            {
                if (clean.Enabled && !string.IsNullOrWhiteSpace(clean.Hotkey))
                {
                    var normalized = HotkeyRules.NormalizeCanonical(clean.Hotkey);
                    if (!usedKeys.Add(normalized))
                    {
                        clean.Enabled = false;
                    }
                }
                sanitized.Add(clean);
            }
        }
        QuickMacros.Clear();
        QuickMacros.AddRange(sanitized);
    }

    private static bool TrySanitizeQuickMacro(QuickMacroBinding? raw, out QuickMacroBinding clean)
    {
        clean = new QuickMacroBinding();
        if (raw is null)
        {
            return false;
        }

        var id = raw.Id?.Trim() ?? string.Empty;
        var name = raw.Name?.Trim() ?? string.Empty;
        var hotkey = raw.Hotkey?.Trim() ?? string.Empty;
        var actionType = raw.ActionType?.Trim().ToLowerInvariant() ?? string.Empty;

        if (id.Length == 0 || id.Length > 64 || !ValidMacroActionTypes.Contains(actionType, StringComparer.Ordinal))
        {
            return false;
        }
        if (name.Length == 0)
        {
            name = id;
        }
        else if (name.Length > 64)
        {
            name = name[..64];
        }
        if (hotkey.Length > 64)
        {
            hotkey = hotkey[..64];
        }
        if (hotkey.Length > 0)
        {
            var normalizedHotkey = HotkeyRules.NormalizeCanonical(hotkey);
            hotkey = HotkeyRules.IsDisallowedKey(normalizedHotkey) ? string.Empty : normalizedHotkey;
        }

        var param1 = raw.Param1;
        var param2 = raw.Param2;
        switch (actionType)
        {
            case "purchase_ammo":
                if (param2 is not (17 or 42))
                {
                    return false;
                }
                param1 = Math.Clamp(param1, 1, TerminalCommands.MaxPurchaseAmount);
                if (param2 == 17 && param1 % 10 != 0)
                {
                    param1 = Math.Clamp(((param1 + 5) / 10) * 10, 10, TerminalCommands.MaxPurchaseAmount);
                }
                break;
            case "remote_exchange":
                if (!Enum.IsDefined(typeof(RemoteExchangeKind), param1))
                {
                    return false;
                }
                param2 = 0;
                break;
            case "tactical_macro":
                if (param1 < 0 || param1 > byte.MaxValue
                    || !Enum.IsDefined(typeof(TacticalMacroKind), (byte)param1)
                    || (TacticalMacroKind)param1 == TacticalMacroKind.None)
                {
                    return false;
                }
                param2 = Math.Clamp(param2, 0, 255);
                break;
        }

        clean = new QuickMacroBinding
        {
            Id = id,
            Name = name,
            Hotkey = hotkey,
            Enabled = raw.Enabled,
            ActionType = actionType,
            Param1 = param1,
            Param2 = param2,
        };
        return true;
    }

    public static bool IsValidHost(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 255)
        {
            return false;
        }
        var trimmed = text.Trim();
        if (IsValidIpv4(trimmed))
        {
            return true;
        }
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || ch == ':' || ch == '/' || ch == '\\')
            {
                return false;
            }
        }
        return Uri.CheckHostName(trimmed) == UriHostNameType.Dns;
    }

    public static bool IsValidIpv4(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains(':'))
        {
            return false;
        }
        var parts = text.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }
        foreach (var part in parts)
        {
            if (part.Length == 0
                || (part.Length > 1 && part[0] == '0')
                || !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }
        return IPAddress.TryParse(text, out var address)
               && address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, object?> raw, string key, bool fallback)
    {
        return raw.TryGetValue(key, out var val) && val is bool b ? b : fallback;
    }

    private static float ReadFloat(IReadOnlyDictionary<string, object?> raw, string key, float fallback, float min, float max)
    {
        if (!raw.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        float numeric;
        switch (val)
        {
            case float f:
                numeric = f;
                break;
            case double d:
                numeric = (float)d;
                break;
            case int i:
                numeric = i;
                break;
            case long l:
                numeric = l;
                break;
            default:
                return fallback;
        }
        return float.IsFinite(numeric) ? Math.Clamp(numeric, min, max) : fallback;
    }

    private static int ReadInt(IReadOnlyDictionary<string, object?> raw, string key, int fallback, int min, int max)
    {
        if (!raw.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            int i => Math.Clamp(i, min, max),
            long l => (int)Math.Clamp(l, min, max),
            _ => fallback,
        };
    }

    private static string ReadIpv4(IReadOnlyDictionary<string, object?> raw, string key, string fallback, bool allowEmpty)
    {
        if (!raw.TryGetValue(key, out var val) || val is not string text)
        {
            return fallback;
        }
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return allowEmpty ? string.Empty : fallback;
        }
        return IsValidIpv4(trimmed) ? trimmed : fallback;
    }

    private static float SanitizeFloat(float value, float fallback, float min, float max) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string ReadChoice(IReadOnlyDictionary<string, object?> raw, string key, string fallback, string[] choices)
    {
        if (!raw.TryGetValue(key, out var val) || val is not string text)
        {
            return fallback;
        }
        var trimmed = text.Trim();
        return choices.Contains(trimmed, StringComparer.Ordinal) ? trimmed : fallback;
    }

    private static string ReadHost(IReadOnlyDictionary<string, object?> raw, string key, string fallback)
    {
        if (!raw.TryGetValue(key, out var val) || val is not string text)
        {
            return fallback;
        }
        var trimmed = text.Trim();
        return IsValidHost(trimmed) ? trimmed : fallback;
    }

    private static int ReadPort(IReadOnlyDictionary<string, object?> raw, string key, int fallback)
    {
        if (!raw.TryGetValue(key, out var val) || val is null)
        {
            return fallback;
        }
        return val switch
        {
            int i when i is >= 1 and <= 65535 => i,
            long l when l is >= 1 and <= 65535 => (int)l,
            _ => fallback,
        };
    }

}

public interface ISettingsRepository
{
    bool TryLoad(out Dictionary<string, object?> values, out int errorCode);
    int Save(IReadOnlyDictionary<string, object> values);
}

public sealed class InMemorySettingsRepository : ISettingsRepository
{
    private Dictionary<string, object?>? _stored;

    public bool TryLoad(out Dictionary<string, object?> values, out int errorCode)
    {
        if (_stored is null)
        {
            values = new Dictionary<string, object?>(StringComparer.Ordinal);
            errorCode = 7; // File not found equivalent.
            return false;
        }
        values = new Dictionary<string, object?>(_stored, StringComparer.Ordinal);
        errorCode = 0;
        return true;
    }

    public int Save(IReadOnlyDictionary<string, object> values)
    {
        _stored = values.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);
        return 0;
    }
}

public sealed class UserSettingsService
{
    private readonly IEventBus _bus;
    private readonly ISettingsRepository _repository;

    public UserSettingsData Current { get; } = new();

    public UserSettingsService(IEventBus bus, ISettingsRepository? repository = null)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _repository = repository ?? new InMemorySettingsRepository();
    }

    public int Load()
    {
        if (!_repository.TryLoad(out var raw, out var errorCode))
        {
            return errorCode != 0 ? errorCode : 7;
        }
        Current.ResetToDefaults();
        Current.ApplyRawValues(raw);
        NotifyChanged();
        return 0;
    }

    public int Save()
    {
        return _repository.Save(Current.ToRawValues());
    }

    public void NotifyChanged()
    {
        _bus.Publish(new SettingsChangedEvent(Current));
    }
}
