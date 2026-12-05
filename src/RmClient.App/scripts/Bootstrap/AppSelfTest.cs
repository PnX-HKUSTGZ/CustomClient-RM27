using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.CustomProtocol;
using RmClient.App.Ui.Hud;
using RmClient.App.Ui.Panels;
using RmClient.App.Ui.Widgets;
using RmClient.Core.Commands;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Profiles;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Headless/visible scene-tree integration verifier invoked via `-- --static-demo --self-test`.
/// Validates scene bindings, shortcut routing, all 11 panels, confirmation flows, map markers,
/// settings projection, and rm_video extension availability without any GDScript files.
/// </summary>
public static class AppSelfTest
{
    public static void RunAndQuit(AppRoot root)
    {
        var checks = 0;
        var failures = new List<string>();

        void Check(bool condition, string description)
        {
            checks++;
            if (!condition)
            {
                failures.Add(description);
                GD.PushError($"[SelfTest FAIL] {description}");
            }
        }

        var hud = root.GetNode<BattleHud>("%BattleHud");
        var panels = root.GetNode<PanelHost>("%PanelHost");
        var customUi = root.GetNode<CustomUiLayer>("%CustomUiLayer");

        // 1. Initial scene state & bindings
        Check(root.Store is not null && root.Commands is not null && root.Settings is not null, "Core services initialized");
        Check(string.IsNullOrEmpty(panels.CurrentPanel), "PanelHost starts closed");
        Check(hud.GetNode<Label>("%RedBaseHealth").Text == "5000", "HUD binds red base health");
        Check(hud.GetNode<BeveledBar>("%RedBaseBar").Segment == 0f && hud.GetNode<BeveledBar>("%BlueBaseBar").Segment == 0f,
            "Top base health bars render continuously (Segment == 0)");
        Check(hud.GetNode<BeveledBar>("%LocalHealthBar").Segment > 0f,
            "Center local health bar remains segmented");
        Check(hud.GetNode<Label>("%Credits").Text.Contains("650"), "HUD binds initial credits");
        Check(hud.GetNode<Label>("%Time").Text == "1:56", "HUD binds initial 116s clock");
        Check(hud.Portrait.RobotId == 3 && hud.Portrait.Side == "red", "Portrait binds initial red infantry 3");

        var redOutpostBar = hud.GetNode<BeveledBar>("%RedOutpostBar");
        var blueOutpostBar = hud.GetNode<BeveledBar>("%BlueOutpostBar");
        var redOutpostLabel = hud.GetNode<Label>("%RedOutpost");
        var blueOutpostLabel = hud.GetNode<Label>("%BlueOutpost");
        var match = root.Store!.State;
        var redOutpostHealth = match.Red.OutpostHealth;
        var blueOutpostHealth = match.Blue.OutpostHealth;
        Check(redOutpostBar.Ratio == 1f && blueOutpostBar.Ratio == 1f, "HUD starts with both outpost bars full");
        root.Store.UpdateBaseHealth(TeamSide.Red, match.Red.BaseHealth, match.Red.BaseMaxHealth, 750);
        Check(redOutpostBar.Ratio == 0.5f && blueOutpostBar.Ratio == 1f && redOutpostLabel.Text == "前哨站 750/1500",
            "Red outpost health update fills only the red outpost bar to half");
        root.Store.UpdateBaseHealth(TeamSide.Blue, match.Blue.BaseHealth, match.Blue.BaseMaxHealth, 0);
        Check(blueOutpostBar.Ratio == 0f && redOutpostBar.Ratio == 0.5f && blueOutpostLabel.Text == "前哨站 0/1500",
            "Blue outpost destruction empties only the blue outpost bar");
        root.Store.UpdateBaseHealth(TeamSide.Red, match.Red.BaseHealth, match.Red.BaseMaxHealth, redOutpostHealth);
        root.Store.UpdateBaseHealth(TeamSide.Blue, match.Blue.BaseHealth, match.Blue.BaseMaxHealth, blueOutpostHealth);

        // 2. All 11 panels mutually exclusive + initial focus check
        foreach (var id in PanelHost.PanelIds)
        {
            panels.ShowPanel(id);
            var visibleCount = 0;
            foreach (var child in panels.GetChildren())
            {
                if (child is TerminalPanel tp && tp.Visible)
                {
                    visibleCount++;
                }
            }
            Check(visibleCount == 1 && panels.CurrentPanel == id, $"Single visible panel: {id}");
            var activePanel = panels.GetPanel(id);
            var focusOwner = root.GetViewport().GuiGetFocusOwner();
            Check(
                focusOwner is not null && activePanel is not null && activePanel.IsAncestorOf(focusOwner),
                $"Opening panel {id} sets non-null GuiGetFocusOwner inside panel");
        }
        panels.CloseAll();
        Check(string.IsNullOrEmpty(panels.CurrentPanel), "CloseAll hides active panel");

        // 3. Shortcut routing: toggle panel + held panel restores previous panel + Esc closes
        SendKey(root, Key.P, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Settings, "Key P opens settings panel");
        SendKey(root, Key.Tab, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Scoreboard, "Hold Tab opens scoreboard over settings");
        SendKey(root, Key.Tab, pressed: false);
        Check(panels.CurrentPanel == PanelHost.Settings, "Release Tab restores settings panel");
        SendKey(root, Key.Quoteleft, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Modules, "Hold ~ opens modules panel");
        SendKey(root, Key.Quoteleft, pressed: false);
        Check(panels.CurrentPanel == PanelHost.Settings, "Release ~ restores settings panel");
        SendKey(root, Key.F12, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Help, "Hold F12 opens help panel");
        SendKey(root, Key.F12, pressed: false);
        Check(panels.CurrentPanel == PanelHost.Settings, "Release F12 restores settings panel");
        SendKey(root, Key.Escape, pressed: true);
        Check(string.IsNullOrEmpty(panels.CurrentPanel), "Esc closes panel");

        // 4. Supply17 two-step confirmation flow + event-driven HUD update
        SendKey(root, Key.O, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Supply17, "Key O opens supply17");
        var supply17 = panels.GetPanel(PanelHost.Supply17) as SupplyPanel;
        Check(supply17 is not null && supply17.Caliber == 17, "Supply17 panel exported Caliber == 17");
        if (supply17 is not null)
        {
            var creditsBefore = root.Store!.State.Credits;
            var ammoBefore = root.Store.State.GetActiveRobot()!.Ammo;
            var confirmBtn = FindButton(supply17, "兑换 · 需确认");
            Check(confirmBtn is not null && confirmBtn.Disabled, "Supply17 confirm button starts disabled when amount == 0");
            PressButton(supply17, "+20");
            Check(confirmBtn is not null && !confirmBtn.Disabled, "Supply17 confirm button enables after +20");
            PressButton(supply17, "兑换 · 需确认");
            Check(supply17.IsConfirmationOpen && FindButton(supply17, "确认兑换") is not null, "Supply17 opens confirmation dialog");
            Check(root.Store.State.Credits == creditsBefore, "Unconfirmed purchase does not charge");
            // Esc should dismiss confirmation modal first without closing the panel
            SendKey(root, Key.Escape, pressed: true);
            Check(!supply17.IsConfirmationOpen && panels.CurrentPanel == PanelHost.Supply17, "Esc dismisses confirmation modal without closing panel");
            PressButton(supply17, "兑换 · 需确认");
            PressButton(supply17, "取消");
            Check(root.Store.State.Credits == creditsBefore, "Cancelled purchase leaves credits unchanged");
            PressButton(supply17, "兑换 · 需确认");
            PressButton(supply17, "确认兑换");
            Check(root.Store.State.Credits == creditsBefore - 20, "Confirmed 17mm purchase deducts 20 credits");
            Check(root.Store.State.GetActiveRobot()!.Ammo == ammoBefore + 20, "Confirmed 17mm purchase adds 20 ammo");
            Check(hud.GetNode<Label>("%Ammo").Text == (ammoBefore + 20).ToString(), "HUD updates ammo via event bus");
            Check(hud.GetNode<Label>("%Credits").Text.Contains((creditsBefore - 20).ToString()), "HUD updates credits via event bus");
        }

        // 5. Supply42 export check
        SendKey(root, Key.I, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Supply42, "Key I opens supply42 when map closed");
        var supply42 = panels.GetPanel(PanelHost.Supply42) as SupplyPanel;
        Check(supply42 is not null && supply42.Caliber == 42, "Supply42 panel exported Caliber == 42");

        // 6. Map panel markers + receiver selection + I shortcut suppression while map active
        SendKey(root, Key.M, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Map, "Key M opens map panel");
        SendKey(root, Key.I, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Map, "Key I does not switch to supply42 while map is open");
        var mapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
        if (mapPanel is not null)
        {
            Check(mapPanel.ReceiverIds.Contains(Core.Commands.TerminalCommands.TeamReceiver), "MapPanel receiver list includes team broadcast");
            mapPanel.SelectReceiverById(Core.Commands.TerminalCommands.TeamReceiver);
            Check(mapPanel.SelectedReceiverId == Core.Commands.TerminalCommands.TeamReceiver, "MapPanel selects team receiver");
            Check(mapPanel.ArenaMapView.AddMarker(new Vector2(0.4f, 0.5f), "attack"), "ArenaMap adds valid marker");
            Check(mapPanel.ArenaMapView.MarkerCount == 1, "ArenaMap tracks marker count");
            Check(mapPanel.ArenaMapView.UndoLastMarker(), "ArenaMap undoes last marker");
            Check(mapPanel.ArenaMapView.MarkerCount == 0, "ArenaMap marker count returns to 0");

            CheckMarkerEchoes(root, mapPanel.ArenaMapView, hud.Minimap, Check);
        }

        // 7. Stage panels (Rune / Deployment) exported ActionName check
        SendKey(root, Key.F, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Rune, "Key F opens rune panel");
        var runePanel = panels.GetPanel(PanelHost.Rune) as StagePanel;
        Check(runePanel is not null && runePanel.ActionName == "rune", "RunePanel exported ActionName == rune");
        SendKey(root, Key.K, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Deployment, "Key K opens deployment panel");
        var deployPanel = panels.GetPanel(PanelHost.Deployment) as StagePanel;
        Check(deployPanel is not null && deployPanel.ActionName == "deployment", "DeploymentPanel exported ActionName == deployment");

        // 8. Settings visibility projection & CustomUiLayer
        root.Settings!.Current.ShowCrosshair = false;
        root.Settings.Current.ShowMinimap = false;
        root.Settings.Current.ShowCustomUi = false;
        root.Settings.NotifyChanged();
        Check(!hud.Crosshair.Visible && !hud.Minimap.Visible && !customUi.Visible, "SettingsChangedEvent projects HUD/CustomUi visibility");

        // 9. Reset demo via F5
        SendKey(root, Key.F5, pressed: true);
        Check(root.Store!.State.Credits == 650 && root.Store.State.ActiveRobotId == 3, "F5 resets demo state");

        // 10. Native rm_video GDExtension registered
        Check(Video.VideoLink.IsAvailable(), "rm_video GDExtension classes RmVideoSession & RmVideoSurface available");

        // 11. Static demo ignores live MQTT transport and preserves default MQTT settings
        Check(!root.Commands!.IsLiveTransport, "Static demo keeps Commands in local demo mode");
        var mqttCfg = root.Settings!.Current.ToMqttConfig();
        Check(mqttCfg.Port is >= 1 and <= 65535 && !string.IsNullOrWhiteSpace(mqttCfg.Host), "MQTT settings defaults are valid");

        // 12. Text input focus protects global panel shortcuts
        SendKey(root, Key.P, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Settings, "Key P opens settings for focus check");
        var settingsPanel = panels.GetPanel(PanelHost.Settings) as SettingsPanel;
        var hostEdit = settingsPanel is not null ? FindLineEdit(settingsPanel) : null;
        Check(hostEdit is not null, "SettingsPanel exposes LineEdit for MQTT host");
        if (hostEdit is not null)
        {
            hostEdit.GrabFocus();
            SendKey(root, Key.M, pressed: true);
            Check(panels.CurrentPanel == PanelHost.Settings, "Key M does not switch panel while LineEdit has focus");
            hostEdit.ReleaseFocus();
        }

        // 13. Multi-resolution layout drift check (16:9, 21:9, 16:10, 4:3)
        var originalSize = root.Size;
        root.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        var resolutions = new (string Label, Vector2 Size)[]
        {
            ("16:9", new Vector2(2560f, 1440f)),
            ("21:9", new Vector2(3413f, 1440f)),
            ("16:10", new Vector2(2560f, 1600f)),
            ("4:3", new Vector2(2560f, 1920f)),
        };
        foreach (var (label, res) in resolutions)
        {
            root.Size = res;
            var expected = new Rect2(Vector2.Zero, res);
            var hudRect = new Rect2(hud.Position, hud.Size);
            var customRect = new Rect2(customUi.Position, customUi.Size);
            Check(RectNearlyEqual(hudRect, expected), $"BattleHud matches exact {label} ({res.X:F0}x{res.Y:F0}) rect with 0 drift");
            Check(RectNearlyEqual(customRect, expected), $"CustomUiLayer matches exact {label} ({res.X:F0}x{res.Y:F0}) rect with 0 drift");
        }
        root.Size = originalSize;
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        // 14. Panel bounds & overlap sanity checks (SettingsPanel & MapPanel)
        panels.ShowPanel(PanelHost.Settings);
        if (settingsPanel is not null)
        {
            var panelRect = settingsPanel.GetGlobalRect();
            var footerRect = settingsPanel.Footer.GetGlobalRect();
            var saveBtn = FindButton(settingsPanel, "保存设置");
            var loadBtn = FindButton(settingsPanel, "重新读取");
            Check(saveBtn is not null && loadBtn is not null, "SettingsPanel exposes Save and Reload buttons");
            if (saveBtn is not null && loadBtn is not null)
            {
                var saveRect = saveBtn.GetGlobalRect();
                var loadRect = loadBtn.GetGlobalRect();
                Check(panelRect.Encloses(saveRect) && panelRect.Encloses(loadRect), "SettingsPanel action buttons stay inside panel bounds");
                Check(panelRect.Encloses(footerRect), "SettingsPanel Footer stays inside panel bounds");
                Check(!saveRect.Intersects(footerRect) && !loadRect.Intersects(footerRect), "SettingsPanel action buttons do not overlap Footer");
                Check(saveRect.End.Y < footerRect.Position.Y && loadRect.End.Y < footerRect.Position.Y, "SettingsPanel action buttons sit cleanly above Footer");
                Check(!saveRect.Intersects(loadRect), "SettingsPanel Save and Reload buttons do not overlap");
                Check(saveRect.Position.X > panelRect.Position.X + 1400f && loadRect.End.X <= panelRect.End.X - 16f,
                    "SettingsPanel action buttons align with widened right edge");
            }
        }

        panels.ShowPanel(PanelHost.Map);
        if (mapPanel is not null)
        {
            var mapPanelRect = mapPanel.GetGlobalRect();
            var mapArea = mapPanel.Body.GetNode<Control>("MapArea");
            var markerControls = mapPanel.Body.GetNode<Control>("MarkerControls");
            var mapAreaRect = mapArea.GetGlobalRect();
            var controlsRect = markerControls.GetGlobalRect();
            var mapFooterRect = mapPanel.Footer.GetGlobalRect();
            Check(mapPanelRect.Encloses(mapAreaRect) && mapPanelRect.Encloses(controlsRect), "MapPanel MapArea and MarkerControls stay inside panel bounds");
            Check(!mapAreaRect.Intersects(controlsRect), "MapPanel MapArea and MarkerControls do not overlap");
            Check(MathF.Abs(mapAreaRect.Position.Y - controlsRect.Position.Y) < 0.5f
                  && MathF.Abs(mapAreaRect.End.Y - controlsRect.End.Y) < 0.5f,
                "MapPanel MapArea and MarkerControls share aligned top/bottom baselines");
            Check(!mapAreaRect.Intersects(mapFooterRect) && !controlsRect.Intersects(mapFooterRect), "MapPanel content does not overlap Footer");
        }

        panels.CloseAll();

        // 15. HUD layout zones, multi-resolution bounds accuracy, non-overlap, minimap collapse & edit overlay toolbar
        var settingsData = root.Settings!.Current;
        var savedMinimapVisible = settingsData.ShowMinimap;
        var savedMinimapCollapsed = settingsData.MinimapCollapsed;
        settingsData.ResetAllHudLayouts();
        settingsData.ShowMinimap = true;
        settingsData.MinimapCollapsed = false;
        root.Settings.NotifyChanged();

        root.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        root.Size = new Vector2(2560f, 1440f);
        var defaultBounds = new Dictionary<string, Rect2>(StringComparer.Ordinal);
        foreach (var (id, label) in HudElementIds.HudZones)
        {
            var zoneRect = hud.LayoutController.GetZoneBounds(id, settingsData);
            defaultBounds[id] = zoneRect;
            Check(zoneRect.Size.X > 10f && zoneRect.Size.Y > 10f, $"HUD zone '{id}' ({label}) has positive bounds: {zoneRect}");
            var actualUnion = ComputeActualZoneVisualRect(hud, id);
            Check(actualUnion.HasValue && RectNearlyEqual(zoneRect, actualUnion.Value, 2.0f),
                $"HUD zone '{id}' GetZoneBounds {zoneRect} matches actual node union {actualUnion}");
        }

        for (var i = 0; i < HudElementIds.HudZones.Length; i++)
        {
            for (var j = i + 1; j < HudElementIds.HudZones.Length; j++)
            {
                var idA = HudElementIds.HudZones[i].Id;
                var idB = HudElementIds.HudZones[j].Id;
                Check(!defaultBounds[idA].Intersects(defaultBounds[idB]),
                    $"Default HUD zones '{idA}' and '{idB}' do not overlap at 2560x1440");
            }
        }

        // Apply offset + scale and verify zone bounds track actual transformed nodes across aspect ratios
        var upperRightLayout = settingsData.GetHudLayout(HudElementIds.UpperRightSlot);
        upperRightLayout.OffsetX = -40f;
        upperRightLayout.OffsetY = 20f;
        upperRightLayout.Scale = 1.25f;

        var redSquadLayout = settingsData.GetHudLayout(HudElementIds.RedSquad);
        redSquadLayout.OffsetX = 30f;
        redSquadLayout.OffsetY = -25f;
        redSquadLayout.Scale = 0.85f;

        var localStatusLayout = settingsData.GetHudLayout(HudElementIds.LocalStatus);
        localStatusLayout.OffsetX = 20f;
        localStatusLayout.OffsetY = -15f;
        localStatusLayout.Scale = 1.10f;
        root.Settings.NotifyChanged();

        foreach (var (label, res) in resolutions)
        {
            root.Size = res;
            foreach (var testId in new[] { HudElementIds.TopBar, HudElementIds.UpperRightSlot, HudElementIds.RedSquad, HudElementIds.LocalStatus, HudElementIds.Minimap })
            {
                var expectedZone = hud.LayoutController.GetZoneBounds(testId, settingsData);
                var actualZone = ComputeActualZoneVisualRect(hud, testId);
                Check(actualZone.HasValue && RectNearlyEqual(expectedZone, actualZone.Value, 2.0f),
                    $"Transformed zone '{testId}' matches actual nodes at {label} ({res.X:F0}x{res.Y:F0})");
            }
        }

        root.Size = new Vector2(2560f, 1440f);
        var minimapDock = hud.GetNode<MinimapDock>("%MinimapDock");
        minimapDock.SetCollapsed(true, persist: false);
        var collapsedBounds = hud.LayoutController.GetZoneBounds(HudElementIds.Minimap, settingsData);
        Check(MathF.Abs(collapsedBounds.Size.Y - MinimapDock.HeaderHeight) <= 1.0f,
            $"Collapsed minimap bounds height matches header ({MinimapDock.HeaderHeight})");
        minimapDock.SetCollapsed(false, persist: false);
        var expandedBounds = hud.LayoutController.GetZoneBounds(HudElementIds.Minimap, settingsData);
        Check(MathF.Abs(expandedBounds.Size.Y - MinimapDock.ExpandedHeight) <= 1.0f,
            $"Expanded minimap bounds height matches expanded ({MinimapDock.ExpandedHeight})");

        var upperLeftSlot = hud.GetNode<HudSlotContainer>("%UpperLeftSlot");
        settingsData.GetHudLayout(HudElementIds.UpperLeftSlot).Visible = false;
        root.Settings.NotifyChanged();
        Check(!upperLeftSlot.Visible, "Hiding UpperLeftSlot via layout settings hides slot node");
        settingsData.GetHudLayout(HudElementIds.UpperLeftSlot).Visible = true;
        root.Settings.NotifyChanged();
        Check(upperLeftSlot.Visible == upperLeftSlot.HasMountedWidget, "Restoring UpperLeftSlot visibility matches mounted state");

        hud.SetLayoutEditMode(true);
        Check(hud.IsLayoutEditMode, "SetLayoutEditMode(true) activates edit overlay");
        var toolbar = hud.LayoutEditOverlay.Toolbar;
        var toolbarRect = new Rect2(Vector2.Zero, toolbar.Size);
        var row1 = hud.LayoutEditOverlay.ToolbarRow1Controls;
        var row2 = hud.LayoutEditOverlay.ToolbarRow2Controls;
        for (var i = 0; i < row1.Count; i++)
        {
            var r1 = new Rect2(row1[i].Position, row1[i].Size);
            Check(toolbarRect.Encloses(r1), $"Edit toolbar row1 control {i} fits inside toolbar");
            for (var k = i + 1; k < row1.Count; k++)
            {
                var r1b = new Rect2(row1[k].Position, row1[k].Size);
                Check(!r1.Intersects(r1b), $"Edit toolbar row1 controls {i} & {k} do not overlap");
            }
            for (var j = 0; j < row2.Count; j++)
            {
                var r2 = new Rect2(row2[j].Position, row2[j].Size);
                Check(!r1.Intersects(r2), $"Edit toolbar row1[{i}] & row2[{j}] do not overlap");
            }
        }
        for (var i = 0; i < row2.Count; i++)
        {
            var r2a = new Rect2(row2[i].Position, row2[i].Size);
            Check(toolbarRect.Encloses(r2a), $"Edit toolbar row2 control {i} fits inside toolbar");
            for (var j = i + 1; j < row2.Count; j++)
            {
                var r2b = new Rect2(row2[j].Position, row2[j].Size);
                Check(!r2a.Intersects(r2b), $"Edit toolbar row2 controls {i} & {j} do not overlap");
            }
        }

        // Verify Esc exits edit mode cleanly (note: AppRoot Esc handler does not mutate config when we close via SetLayoutEditMode)
        hud.SetLayoutEditMode(false);
        Check(!hud.IsLayoutEditMode, "SetLayoutEditMode(false) closes edit overlay");

        // 16. Secondary panel customization, expanded ranges (30-250%, 5-100%, 1% step) & edit-mode wakeup
        var overlay = hud.LayoutEditOverlay;
        Check(Math.Abs(overlay.ScaleSlider.MinValue - 30.0) < 0.01
              && Math.Abs(overlay.ScaleSlider.MaxValue - 250.0) < 0.01
              && Math.Abs(overlay.ScaleSlider.Step - 1.0) < 0.01,
            "Edit overlay scale slider supports 30%-250% at 1% step");
        Check(Math.Abs(overlay.OpacitySlider.MinValue - 5.0) < 0.01
              && Math.Abs(overlay.OpacitySlider.MaxValue - 100.0) < 0.01
              && Math.Abs(overlay.OpacitySlider.Step - 1.0) < 0.01,
            "Edit overlay opacity slider supports 5%-100% at 1% step");

        hud.SetLayoutEditMode(true);
        panels.SetPreviewMode(true);
        var quickBar = overlay.PanelQuickBar;
        var quickRect = quickBar.GetGlobalRect();
        var toolbarGlobalRect = toolbar.GetGlobalRect();
        Check(!quickRect.Intersects(toolbarGlobalRect), "PanelQuickBar and LayoutToolbar do not overlap");
        for (var i = 0; i < overlay.PanelQuickButtons.Count; i++)
        {
            var btnRectA = overlay.PanelQuickButtons[i].GetGlobalRect();
            Check(quickRect.Encloses(btnRectA), $"PanelQuickBar button {i} stays inside PanelQuickBar");
            for (var j = i + 1; j < overlay.PanelQuickButtons.Count; j++)
            {
                Check(!btnRectA.Intersects(overlay.PanelQuickButtons[j].GetGlobalRect()),
                    $"PanelQuickBar buttons {i} & {j} do not overlap");
            }
        }

        // Wake MapPanel in edit mode with Key.M
        SendKey(root, Key.M, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Map
              && overlay.ActivePanelId == PanelHost.Map
              && overlay.SelectedId == HudElementIds.PanelMap,
            "Pressing M in layout edit mode wakes MapPanel for editing");

        var mapLayout = settingsData.GetHudLayout(HudElementIds.PanelMap);
        mapLayout.OffsetX = 80f;
        mapLayout.OffsetY = -40f;
        mapLayout.Scale = 0.47f;
        mapLayout.Opacity = 0.13f;
        root.Settings.NotifyChanged();
        var mapCtrl = panels.GetPanel(PanelHost.Map)!;
        Check(MathF.Abs(mapCtrl.Scale.X - 0.47f) < 0.01f && MathF.Abs(mapCtrl.Modulate.A - 0.13f) < 0.01f,
            "MapPanel applies 1%-precision expanded scale (47%) and opacity (13%)");

        foreach (var (label, res) in new[] { ("16:9", new Vector2(2560f, 1440f)), ("21:9", new Vector2(3413f, 1440f)) })
        {
            root.Size = res;
            var expectedMapRect = hud.LayoutController.GetZoneBounds(HudElementIds.PanelMap, settingsData);
            var actualMapRect = new Rect2(mapCtrl.Position, mapCtrl.Size * mapCtrl.Scale);
            Check(RectNearlyEqual(expectedMapRect, actualMapRect, 2.0f),
                $"MapPanel custom bounds match GetZoneBounds at {label}");
        }

        mapLayout.Scale = 2.15f;
        root.Settings.NotifyChanged();
        Check(MathF.Abs(mapCtrl.Scale.X - 2.15f) < 0.01f, "MapPanel applies enlarged scale (215%)");

        // Held key (Tab) wakes Scoreboard and stays open on key release during edit mode
        SendKey(root, Key.Tab, pressed: true);
        SendKey(root, Key.Tab, pressed: false);
        Check(panels.CurrentPanel == PanelHost.Scoreboard && overlay.ActivePanelId == PanelHost.Scoreboard,
            "Held shortcut Tab wakes Scoreboard and stays open on key release in edit mode");

        // First Esc returns from secondary panel to main HUD edit without closing edit mode
        SendKey(root, Key.Escape, pressed: true);
        Check(string.IsNullOrEmpty(panels.CurrentPanel) && hud.IsLayoutEditMode && overlay.ActivePanelId is null,
            "First Esc in secondary panel edit returns to main HUD edit mode");

        hud.SetLayoutEditMode(false);
        panels.SetPreviewMode(false);
        panels.CloseAll();

        // Outside edit mode, opening MapPanel preserves custom scale and opacity (not overwritten by UiMotion.Present)
        mapLayout.OffsetX = -30f;
        mapLayout.OffsetY = 25f;
        mapLayout.Scale = 0.82f;
        mapLayout.Opacity = 0.73f;
        SendKey(root, Key.M, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Map
              && MathF.Abs(mapCtrl.Scale.X - 0.82f) < 0.01f
              && MathF.Abs(mapCtrl.Modulate.A - 0.73f) < 0.01f,
            "Opening MapPanel in normal mode preserves custom scale (82%) and opacity (73%)");
        panels.CloseAll();

        settingsData.ResetAllHudLayouts();
        settingsData.ShowMinimap = savedMinimapVisible;
        settingsData.MinimapCollapsed = savedMinimapCollapsed;
        root.Settings.NotifyChanged();
        root.Size = originalSize;
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        // 17. Vehicle slot switching (1 -> 3 -> 7), PNX-Bin v1 demuxing, and CustomProtocolRenderer
        var upperRightSlot = hud.GetNode<HudSlotContainer>("%UpperRightSlot");
        root.Store!.SelectRobot(1, TeamSide.Red);
        Check(upperLeftSlot.MountedWidgetId == VehicleProfileRegistry.WidgetSuperCapCompass
              && upperRightSlot.MountedWidgetId == VehicleProfileRegistry.WidgetHeroLob
              && upperLeftSlot.GetChildCount() == 1
              && upperRightSlot.GetChildCount() == 1
              && customUi.HasOverlayWidget(VehicleProfileRegistry.OverlayAimBox),
            "Switching to Hero #1 mounts SuperCapCompass + HeroLob + AimOverlay without orphan nodes");

        root.Store.SelectRobot(3, TeamSide.Red);
        Check(upperLeftSlot.MountedWidgetId == VehicleProfileRegistry.WidgetSuperCapCompass
              && upperRightSlot.MountedWidgetId == VehicleProfileRegistry.WidgetInfantrySpinRune
              && upperLeftSlot.GetChildCount() == 1
              && upperRightSlot.GetChildCount() == 1
              && customUi.HasOverlayWidget(VehicleProfileRegistry.OverlayAimBox),
            "Switching to Infantry #3 mounts SuperCapCompass + InfantrySpinRune + AimOverlay without orphan nodes");

        root.Store.SelectRobot(7, TeamSide.Red);
        Check(upperLeftSlot.MountedWidgetId == VehicleProfileRegistry.WidgetSuperCapCompass
              && upperRightSlot.MountedWidgetId == VehicleProfileRegistry.WidgetSentryNav
              && upperLeftSlot.GetChildCount() == 1
              && upperRightSlot.GetChildCount() == 1
              && customUi.HasOverlayWidget(VehicleProfileRegistry.OverlayAimBox),
            "Switching to Sentry #7 mounts SuperCapCompass + SentryNav + AimOverlay without orphan nodes");

        AimOverlayFrameReceivedEvent? selfTestAim = null;
        using (root.Bus.Subscribe<AimOverlayFrameReceivedEvent>(e => selfTestAim = e))
        {
            var common = new CommonVehicleExtension(23800, 90, 2, 1250, -300, 0x01u);
            var mpc = new AimMpcTelemetry(5150, 4920, 540, (byte)((1 << 4) | 2), 0x07);
            var aim = new AimOverlayFrame(2, 4, 5000, 5000, 28, 36, 420, 1, 0.0, mpc);
            var sentry = new SentryCustomTelemetry(1, 1300, 750, true, 0x0102);
            var okEncode = PnxBinCodec.TryEncodeDownlink(
                PnxBinCodec.SchemaSentry, 1, common, aim, null, null, sentry, null, null, out var pnxFrame, out _);
            Check(okEncode, "SelfTest builds valid PNX-Bin v1 frame");
            root.Bus.Publish(new CustomByteBlockReceivedEvent(pnxFrame));
            Check(root.Store.State.VehicleCustom.HasData
                  && selfTestAim is not null
                  && MathF.Abs(selfTestAim.Frame.CenterXNormalized - 0.5f) < 0.001f
                  && selfTestAim.Frame.Mpc == mpc,
                "Injecting PNX-Bin v1 frame updates VehicleCustom.HasData, 0..10000 center norm, and AimMpcTelemetry");
        }

        var renderer = root.CustomProtocolRenderer;
        var gfxCmd = CustomProtocolRenderer.BuildSingleFigureCommand(
            nameId: 0x001122u,
            operateType: 1,
            figureType: 1,
            layer: 2,
            colorId: 6,
            width: 3,
            startX: 860,
            startY: 460,
            detailsCOrRadius: 0,
            endX: 1060,
            endY: 620);
        root.Bus.Publish(new CustomByteBlockReceivedEvent(gfxCmd));
        Check(renderer.PrimitiveCount == 1, "Non-private graphic frame registers primitive in CustomProtocolRenderer");
        renderer.ClearAll();
        Check(renderer.PrimitiveCount == 0, "CustomProtocolRenderer.ClearAll() resets primitive count to 0");

        // 18. M3 MultiClientConfig round-trip, CommandArbiter idempotency & SettingsPanel multi-client controls
        var mcData = new UserSettingsData();
        mcData.ApplyRawValues(new Dictionary<string, object?>
        {
            ["client_role"] = "primary",
            ["relay_host"] = "127.0.0.1",
            ["relay_port"] = 14555,
            ["team_sync_mode"] = "off",
        });
        mcData.ApplyRawValues(new Dictionary<string, object?>
        {
            ["relay_port"] = 99999,
        });
        var mcCfg = mcData.ToMultiClientConfig();
        Check(mcCfg.Role == ClientRole.Primary && mcCfg.RelayHost == "127.0.0.1" && mcCfg.RelayPort == 14555,
            "MultiClientConfig persists valid role/host/port and rejects out-of-range port");

        var selfTestNow = 1.0;
        var stubTransport = new SelfTestCommandTransport();
        var selfTestArbiter = new CommandArbiter(stubTransport, "pri-self", () => selfTestNow);
        var selfTestPrimary = new ArbitratedCommandTransport(selfTestArbiter, "pri-self");
        Check(selfTestPrimary.PurchaseAmmo(20, 17).Accepted, "CommandArbiter accepts initial PurchaseAmmo");
        selfTestNow = 1.4;
        var selfTestDup = selfTestPrimary.PurchaseAmmo(20, 17);
        Check(!selfTestDup.Accepted && selfTestDup.Message == CommandArbiter.DuplicateCommandRejectedMessage,
            "CommandArbiter deduplicates repeated PurchaseAmmo within 1.5s");
        Check(stubTransport.PurchaseCalls == 1, "Deduplicated command executes inner transport only once");

        panels.ShowPanel(PanelHost.Settings);
        if (settingsPanel is not null)
        {
            var loginBox = settingsPanel.Body.GetNode<Control>("Login").GetGlobalRect();
            var loginStatusRect = settingsPanel.LoginStatusLabel.GetGlobalRect();
            var roleRect = settingsPanel.ClientRoleChoice.GetGlobalRect();
            var portRect = settingsPanel.RelayPortEdit.GetGlobalRect();
            var statusRect = settingsPanel.RelayStatusLabel.GetGlobalRect();
            Check(settingsPanel.ClientRoleChoice.Visible && settingsPanel.RelayPortEdit.Visible && settingsPanel.RelayStatusLabel.Visible,
                "SettingsPanel multi-client controls are visible");
            Check(loginBox.Encloses(roleRect) && loginBox.Encloses(portRect) && loginBox.Encloses(statusRect),
                "SettingsPanel multi-client controls stay inside Login section");
            Check(!loginStatusRect.Intersects(roleRect) && !roleRect.Intersects(portRect) && !roleRect.Intersects(statusRect),
                $"SettingsPanel multi-client controls do not overlap Login status or each other (login={loginStatusRect}, role={roleRect}, port={portRect}, status={statusRect})");
            Check(settingsPanel.TeamSyncModeChoice is not null
                  && settingsPanel.TeamSyncModeChoice.Visible
                  && settingsPanel.TeamSyncModeChoice.Selected == (int)TeamSyncMode.Off,
                "SettingsPanel TeamSyncModeChoice is visible and defaults to Off");
        }
        panels.CloseAll();

        // 19. M4 TacticalMacroKind.FocusTarget updates Store.State.TeamCoordination
        Check(root.Commands.SendTacticalMacro(TacticalMacroKind.FocusTarget, new NormalizedPoint(0.42f, 0.63f), enemyId: 4, isHighSpeedSpin: true),
            "SendTacticalMacro dispatches FocusTarget in demo mode");
        Check(root.Store.State.TeamCoordination.ActiveFocus?.EnemyId == 4
              && root.Store.State.TeamCoordination.ActiveFocus.IsHighSpeedSpin,
            "TeamCoordination.ActiveFocus updates EnemyId=4 and IsHighSpeedSpin=true");

        // 20. RuntimeSessionHost lifecycle & demo telemetry transitions
        var hostBus = new RmClient.Core.Events.EventBus();
        var hostStore = new TerminalStore(hostBus, DemoScenario.CreateInitialState);
        var hostCmds = new TerminalCommands(hostStore);
        var hostDisp = new GodotMainThreadDispatcher();
        using var host = new RuntimeSessionHost(hostStore, hostCmds, hostDisp, () => { }, _ => { }, _ => { });
        var baseMqtt = new MqttConnectionConfig(false, "127.0.0.1", 3333, "3", "nested");
        var baseMulti = new MultiClientConfig(ClientRole.Standalone, "127.0.0.1", 13333, TeamSyncMode.Off, "127.0.0.1", 13400, false);

        host.Sync(baseMqtt, baseMulti, staticDemo: false);
        var initialClock = hostStore.State.RemainingSeconds;
        host.Tick(1.1);
        Check(hostStore.State.RemainingSeconds < initialClock, "Normal demo mode advances RemainingSeconds on Tick(1.1)");

        var prevTelemetry = host.Telemetry;
        var coordMulti = baseMulti with { TeamSyncMode = TeamSyncMode.MapClickMacro };
        host.Sync(baseMqtt, coordMulti, staticDemo: false);
        Check(ReferenceEquals(host.Telemetry, prevTelemetry), "Changing TeamSyncMode does not recreate Telemetry instance");

        var secondaryMulti = coordMulti with { Role = ClientRole.Secondary };
        host.Sync(baseMqtt, secondaryMulti, staticDemo: false);
        host.Sync(baseMqtt, baseMulti, staticDemo: false);
        var resumedClock = hostStore.State.RemainingSeconds;
        host.Tick(1.1);
        Check(hostStore.State.RemainingSeconds < resumedClock, "Returning from Secondary to normal demo resumes RemainingSeconds");

        var staticStore = new TerminalStore(new RmClient.Core.Events.EventBus(), DemoScenario.CreateInitialState);
        using var staticHost = new RuntimeSessionHost(staticStore, new TerminalCommands(staticStore), hostDisp, () => { }, _ => { }, _ => { });
        staticHost.Sync(baseMqtt, baseMulti, staticDemo: true);
        var staticClock = staticStore.State.RemainingSeconds;
        staticHost.Tick(1.1);
        Check(staticStore.State.RemainingSeconds == staticClock, "Static demo mode keeps RemainingSeconds unchanged on Tick(1.1)");

        CheckKeyboardRelease(Check);
        CheckSettingsRoundTrip(Check);
        root.Store.ResetDemo();

        GD.Print($"Godot C# SelfTest summary: {checks - failures.Count}/{checks} passed, {failures.Count} failed.");
        root.GetTree().Quit(failures.Count == 0 ? 0 : 1);
    }

    private static void CheckKeyboardRelease(Action<bool, string> check)
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var transport = new SelfTestCommandTransport();
        commands.SetTransport(transport);
        uint keys = 0;
        using var bridge = new InputUplinkBridge(commands, new UserSettingsService(store.Bus), () => keys);
        using var mouse = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true };
        const double tick = 0.02;

        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.Count == 0, "Initially idle keyboard/mouse does not send frames");
        keys = 1;
        bridge.Tick(tick, combatInputAllowed: true);
        keys = 0;
        bridge.Tick(tick, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (0, 0, 0, false, false, 1u, false), default }),
            "Releasing the last keyboard key sends exactly one neutral frame");

        transport.KeyboardCalls.Clear();
        bridge.OnInputEvent(mouse, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        mouse.Pressed = false;
        bridge.OnInputEvent(mouse, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (0, 0, 0, true, false, 0u, false), default }),
            "Releasing the last mouse button sends exactly one neutral frame");

        transport.KeyboardCalls.Clear();
        keys = 2;
        bridge.Tick(tick, combatInputAllowed: true);
        transport.AcceptKeyboard = false;
        bridge.Tick(tick, combatInputAllowed: false);
        transport.AcceptKeyboard = true;
        bridge.Tick(tick, combatInputAllowed: false);
        bridge.Tick(tick, combatInputAllowed: false);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (0, 0, 0, false, false, 2u, false), default, default }),
            "Suppression releases held input without resampling keys and retries a rejected release");
        check(bridge.KeyboardFramesSent == 6, "Rejected release does not count as a sent frame");

        transport.KeyboardCalls.Clear();
        using var motion = new InputEventMouseMotion { Relative = new Vector2(3f, 0f) };
        keys = 0;
        bridge.OnInputEvent(motion, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (3, 0, 0, false, false, 0u, false) }),
            "Pure relative motion does not require an extra release frame");
    }

    private static void CheckSettingsRoundTrip(Action<bool, string> check)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("rmclient-settings-test-");
        try
        {
            var path = System.IO.Path.Combine(dir.FullName, "settings.json");
            var source = new UserSettingsService(new RmClient.Core.Events.EventBus(), new Settings.GodotSettingsRepository(path));
            source.Current.MqttPort = 4333;
            source.Current.VideoPort = 4334;
            source.Current.RelayPort = 14333;
            source.Current.FpsLimit = 144;
            source.Current.InputUplinkHz = 50;
            source.Current.Volume = 42.5f;
            check(source.Save() == 0, "Non-default settings save to JSON");

            var loaded = new UserSettingsService(new RmClient.Core.Events.EventBus(), new Settings.GodotSettingsRepository(path));
            check(loaded.Load() == 0, "A new service reloads the saved JSON");
            check(loaded.Current.MqttPort == 4333 && loaded.Current.VideoPort == 4334 && loaded.Current.RelayPort == 14333,
                "MQTT, video and relay ports survive a JSON round trip");
            check(loaded.Current.FpsLimit == 144 && loaded.Current.InputUplinkHz == 50,
                "Frame and input uplink rates survive a JSON round trip");
            check(loaded.Current.Volume == 42.5f, "Fractional settings still survive a JSON round trip");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static void CheckMarkerEchoes(AppRoot root, ArenaMap map, ArenaMap minimap, Action<bool, string> check)
    {
        var position = new NormalizedPoint(0.4f, 0.5f);
        var local = new MapMarkerSubmittedEvent(position, MapMarkerKind.Attack, TerminalCommands.TeamReceiver);
        var remote = new RemoteMapMarkerReceivedEvent(new NormalizedPoint(0.401f, 0.5f), MapMarkerKind.Attack, 0, 1, 0, 0);
        var other = new MapMarkerSubmittedEvent(position, MapMarkerKind.Defend, TerminalCommands.TeamReceiver);
        void Publish(bool isLocal)
        {
            if (isLocal) root.Bus.Publish(local);
            else root.Bus.Publish(remote);
        }
        void Expect(int count, string reason) => check(map.MarkerCount == count && minimap.MarkerCount == count,
            $"{reason}: map={map.MarkerCount}, minimap={minimap.MarkerCount}, expected={count}");

        var savedClock = map.MarkerClock;
        ulong now = 0;
        map.MarkerClock = () => now;
        try
        {
            foreach (var localFirst in new[] { true, false })
            {
                var order = localFirst ? "local-first" : "remote-first";
                map.ClearMarkers();
                Publish(localFirst);
                root.Bus.Publish(other);
                Expect(2, $"{order} keeps an intervening mark of another kind");
                now += ArenaMap.EchoWindowMs;
                Publish(!localFirst);
                Expect(2, $"{order} pairs at the deadline across an intervening kind");
                Publish(!localFirst);
                Expect(3, $"{order} cannot reuse a consumed echo");

                minimap.ClearMarkers();
                Publish(localFirst);
                now++;
                Publish(localFirst);
                Expect(2, $"{order} retains repeated marks from one source");
                Publish(!localFirst);
                now += ArenaMap.EchoWindowMs;
                Publish(!localFirst);
                Expect(2, $"{order} pairs each repeat once, oldest pending first");

                map.ClearMarkers();
                Publish(localFirst);
                now += ArenaMap.EchoWindowMs + 1;
                Publish(!localFirst);
                Expect(2, $"{order} does not merge an expired match");
            }

            map.ClearMarkers();
            root.Bus.Publish(local);
            root.Bus.Publish(other);
            minimap.UndoLastMarker();
            root.Bus.Publish(remote);
            Expect(1, "Undo on the minimap preserves the remaining pending mark");
            root.Bus.Publish(local);
            map.UndoLastMarker();
            root.Bus.Publish(remote);
            Expect(2, "Undo removes only the deleted mark's pairing eligibility");
            minimap.ClearMarkers();
            root.Bus.Publish(local);
            Expect(1, "Clear removes pending echoes in both views");
        }
        finally
        {
            map.ClearMarkers();
            map.MarkerClock = savedClock;
        }
    }

    private static Rect2? ComputeActualZoneVisualRect(BattleHud hud, string zoneId)
    {
        var nodes = new List<Control?>();
        switch (zoneId)
        {
            case HudElementIds.TopBar:
                nodes.AddRange(new Control?[]
                {
                    hud.GetNodeOrNull<Control>("MatchPlate"),
                    hud.GetNodeOrNull<Control>("%Round"), hud.GetNodeOrNull<Control>("%Time"),
                    hud.GetNodeOrNull<Control>("%RedScore"), hud.GetNodeOrNull<Control>("ScoreSep"),
                    hud.GetNodeOrNull<Control>("%BlueScore"), hud.GetNodeOrNull<Control>("EconomyPlate"),
                    hud.GetNodeOrNull<Control>("%Credits"), hud.GetNodeOrNull<Control>("RedLogo"),
                    hud.GetNodeOrNull<Control>("BlueLogo"), hud.GetNodeOrNull<Control>("%RedBaseHealth"),
                    hud.GetNodeOrNull<Control>("BaseCaption"), hud.GetNodeOrNull<Control>("%BlueBaseHealth"),
                    hud.GetNodeOrNull<Control>("%RedBaseBar"), hud.GetNodeOrNull<Control>("%BlueBaseBar"),
                    hud.GetNodeOrNull<Control>("%RedOutpost"), hud.GetNodeOrNull<Control>("%BlueOutpost"),
                    hud.GetNodeOrNull<Control>("%RedOutpostBar"), hud.GetNodeOrNull<Control>("%BlueOutpostBar"),
                    hud.GetNodeOrNull<Control>("AliveRedPlate"), hud.GetNodeOrNull<Control>("%AliveRed"),
                    hud.GetNodeOrNull<Control>("AliveBluePlate"), hud.GetNodeOrNull<Control>("%AliveBlue"),
                    hud.GetNodeOrNull<Control>("%DemoBadge"), hud.GetNodeOrNull<Control>("%VideoStatus"),
                });
                break;
            case HudElementIds.UpperLeftSlot:
                nodes.Add(hud.GetNodeOrNull<Control>("%UpperLeftSlot"));
                break;
            case HudElementIds.UpperRightSlot:
                nodes.Add(hud.GetNodeOrNull<Control>("%UpperRightSlot"));
                break;
            case HudElementIds.Minimap:
                nodes.Add(hud.GetNodeOrNull<Control>("%MinimapDock"));
                break;
            case HudElementIds.RedSquad:
                nodes.Add(hud.GetNodeOrNull<Control>("RedSquadTitle"));
                nodes.Add(hud.GetNodeOrNull<Control>("RedSquadTick"));
                foreach (var child in hud.GetChildren())
                {
                    if (child is RobotCard rc && rc.Side != "blue") nodes.Add(rc);
                }
                break;
            case HudElementIds.BlueSquad:
                nodes.Add(hud.GetNodeOrNull<Control>("BlueSquadTitle"));
                nodes.Add(hud.GetNodeOrNull<Control>("BlueSquadTick"));
                foreach (var child in hud.GetChildren())
                {
                    if (child is RobotCard rc && rc.Side == "blue") nodes.Add(rc);
                }
                break;
            case HudElementIds.LocalStatus:
                nodes.AddRange(new Control?[]
                {
                    hud.Portrait, hud.GetNodeOrNull<Control>("ActiveIdPlate"),
                    hud.GetNodeOrNull<Control>("%ActiveId"), hud.GetNodeOrNull<Control>("%LocalHealth"),
                    hud.GetNodeOrNull<Control>("%Ammo"), hud.GetNodeOrNull<Control>("%CombatState"),
                    hud.GetNodeOrNull<Control>("AmmoLabel"), hud.GetNodeOrNull<Control>("%EnergyBar"),
                    hud.GetNodeOrNull<Control>("%LocalHealthBar"), hud.GetNodeOrNull<Control>("%BufferText"),
                    hud.GetNodeOrNull<Control>("%HeatText"), hud.GetNodeOrNull<Control>("%BufferBar"),
                    hud.GetNodeOrNull<Control>("ExchangePrompt"), hud.GetNodeOrNull<Control>("RunePrompt"),
                });
                break;
            case HudElementIds.Messages:
                nodes.AddRange(new Control?[]
                {
                    hud.GetNodeOrNull<Control>("SystemFrame"), hud.GetNodeOrNull<Control>("SystemTag"),
                    hud.GetNodeOrNull<Control>("%SystemEvents"), hud.GetNodeOrNull<Control>("RobotFrame"),
                    hud.GetNodeOrNull<Control>("RobotTag"), hud.GetNodeOrNull<Control>("%RobotMessages"),
                });
                break;
            case HudElementIds.ModuleStatus:
                nodes.Add(hud.GetNodeOrNull<Control>("ModuleStatusBar"));
                break;
            case HudElementIds.MuzzleInfo:
                nodes.Add(hud.GetNodeOrNull<Control>("MuzzleLabel"));
                nodes.Add(hud.GetNodeOrNull<Control>("%MuzzleSpeed"));
                break;
        }

        var hasRect = false;
        var union = new Rect2();
        foreach (var node in nodes)
        {
            if (node is null || !node.Visible) continue;
            var rect = new Rect2(node.Position, node.Size * node.Scale);
            if (node is not MinimapDock && node is not HudSlotContainer)
            {
                foreach (var child in node.GetChildren())
                {
                    if (child is Control c && c.Visible)
                    {
                        var cr = new Rect2(node.Position + c.Position * node.Scale, c.Size * node.Scale);
                        rect = rect.Merge(cr);
                    }
                }
            }
            union = hasRect ? union.Merge(rect) : rect;
            hasRect = true;
        }
        return hasRect ? union : null;
    }

    private static bool RectNearlyEqual(Rect2 a, Rect2 b, float eps = 0.01f)
    {
        return MathF.Abs(a.Position.X - b.Position.X) <= eps
               && MathF.Abs(a.Position.Y - b.Position.Y) <= eps
               && MathF.Abs(a.Size.X - b.Size.X) <= eps
               && MathF.Abs(a.Size.Y - b.Size.Y) <= eps;
    }

    private static void SendKey(AppRoot root, Key key, bool pressed)
    {
        var ev = new InputEventKey
        {
            Keycode = key,
            PhysicalKeycode = key,
            Pressed = pressed,
        };
        root._Input(ev);
    }

    private static Button? FindButton(Node root, string text)
    {
        if (root is Button btn && btn.Visible && btn.Text == text)
        {
            return btn;
        }
        foreach (var child in root.GetChildren())
        {
            var found = FindButton(child, text);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static void PressButton(Node root, string text)
    {
        var btn = FindButton(root, text);
        btn?.EmitSignal(BaseButton.SignalName.Pressed);
    }

    private static LineEdit? FindLineEdit(Node root)
    {
        if (root is LineEdit edit && edit.Visible)
        {
            return edit;
        }
        foreach (var child in root.GetChildren())
        {
            var found = FindLineEdit(child);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private sealed class SelfTestCommandTransport : ICommandTransport
    {
        public bool IsLive => true;
        public int PurchaseCalls { get; private set; }
        public bool AcceptKeyboard { get; set; } = true;
        public List<(int X, int Y, int Z, bool Left, bool Right, uint Keys, bool Middle)> KeyboardCalls { get; } = new();

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            PurchaseCalls++;
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind) => new(true, "ok");
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) => new(true, "ok");
        public CommandDispatchResult TriggerRune() => new(true, "ok");
        public CommandDispatchResult RequestRespawn(bool paid) => new(true, "ok");
        public CommandDispatchResult SendAssembly(int operation, int difficulty) => new(true, "ok");
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) => new(true, "ok");
        public CommandDispatchResult SendSentryControl(int commandId) => new(true, "ok");
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm) => new(true, "ok");
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown)
        {
            KeyboardCalls.Add((mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown));
            return new(AcceptKeyboard, AcceptKeyboard ? "ok" : "test rejection");
        }
        public CommandDispatchResult SendCustomControl(byte[] data) => new(true, "ok");
    }
}
