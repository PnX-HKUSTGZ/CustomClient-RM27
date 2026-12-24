using System.Collections.Generic;
using System.Linq;
using RmClient.Core.Events;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Settings;
using Xunit;

namespace RmClient.Core.Tests;

public sealed class UserSettingsTests
{
    [Theory]
    [InlineData("2")]
    [InlineData("102")]
    [InlineData("+2")]
    [InlineData("0x0166")]
    [InlineData("10")]
    [InlineData("111")]
    [InlineData("003")]
    [InlineData("test-client")]
    public void InvalidProfileCannotAutoConnectWithFallbackIdentity(string id)
    {
        var data = new UserSettingsData { MqttClientId = "103" };
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["mqtt_enabled"] = true,
            ["mqtt_client_id"] = id,
        });
        Assert.False(data.MqttEnabled);
        Assert.Equal("103", data.MqttClientId);
    }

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
        Assert.Equal(3334, data.VideoPort);
        Assert.Equal("0.0.0.0", data.VideoBindAddress);
        Assert.Equal("192.168.12.1", data.VideoSourceAddress);
        Assert.Equal("software", data.VideoDecoder);
        Assert.Equal("auto", data.VideoTransfer);
        Assert.Equal("自定义终端", data.ControlSource);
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

        // Invalid entries and RM2027 reserved IDs (2 / 102) fall back to prior valid values.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["mqtt_host"] = "bad host:123",
            ["mqtt_port"] = 70000,
            ["mqtt_client_id"] = "   ",
            ["mqtt_radar_wire_format"] = "xml",
        });

        Assert.Equal("localhost", data.MqttHost);
        Assert.Equal(13333, data.MqttPort);
        Assert.Equal("103", data.MqttClientId);
        Assert.Equal("flat", data.MqttRadarWireFormat);

        data.ApplyRawValues(new Dictionary<string, object?> { ["mqtt_client_id"] = "2" });
        Assert.Equal("103", data.MqttClientId);
        data.ApplyRawValues(new Dictionary<string, object?> { ["mqtt_client_id"] = "102" });
        Assert.Equal("103", data.MqttClientId);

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
        Assert.Equal(12, HudElementIds.HudZones.Length);
        Assert.Equal(10, HudElementIds.PanelZones.Length);
        Assert.Equal(22, HudElementIds.All.Length);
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
            ["vehicle_slot_override.1.upper_right"] = "vehicle.heavy_lob",
        });

        Assert.False(data.CustomStreamEnabled);
        Assert.True(data.CustomStreamShowDropStats);
        Assert.Equal(UserSettingsData.MaxInputUplinkHz, data.InputUplinkHz);
        Assert.Equal("vehicle.chassis_telemetry", data.VehicleSlotOverrides["3.upper_left"]);
        Assert.Equal("vehicle.heavy_lob", data.VehicleSlotOverrides["1.upper_right"]);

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

    [Fact]
    public void CrosshairHeatRingDefaultsTrueAndRoundTrips()
    {
        var data = new UserSettingsData();
        Assert.True(data.ShowCrosshairHeatRing);

        data.ShowCrosshairHeatRing = false;
        var raw = data.ToRawValues();
        Assert.Equal(false, raw["show_crosshair_heat_ring"]);

        var restored = new UserSettingsData();
        var nullableRaw = new Dictionary<string, object?>(raw.Count);
        foreach (var kv in raw)
        {
            nullableRaw[kv.Key] = kv.Value;
        }
        restored.ApplyRawValues(nullableRaw);
        Assert.False(restored.ShowCrosshairHeatRing);

        restored.ApplyRawValues(new Dictionary<string, object?>
        {
            ["show_crosshair_heat_ring"] = true,
        });
        Assert.True(restored.ShowCrosshairHeatRing);
    }

    [Fact]
    public void VideoSourceSwitchPreservesCustomStandardPortAcrossReloads()
    {
        var settings = new UserSettingsData();
        settings.ApplyRawValues(new Dictionary<string, object?> { ["video_port"] = 4200 });
        Assert.Equal(3335, settings.ToggleCommanderVideo());

        var restored = new UserSettingsData();
        restored.ApplyRawValues(settings.ToRawValues().ToDictionary(x => x.Key, x => (object?)x.Value));
        Assert.True(restored.UseCommanderVideo);
        Assert.Equal(3335, restored.VideoPort);
        Assert.Equal(4200, restored.ToggleCommanderVideo());
        Assert.False(restored.UseCommanderVideo);

        restored.CommanderVideoPort = 4200;
        restored.ApplyRawValues(restored.ToRawValues().ToDictionary(x => x.Key, x => (object?)x.Value));
        Assert.False(restored.UseCommanderVideo); // Equal ports do not imply the commander source.
        Assert.Equal(4200, restored.VideoPort);
    }

    [Fact]
    public void CustomHotkeysQuickMacrosAndCommanderSettingsPersistAndFallbackSafely()
    {
        var data = new UserSettingsData();

        // Verify default hotkeys.
        Assert.Equal("P", data.GetHotkey("settings"));
        Assert.Equal("M", data.GetHotkey("map"));
        Assert.Equal("O", data.GetHotkey("supply17"));
        Assert.Equal("I", data.GetHotkey("supply42"));
        Assert.Equal("H", data.GetHotkey("exchange"));
        Assert.Equal("U", data.GetHotkey("rune"));
        Assert.Equal(string.Empty, data.GetHotkey("deployment"));
        Assert.Equal("Tab", data.GetHotkey("scoreboard"));
        Assert.Equal("Quoteleft", data.GetHotkey("modules"));
        Assert.Equal("F12", data.GetHotkey("help"));
        Assert.Equal("F11", data.GetHotkey("fullscreen"));
        Assert.Equal("F7", data.GetHotkey("focus_macro"));
        Assert.Equal("F8", data.GetHotkey("settlement"));

        // Verify default quick macros (purchase macros enabled, remote exchange macros disabled by default for safety).
        Assert.Equal(5, data.QuickMacros.Count);
        Assert.Contains(data.QuickMacros, m => m.Hotkey == "F2" && m.Enabled && m.ActionType == "purchase_ammo" && m.Param1 == 50 && m.Param2 == 17);
        Assert.Contains(data.QuickMacros, m => m.Hotkey == "F3" && m.Enabled && m.ActionType == "purchase_ammo" && m.Param1 == 100 && m.Param2 == 17);
        Assert.Contains(data.QuickMacros, m => m.Hotkey == "F4" && m.Enabled && m.ActionType == "purchase_ammo" && m.Param1 == 10 && m.Param2 == 42);
        Assert.Contains(data.QuickMacros, m => m.Hotkey == "Alt+1" && !m.Enabled && m.ActionType == "remote_exchange" && m.Param1 == 1);
        Assert.Contains(data.QuickMacros, m => m.Hotkey == "Alt+2" && !m.Enabled && m.ActionType == "remote_exchange" && m.Param1 == 0);

        // Verify commander defaults.
        Assert.False(data.IsCommanderClient);
        Assert.False(data.CommanderOnlyBroadcast);
        Assert.Equal(3335, data.CommanderVideoPort);

        // Mutate and round-trip via ToDictionary + JSON string simulation.
        data.CustomHotkeys["settings"] = "Ctrl+P";
        data.CustomHotkeys["focus_macro"] = "Alt+F";
        data.IsCommanderClient = true;
        data.CommanderOnlyBroadcast = true;
        data.CommanderVideoPort = 3336;
        data.QuickMacros[0].Hotkey = "Ctrl+Shift+1";
        data.QuickMacros[0].Enabled = false;
        data.QuickMacros.Add(new QuickMacroBinding
        {
            Id = "macro_focus",
            Name = "一键集火",
            Hotkey = "Alt+3",
            Enabled = true,
            ActionType = "tactical_macro",
            Param1 = (int)'F',
            Param2 = 3,
        });

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.ApplyRawValues(data.ToRawValues().ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        Assert.Equal("Ctrl+P", reloaded.Current.GetHotkey("settings"));
        Assert.Equal("Alt+F", reloaded.Current.GetHotkey("focus_macro"));
        Assert.True(reloaded.Current.IsCommanderClient);
        Assert.True(reloaded.Current.CommanderOnlyBroadcast);
        Assert.Equal(3336, reloaded.Current.CommanderVideoPort);
        Assert.Equal(6, reloaded.Current.QuickMacros.Count);
        Assert.Equal("Ctrl+Shift+1", reloaded.Current.QuickMacros[0].Hotkey);
        Assert.False(reloaded.Current.QuickMacros[0].Enabled);
        Assert.Equal("tactical_macro", reloaded.Current.QuickMacros[5].ActionType);
        Assert.Equal(3, reloaded.Current.QuickMacros[5].Param2);

        // Invalid entries fall back safely without corrupting valid state.
        reloaded.Current.ApplyRawValues(new Dictionary<string, object?>
        {
            ["commander_video_port"] = 70000,
            ["custom_hotkey.settings"] = "   ",
            ["custom_hotkey.unknown_action"] = "X",
            ["quick_macros"] = "{not valid json",
        });
        Assert.Equal(3336, reloaded.Current.CommanderVideoPort);
        Assert.Equal("Ctrl+P", reloaded.Current.GetHotkey("settings"));
        Assert.False(reloaded.Current.CustomHotkeys.ContainsKey("unknown_action"));
        Assert.Equal(6, reloaded.Current.QuickMacros.Count);

        // Invalid macro items inside valid JSON are filtered out, while valid ones remain.
        reloaded.Current.ApplyRawValues(new Dictionary<string, object?>
        {
            ["quick_macros"] = "[{\"Id\":\"bad_caliber\",\"Name\":\"Bad\",\"Hotkey\":\"F9\",\"Enabled\":true,\"ActionType\":\"purchase_ammo\",\"Param1\":10,\"Param2\":99},{\"Id\":\"ok_ammo\",\"Name\":\"Good\",\"Hotkey\":\"F2\",\"Enabled\":true,\"ActionType\":\"purchase_ammo\",\"Param1\":999,\"Param2\":17}]",
        });
        var only = Assert.Single(reloaded.Current.QuickMacros);
        Assert.Equal("ok_ammo", only.Id);
        Assert.Equal(500, only.Param1);

        // Out-of-range tactical macro param1 (e.g. 326 wraps modulo 256 to 'F') must be rejected, and NaN layout clamps safely.
        reloaded.Current.ApplyRawValues(new Dictionary<string, object?>
        {
            ["quick_macros"] = "[{\"Id\":\"overflow_macro\",\"Name\":\"Bad\",\"Hotkey\":\"F9\",\"Enabled\":true,\"ActionType\":\"tactical_macro\",\"Param1\":326,\"Param2\":1}]",
        });
        Assert.Empty(reloaded.Current.QuickMacros);

        var nanLayout = new HudElementLayout
        {
            OffsetX = float.NaN,
            OffsetY = float.PositiveInfinity,
            Scale = float.NaN,
            Opacity = float.NegativeInfinity,
        };
        nanLayout.Clamp();
        Assert.Equal(0f, nanLayout.OffsetX);
        Assert.Equal(0f, nanLayout.OffsetY);
        Assert.Equal(1f, nanLayout.Scale);
        Assert.Equal(1f, nanLayout.Opacity);
    }

    [Fact]
    public void ApplyQuickMacrosIgnoresNullAndLoadClearsStaleVehicleSlotOverrides()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["quick_macros"] = new QuickMacroBinding[]
            {
                null!,
                new() { Id = "m1", Name = "Valid", Hotkey = "F2", Enabled = true, ActionType = "purchase_ammo", Param1 = 20, Param2 = 17 },
            },
        });
        Assert.Single(data.QuickMacros);

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.VehicleSlotOverrides["3.upper_left"] = "vehicle.chassis_telemetry";
        Assert.Equal(0, service.Save());

        service.Current.VehicleSlotOverrides["9.upper_right"] = "stale";
        Assert.Equal(0, service.Load());
        Assert.False(service.Current.VehicleSlotOverrides.ContainsKey("9.upper_right"));
        Assert.Equal("vehicle.chassis_telemetry", service.Current.VehicleSlotOverrides["3.upper_left"]);
    }

    [Fact]
    public void LegacyZeroVideoPortDoesNotClobberStandardPortAndLoadResetsOmittedSettings()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["standard_video_port"] = 4444,
            ["video_port"] = 0,
        });
        Assert.Equal(4444, data.StandardVideoPort);

        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.StandardVideoPort = 4567;
        Assert.Equal(0, service.Save());

        // Mutate in-memory settings not present in the saved snapshot.
        service.Current.ShowCrosshair = false;
        service.Current.CustomHotkeys["map"] = "N";
        service.Current.QuickMacros.Clear();
        service.Current.MqttPort = 9999;

        Assert.Equal(0, service.Load());
        Assert.Equal(4567, service.Current.StandardVideoPort);
        Assert.True(service.Current.ShowCrosshair);
        Assert.Equal("M", service.Current.CustomHotkeys["map"]);
        Assert.NotEmpty(service.Current.QuickMacros);
        Assert.Equal(3333, service.Current.MqttPort);
    }

    [Fact]
    public void DefaultHotkeysAndMacrosDoNotConflictWithCombatControlKeys()
    {
        var data = new UserSettingsData();
        foreach (var (actionId, defaultKey, _) in UserSettingsData.DefaultHotkeyDefinitions)
        {
            Assert.False(
                UserSettingsData.IsCombatControlKey(defaultKey),
                $"Default hotkey '{defaultKey}' for '{actionId}' conflicts with combat control key.");
        }

        foreach (var macro in data.QuickMacros)
        {
            Assert.False(
                UserSettingsData.IsCombatControlKey(macro.Hotkey),
                $"Default macro '{macro.Name}' hotkey '{macro.Hotkey}' conflicts with combat control key.");
        }

        Assert.True(UserSettingsData.IsCombatControlKey("F"));
        Assert.True(UserSettingsData.IsCombatControlKey("w"));
        Assert.False(UserSettingsData.IsCombatControlKey("Alt+F"));
        Assert.False(UserSettingsData.IsCombatControlKey("Ctrl+W"));
        Assert.False(UserSettingsData.IsCombatControlKey("U"));
    }

    [Fact]
    public void OctalIpv4CombatHotkeyRejectionNanSafetyAndResetUiDefaultsWork()
    {
        Assert.False(UserSettingsData.IsValidIpv4("010.0.0.1"));
        Assert.False(UserSettingsData.IsValidHost("010.0.0.1"));
        Assert.True(UserSettingsData.IsValidIpv4("192.168.1.10"));

        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            [UserSettingsData.CustomHotkeyPrefix + "map"] = "W",
            [UserSettingsData.CustomHotkeyPrefix + "settings"] = "Ctrl+Shift",
            [UserSettingsData.CustomHotkeyPrefix + "rune"] = "Alt",
            [UserSettingsData.CustomHotkeyPrefix + "help"] = "Ctrl+A+B",
            ["sensitivity"] = float.NaN,
            ["mqtt_host"] = "10.0.0.2",
        });
        Assert.Equal("M", data.GetHotkey("map"));
        Assert.Equal("P", data.GetHotkey("settings"));
        Assert.Equal("U", data.GetHotkey("rune"));
        Assert.Equal("F12", data.GetHotkey("help"));
        Assert.True(UserSettingsData.IsCombatControlKey("Control"));
        Assert.True(HotkeyRules.IsDisallowedKey("Ctrl+Shift"));
        Assert.True(HotkeyRules.IsDisallowedKey("Alt"));
        Assert.Equal(string.Empty, HotkeyRules.NormalizeCanonical("Ctrl+A+B"));
        Assert.True(float.IsFinite(data.Sensitivity));

        var raw = data.ToRawValues();
        Assert.Equal("10.0.0.2", raw["mqtt_host"]);

        data.FpsLimit = 144;
        data.Sensitivity = 80f;
        data.ResetUiAndControlDefaults();
        Assert.Equal(60, data.FpsLimit);
        Assert.Equal(36f, data.Sensitivity);
        Assert.Equal("10.0.0.2", data.MqttHost);
    }

    [Theory]
    [InlineData("F5")]
    [InlineData("f5")]
    [InlineData("F6")]
    [InlineData("Y")]
    [InlineData("F1")]
    [InlineData("Escape")]
    [InlineData("esc")]
    [InlineData("F12")]
    public void ApplyRawValuesRejectsReservedAndConflictingPanelHotkeys(string key)
    {
        var data = new UserSettingsData();
        Assert.NotNull(HotkeyRules.FindConflict(data, key, excludeActionId: "settings"));

        data.ApplyRawValues(new Dictionary<string, object?>
        {
            [UserSettingsData.CustomHotkeyPrefix + "settings"] = key,
        });

        Assert.Equal("P", data.GetHotkey("settings"));
    }

    [Fact]
    public void ApplyRawValuesAllowsExplicitPanelHotkeySwapAndDisablesConflictingMacro()
    {
        var data = new UserSettingsData();
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            [UserSettingsData.CustomHotkeyPrefix + "settings"] = "m",
            [UserSettingsData.CustomHotkeyPrefix + "map"] = "p",
            [UserSettingsData.CustomHotkeyPrefix + "rune"] = "F2", // Conflicts with default macro_ammo17_50 (F2).
        });

        Assert.Equal("M", data.GetHotkey("settings"));
        Assert.Equal("P", data.GetHotkey("map"));
        Assert.Equal("F2", data.GetHotkey("rune"));
        var f2Macro = Assert.Single(data.QuickMacros, m => m.Id == "macro_ammo17_50");
        Assert.False(f2Macro.Enabled);

        // Quick macro referencing reserved system key has its hotkey cleared.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            [UserSettingsData.QuickMacrosRawKey] =
                "[{\"Id\":\"m_res\",\"Name\":\"Res\",\"Hotkey\":\"F5\",\"Enabled\":true,\"ActionType\":\"purchase_ammo\",\"Param1\":20,\"Param2\":17}]",
        });
        var only = Assert.Single(data.QuickMacros);
        Assert.Equal(string.Empty, only.Hotkey);
    }

    private sealed class ZeroErrorMissingRepo : ISettingsRepository
    {
        public bool TryLoad(out Dictionary<string, object?> values, out int errorCode)
        {
            values = new Dictionary<string, object?>();
            errorCode = 0;
            return false;
        }

        public int Save(IReadOnlyDictionary<string, object> values) => 0;
    }

    [Fact]
    public void SettingsServiceLoadNeverReturnsZeroWhenRepositoryLoadFails()
    {
        var service = new UserSettingsService(new EventBus(), new ZeroErrorMissingRepo());
        service.Current.FpsLimit = 144;

        Assert.NotEqual(0, service.Load());
        Assert.Equal(144, service.Current.FpsLimit);
    }

    [Fact]
    public void SensitivityLowerBoundVsyncVoiceHintsAndControlSourcePersistAndClamp()
    {
        var data = new UserSettingsData();
        Assert.Equal(36f, data.Sensitivity);
        Assert.False(data.VSync);
        Assert.True(data.VoiceHintsEnabled);
        Assert.Equal(UserSettingsData.ControlSourceHybrid, data.ControlSource);

        // Zero or negative sensitivity must clamp to 1f to prevent gimbal lockout.
        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["sensitivity"] = 0f,
            ["vsync"] = true,
            ["voice_hints_enabled"] = false,
            ["control_source"] = UserSettingsData.ControlSourcePeripheralOnly,
        });
        Assert.Equal(1f, data.Sensitivity);
        Assert.True(data.VSync);
        Assert.False(data.VoiceHintsEnabled);
        Assert.Equal(UserSettingsData.ControlSourcePeripheralOnly, data.ControlSource);

        data.ApplyRawValues(new Dictionary<string, object?>
        {
            ["sensitivity"] = -15f,
            ["control_source"] = "invalid_source",
        });
        Assert.Equal(1f, data.Sensitivity);
        Assert.Equal(UserSettingsData.ControlSourcePeripheralOnly, data.ControlSource);

        // Round-trip through UserSettingsService.
        var bus = new EventBus();
        var repo = new InMemorySettingsRepository();
        var service = new UserSettingsService(bus, repo);
        service.Current.Sensitivity = 0f;
        service.Current.VSync = true;
        service.Current.VoiceHintsEnabled = false;
        service.Current.ControlSource = UserSettingsData.ControlSourceKeyboardMouseOnly;
        Assert.Equal(0, service.Save());

        var reloaded = new UserSettingsService(bus, repo);
        Assert.Equal(0, reloaded.Load());
        Assert.Equal(1f, reloaded.Current.Sensitivity);
        Assert.True(reloaded.Current.VSync);
        Assert.False(reloaded.Current.VoiceHintsEnabled);
        Assert.Equal(UserSettingsData.ControlSourceKeyboardMouseOnly, reloaded.Current.ControlSource);

        // ResetUiAndControlDefaults restores VSync=false, VoiceHintsEnabled=true, Sensitivity=36f, ControlSource="自定义终端".
        reloaded.Current.ResetUiAndControlDefaults();
        Assert.Equal(36f, reloaded.Current.Sensitivity);
        Assert.False(reloaded.Current.VSync);
        Assert.True(reloaded.Current.VoiceHintsEnabled);
        Assert.Equal(UserSettingsData.ControlSourceHybrid, reloaded.Current.ControlSource);
    }
}
