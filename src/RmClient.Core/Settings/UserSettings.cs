using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;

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

/// <summary>
/// Pure C# user preferences model. Loading these values never selects a real control link.
/// </summary>
public sealed class UserSettingsData
{
    public const int MinInputUplinkHz = 10;
    public const int MaxInputUplinkHz = 75;
    public const string VehicleSlotOverridePrefix = "vehicle_slot_override.";

    public static readonly string[] ValidVideoDecoders = { "auto", "cuda", "vaapi", "d3d11va", "software" };
    public static readonly string[] ValidVideoTransfers = { "auto", "yuv", "rgba", "gpu" };
    public static readonly string[] ValidRadarWireFormats = { "nested", "flat" };
    public static readonly string[] ValidClientRoles = { "standalone", "primary", "secondary" };
    public static readonly string[] ValidTeamSyncModes = { "off", "map_click", "lan_hub" };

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
    public bool ShowMinimap { get; set; } = true;
    public bool MinimapCollapsed { get; set; }
    public float MinimapPosX { get; set; } = -1f;
    public float MinimapPosY { get; set; } = -1f;
    public bool ShowCustomUi { get; set; } = true;
    public float Sensitivity { get; set; } = 36f;
    public float Volume { get; set; } = 50f;
    public float EffectVolume { get; set; } = 50f;
    public int FpsLimit { get; set; } = 60;
    public bool Fullscreen { get; set; }
    public bool ReverseVideo { get; set; }
    public string ControlSource { get; set; } = "官方客户端";

    public bool VideoEnabled { get; set; } = true;
    public int VideoPort { get; set; } = 3334;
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
    public Dictionary<string, string> VehicleSlotOverrides { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, HudElementLayout> HudLayouts { get; } = CreateDefaultHudLayouts();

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
        foreach (var (id, _) in HudElementIds.All)
        {
            GetHudLayout(id).Reset();
        }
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
        ShowCrosshair = ReadBool(raw, "show_crosshair", ShowCrosshair);
        ShowMinimap = ReadBool(raw, "show_minimap", ShowMinimap);
        MinimapCollapsed = ReadBool(raw, "minimap_collapsed", MinimapCollapsed);
        MinimapPosX = ReadFloat(raw, "minimap_pos_x", MinimapPosX, -1f, 3840f);
        MinimapPosY = ReadFloat(raw, "minimap_pos_y", MinimapPosY, -1f, 2160f);
        ShowCustomUi = ReadBool(raw, "show_custom_ui", ShowCustomUi);
        Sensitivity = ReadFloat(raw, "sensitivity", Sensitivity, 0f, 100f);
        Volume = ReadFloat(raw, "volume", Volume, 0f, 100f);
        EffectVolume = ReadFloat(raw, "effect_volume", EffectVolume, 0f, 100f);
        FpsLimit = ReadInt(raw, "fps_limit", FpsLimit, 0, 1000);
        Fullscreen = ReadBool(raw, "fullscreen", Fullscreen);
        ReverseVideo = ReadBool(raw, "reverse_video", ReverseVideo);

        if (raw.TryGetValue("control_source", out var sourceObj) && sourceObj is string sourceRaw)
        {
            var trimmed = sourceRaw.Trim();
            if (trimmed.Length > 0 && trimmed.Length <= 64)
            {
                ControlSource = trimmed;
            }
        }

        VideoEnabled = ReadBool(raw, "video_enabled", VideoEnabled);
        VideoPort = ReadInt(raw, "video_port", VideoPort, 1, 65535);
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
        MqttPort = ReadInt(raw, "mqtt_port", MqttPort, 1, 65535);
        MqttClientId = ReadClientId(raw, "mqtt_client_id", MqttClientId);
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
            ["show_minimap"] = ShowMinimap,
            ["minimap_collapsed"] = MinimapCollapsed,
            ["minimap_pos_x"] = MinimapPosX,
            ["minimap_pos_y"] = MinimapPosY,
            ["show_custom_ui"] = ShowCustomUi,
            ["sensitivity"] = Sensitivity,
            ["volume"] = Volume,
            ["effect_volume"] = EffectVolume,
            ["fps_limit"] = FpsLimit,
            ["fullscreen"] = Fullscreen,
            ["reverse_video"] = ReverseVideo,
            ["control_source"] = ControlSource,
            ["video_enabled"] = VideoEnabled,
            ["video_port"] = VideoPort,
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
        };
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
            values[prefix + "dx"] = layout.OffsetX;
            values[prefix + "dy"] = layout.OffsetY;
            values[prefix + "scale"] = layout.Scale;
            values[prefix + "opacity"] = layout.Opacity;
            values[prefix + "visible"] = layout.Visible;
        }
        return values;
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
        return Uri.CheckHostName(trimmed) != UriHostNameType.Unknown;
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
            if (part.Length == 0 || !byte.TryParse(part, out _))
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

    private static string ReadChoice(IReadOnlyDictionary<string, object?> raw, string key, string fallback, string[] choices)
    {
        if (!raw.TryGetValue(key, out var val) || val is not string text)
        {
            return fallback;
        }
        return choices.Contains(text, StringComparer.Ordinal) ? text : fallback;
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

    private static string ReadClientId(IReadOnlyDictionary<string, object?> raw, string key, string fallback)
    {
        if (!raw.TryGetValue(key, out var val) || val is not string text)
        {
            return fallback;
        }
        var trimmed = text.Trim();
        return trimmed.Length > 0 && trimmed.Length <= 64 ? trimmed : fallback;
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
            return errorCode;
        }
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
