using System.Collections.Generic;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using Xunit;

namespace RmClient.Core.Tests;

public sealed class UserSettingsTests
{
    [Fact]
    public void ApplyRawValuesClampsAndSanitizesInvalidEntries()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["show_crosshair"] = false,
            ["sensitivity"] = 999f,
            ["volume"] = float.NaN,
            ["fps_limit"] = 5000,
            ["video_port"] = 70000,
            ["video_bind_address"] = "::1",
            ["video_source_address"] = "192.168.12.1",
            ["video_decoder"] = "software",
            ["video_transfer"] = "gpu", // Invalid with software decoder -> falls back to auto.
            ["control_source"] = "   ", // Empty -> keep previous.
        });

        Assert.False(data.ShowCrosshair);
        Assert.Equal(100f, data.Sensitivity);
        Assert.Equal(50f, data.Volume);
        Assert.Equal(1000, data.FpsLimit);
        Assert.Equal(65535, data.VideoPort);
        Assert.Equal("0.0.0.0", data.VideoBindAddress);
        Assert.Equal("192.168.12.1", data.VideoSourceAddress);
        Assert.Equal("software", data.VideoDecoder);
        Assert.Equal("auto", data.VideoTransfer);
        Assert.Equal("官方客户端", data.ControlSource);
    }

    [Fact]
    public void SettingsServicePersistsAndPublishesEvents()
    {
        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        var events = 0;
        using var sub = bus.Subscribe<SettingsChangedEvent>(_ => events++);

        // Missing file returns error without changing values.
        Assert.NotEqual(0, service.Load());
        Assert.Equal(0, events);

        service.Current.FpsLimit = 144;
        service.Current.VideoDecoder = "cuda";
        service.Current.VideoTransfer = "gpu";
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        Assert.Equal(144, reloaded.Current.FpsLimit);
        Assert.Equal("cuda", reloaded.Current.VideoDecoder);
        Assert.Equal("gpu", reloaded.Current.VideoTransfer);
        Assert.Equal(1, events);
    }

    [Fact]
    public void MqttSettingsPersistAndSanitizeInvalidValues()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["mqtt_enabled"] = true,
            ["mqtt_host"] = "localhost",
            ["mqtt_port"] = 13333,
            ["mqtt_client_id"] = "103",
            ["mqtt_radar_wire_format"] = "flat",
        });

        Assert.True(data.MqttEnabled);
        Assert.Equal("localhost", data.MqttHost);
        Assert.Equal(13333, data.MqttPort);
        Assert.Equal("103", data.MqttClientId);
        Assert.Equal("flat", data.MqttRadarWireFormat);

        // Invalid entries fall back to prior valid values (ports clamp to 1..65535 like VideoPort).
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["mqtt_host"] = "bad host:123",
            ["mqtt_port"] = 70000,
            ["mqtt_client_id"] = "   ",
            ["mqtt_radar_wire_format"] = "xml",
        });

        Assert.Equal("localhost", data.MqttHost);
        Assert.Equal(65535, data.MqttPort);
        Assert.Equal("103", data.MqttClientId);
        Assert.Equal("flat", data.MqttRadarWireFormat);

        // Linux VAAPI decoder persists cleanly and gpu transfer still falls back to auto unless decoder is cuda.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["video_decoder"] = "vaapi",
            ["video_transfer"] = "gpu",
        });
        Assert.Equal("vaapi", data.VideoDecoder);
        Assert.Equal("auto", data.VideoTransfer);

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.MqttEnabled = true;
        service.Current.MqttHost = "192.168.12.1";
        service.Current.MqttPort = 3333;
        service.Current.MqttClientId = "7";
        service.Current.MqttRadarWireFormat = "flat";
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        var cfg = reloaded.Current.ToMqttConfig();
        Assert.True(cfg.Enabled);
        Assert.Equal("192.168.12.1", cfg.Host);
        Assert.Equal(3333, cfg.Port);
        Assert.Equal("7", cfg.ClientId);
        Assert.Equal("flat", cfg.RadarWireFormat);
    }

    [Fact]
    public void HudLayoutsPersistClampAndResetCleanly()
    {
        var data = new UserSettingsData();
        Assert.Equal(10, HudElementIds.HudZones.Length);
        Assert.Equal(11, HudElementIds.PanelZones.Length);
        Assert.Equal(21, HudElementIds.All.Length);
        Assert.Equal(HudElementIds.PanelMap, HudElementIds.PanelIdToLayoutId("map"));
        Assert.True(HudElementIds.IsPanelZone(HudElementIds.PanelMap));
        Assert.False(HudElementIds.IsPanelZone(HudElementIds.TopBar));
        Assert.True(HudElementIds.TryLayoutIdToPanelId(HudElementIds.PanelMap, out var parsedPanelId));
        Assert.Equal("map", parsedPanelId);
        Assert.False(HudElementIds.TryLayoutIdToPanelId(HudElementIds.TopBar, out _));

        var raw = new Dictionary<string, object?>();
        foreach (var (id, _) in HudElementIds.All)
        {
            var prefix = $"hud_layout.{id}.";
            raw[prefix + "dx"] = 9999f;
            raw[prefix + "dy"] = -9999f;
            raw[prefix + "scale"] = 5.0f;
            raw[prefix + "opacity"] = 0.01f;
            raw[prefix + "visible"] = false;
        }
        data.ApplyRawValues(raw);

        foreach (var (id, _) in HudElementIds.All)
        {
            var layout = data.GetHudLayout(id);
            Assert.Equal(HudElementLayout.MaxOffset, layout.OffsetX);
            Assert.Equal(HudElementLayout.MinOffset, layout.OffsetY);
            Assert.Equal(HudElementLayout.MaxScale, layout.Scale);
            Assert.Equal(HudElementLayout.MinOpacity, layout.Opacity);
            Assert.False(layout.Visible);
        }

        // Verify lower scale clamp as well.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            [$"hud_layout.{HudElementIds.PanelMap}.scale"] = 0.10f,
            [$"hud_layout.{HudElementIds.PanelMap}.opacity"] = 1.50f,
        });
        Assert.Equal(HudElementLayout.MinScale, data.GetHudLayout(HudElementIds.PanelMap).Scale);
        Assert.Equal(HudElementLayout.MaxOpacity, data.GetHudLayout(HudElementIds.PanelMap).Opacity);

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        var redLayout = service.Current.GetHudLayout(HudElementIds.RedSquad);
        redLayout.OffsetX = 48f;
        redLayout.OffsetY = -32f;
        redLayout.Scale = 1.83f;
        redLayout.Opacity = 0.13f;
        redLayout.Visible = false;

        var mapLayout = service.Current.GetHudLayout(HudElementIds.PanelMap);
        mapLayout.OffsetX = -120f;
        mapLayout.OffsetY = 64f;
        mapLayout.Scale = 0.47f;
        mapLayout.Opacity = 0.27f;
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        var restored = reloaded.Current.GetHudLayout(HudElementIds.RedSquad);
        Assert.Equal(48f, restored.OffsetX);
        Assert.Equal(-32f, restored.OffsetY);
        Assert.Equal(1.83f, restored.Scale);
        Assert.Equal(0.13f, restored.Opacity);
        Assert.False(restored.Visible);

        var restoredMap = reloaded.Current.GetHudLayout(HudElementIds.PanelMap);
        Assert.Equal(-120f, restoredMap.OffsetX);
        Assert.Equal(64f, restoredMap.OffsetY);
        Assert.Equal(0.47f, restoredMap.Scale);
        Assert.Equal(0.27f, restoredMap.Opacity);

        reloaded.Current.ResetHudLayout(HudElementIds.RedSquad);
        Assert.Equal(0f, restored.OffsetX);
        Assert.Equal(0f, restored.OffsetY);
        Assert.Equal(1.0f, restored.Scale);
        Assert.Equal(1.0f, restored.Opacity);
        Assert.True(restored.Visible);

        reloaded.Current.GetHudLayout(HudElementIds.ModuleStatus).OffsetX = 120f;
        reloaded.Current.GetHudLayout(HudElementIds.MuzzleInfo).Visible = false;
        reloaded.Current.ResetAllHudLayouts();
        foreach (var (id, _) in HudElementIds.All)
        {
            var entry = reloaded.Current.GetHudLayout(id);
            Assert.Equal(0f, entry.OffsetX);
            Assert.Equal(0f, entry.OffsetY);
            Assert.Equal(1.0f, entry.Scale);
            Assert.Equal(1.0f, entry.Opacity);
            Assert.True(entry.Visible);
        }
    }

    [Fact]
    public void CustomStreamConfigAndVehicleSlotOverridesPersistAndClamp()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["custom_stream_enabled"] = false,
            ["custom_stream_show_drop_stats"] = true,
            ["input_uplink_hz"] = 120,
            ["vehicle_slot_override.3.upper_left"] = "vehicle.chassis_telemetry",
            ["vehicle_slot_override.1.upper_right"] = "vehicle.hero_lob",
        });

        Assert.False(data.CustomStreamEnabled);
        Assert.True(data.CustomStreamShowDropStats);
        Assert.Equal(UserSettingsData.MaxInputUplinkHz, data.InputUplinkHz);
        Assert.Equal("vehicle.chassis_telemetry", data.VehicleSlotOverrides["3.upper_left"]);
        Assert.Equal("vehicle.hero_lob", data.VehicleSlotOverrides["1.upper_right"]);

        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["input_uplink_hz"] = 2,
            ["vehicle_slot_override.3.upper_left"] = "   ",
        });
        Assert.Equal(UserSettingsData.MinInputUplinkHz, data.InputUplinkHz);
        Assert.False(data.VehicleSlotOverrides.ContainsKey("3.upper_left"));

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.CustomStreamEnabled = false;
        service.Current.CustomStreamShowDropStats = true;
        service.Current.InputUplinkHz = 50;
        service.Current.VehicleSlotOverrides["7.upper_right"] = "vehicle.sentry_nav";
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        var cfg = reloaded.Current.ToCustomStreamConfig();
        Assert.False(cfg.Enabled);
        Assert.True(cfg.ShowDropStats);
        Assert.Equal(50, cfg.InputUplinkHz);
        Assert.Equal("vehicle.sentry_nav", reloaded.Current.VehicleSlotOverrides["7.upper_right"]);
    }

    [Fact]
    public void MultiClientConfigPersistsAndFallsBackOnInvalidEntries()
    {
        var data = new UserSettingsData();
        var defaults = data.ToMultiClientConfig();
        Assert.Equal(ClientRole.Standalone, defaults.Role);
        Assert.Equal("127.0.0.1", defaults.RelayHost);
        Assert.Equal(13333, defaults.RelayPort);
        Assert.Equal(TeamSyncMode.Off, defaults.TeamSyncMode);

        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["client_role"] = "primary",
            ["relay_host"] = "localhost",
            ["relay_port"] = 14444,
            ["team_sync_mode"] = "lan_hub",
        });

        Assert.Equal(ClientRole.Primary, data.ClientRole);
        Assert.Equal("localhost", data.RelayHost);
        Assert.Equal(14444, data.RelayPort);
        Assert.Equal(TeamSyncMode.LanHub, data.TeamSyncMode);

        // Invalid entries fall back to prior valid values instead of accepting bad ports/hosts.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["client_role"] = "observer",
            ["relay_host"] = "bad host:14444",
            ["relay_port"] = 70000,
            ["team_sync_mode"] = "unknown_sync",
        });
        Assert.Equal(ClientRole.Primary, data.ClientRole);
        Assert.Equal("localhost", data.RelayHost);
        Assert.Equal(14444, data.RelayPort);
        Assert.Equal(TeamSyncMode.LanHub, data.TeamSyncMode);

        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["relay_port"] = 0,
        });
        Assert.Equal(14444, data.RelayPort);

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.ClientRole = ClientRole.Secondary;
        service.Current.RelayHost = "127.0.0.1";
        service.Current.RelayPort = 15555;
        service.Current.TeamSyncMode = TeamSyncMode.MapClickMacro;
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        var cfg = reloaded.Current.ToMultiClientConfig();
        Assert.Equal(ClientRole.Secondary, cfg.Role);
        Assert.Equal("127.0.0.1", cfg.RelayHost);
        Assert.Equal(15555, cfg.RelayPort);
        Assert.Equal(TeamSyncMode.MapClickMacro, cfg.TeamSyncMode);
    }
}
