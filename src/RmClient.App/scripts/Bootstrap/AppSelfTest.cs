using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.CustomProtocol;
using RmClient.App.Ui.Hud;
using RmClient.App.Ui.Panels;
using RmClient.App.Ui.Widgets;
using RmClient.Core.Commands;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Runtime;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Profiles;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Custom;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Headless/visible scene-tree integration verifier invoked via `-- --static-demo --self-test`.
/// Validates scene bindings, shortcut routing, all 10 panels, confirmation flows, map markers,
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

        try
        {
        var hud = root.GetNode<BattleHud>("%BattleHud");
        var panels = root.GetNode<PanelHost>("%PanelHost");
        var customUi = root.GetNode<CustomUiLayer>("%CustomUiLayer");

        // 1. Initial scene state & bindings
        Check(root.Store is not null && root.Commands is not null && root.Settings is not null, "Core services initialized");
        Check(string.IsNullOrEmpty(panels.CurrentPanel), "PanelHost starts closed");
        Check(hud.GetNode<Label>("%RedBaseHealth").Text == "5000 / 5000", "HUD binds red base health");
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
        Check(redOutpostBar.Ratio == 0.5f && blueOutpostBar.Ratio == 1f && redOutpostLabel.Text == "R 前哨 750/1500",
            "Red outpost health update fills only the red outpost bar to half");
        root.Store.UpdateBaseHealth(TeamSide.Blue, match.Blue.BaseHealth, match.Blue.BaseMaxHealth, 0);
        Check(blueOutpostBar.Ratio == 0f && redOutpostBar.Ratio == 0.5f && blueOutpostLabel.Text == "B 前哨 已摧毁",
            "Blue outpost destruction empties only the blue outpost bar and shows destroyed label");
        root.Store.UpdateBaseHealth(TeamSide.Red, match.Red.BaseHealth, match.Red.BaseMaxHealth, redOutpostHealth);
        root.Store.UpdateBaseHealth(TeamSide.Blue, match.Blue.BaseHealth, match.Blue.BaseMaxHealth, blueOutpostHealth);

        // 2. All 10 panels mutually exclusive + initial focus check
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
        panels.CloseAll();

        // 7. Rune / Dart stage panel check + RM2027 removed deployment hotkey K is inert
        SendKey(root, Key.U, pressed: true);
        Check(panels.CurrentPanel == PanelHost.Rune, "Key U opens rune panel");
        var runePanel = panels.GetPanel(PanelHost.Rune) as StagePanel;
        Check(runePanel is not null, "RunePanel opens as StagePanel");
        panels.CloseAll();
        SendKey(root, Key.K, pressed: true);
        Check(string.IsNullOrEmpty(panels.CurrentPanel), "Key K does not open any removed deployment panel");

        // 8. Settings visibility projection & CustomUiLayer
        root.Settings!.Current.ShowCrosshair = false;
        root.Settings.Current.ShowCrosshairHeatRing = false;
        root.Settings.Current.ShowMinimap = false;
        root.Settings.Current.ShowCustomUi = false;
        root.Settings.NotifyChanged();
        Check(!hud.Crosshair.Visible && !hud.Crosshair.ShowHeatRing && !hud.Minimap.Visible && !customUi.Visible,
            "SettingsChangedEvent projects HUD/CustomUi visibility and heat ring toggle");
        root.Settings.Current.ShowCrosshairHeatRing = true;
        root.Settings.NotifyChanged();
        Check(hud.Crosshair.ShowHeatRing, "Restoring ShowCrosshairHeatRing re-enables crosshair heat ring");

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
        if (settingsPanel is not null && !settingsPanel.IsInSubPage && FindLineEdit(settingsPanel) is null)
        {
            settingsPanel.OpenSubPage("network");
        }
        var hostEdit = settingsPanel is not null ? FindLineEdit(settingsPanel) : null;
        Check(hostEdit is not null, "SettingsPanel exposes LineEdit for MQTT host");
        if (hostEdit is not null)
        {
            hostEdit.GrabFocus();
            SendKey(root, Key.M, pressed: true);
            Check(panels.CurrentPanel == PanelHost.Settings, "Key M does not switch panel while LineEdit has focus");
            hostEdit.ReleaseFocus();
        }
        settingsPanel?.ShowHome();

        // 13. Multi-resolution video-locked layout drift check (idle, live 16:9, live 4:3, Texture2D)
        var originalSize = root.Size;
        var videoSurface = root.GetNode<VideoSurface>("%VideoSurface");
        root.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        var resolutions = new (string Label, Vector2 Size)[]
        {
            ("16:9", new Vector2(2560f, 1440f)),
            ("21:9", new Vector2(3413f, 1440f)),
            ("16:10", new Vector2(2560f, 1600f)),
            ("4:3", new Vector2(2560f, 1920f)),
        };

        // 13a. Idle (no live video, no texture): follows full VideoSurface rect without assuming 16:9
        videoSurface.SetLiveState(false, 0, 0);
        videoSurface.PresentTexture(null);
        foreach (var (label, res) in resolutions)
        {
            root.Size = res;
            var expectedIdle = new Rect2(Vector2.Zero, res);
            Check(RectNearlyEqual(videoSurface.ContentRect, expectedIdle), $"Idle VideoSurface.ContentRect matches {label} ({res.X:F0}x{res.Y:F0})");
            Check(RectNearlyEqual(new Rect2(root.VideoFrame.Position, root.VideoFrame.Size), expectedIdle), $"Idle VideoViewportFrame matches {label} rect");
            Check(RectNearlyEqual(hud.GetGlobalRect(), expectedIdle), $"Idle BattleHud matches {label} rect");
            Check(RectNearlyEqual(customUi.GetGlobalRect(), expectedIdle), $"Idle CustomUiLayer matches {label} rect");
            Check(RectNearlyEqual(panels.GetGlobalRect(), expectedIdle), $"Idle PanelHost matches {label} rect");
        }

        // 13b. Live 1920x1080 video: locks UI frame to actual 16:9 video border across aspect ratios
        videoSurface.SetLiveState(true, 1920, 1080);
        foreach (var (label, res) in resolutions)
        {
            root.Size = res;
            var expectedFrame = VideoSurface.ComputeFittedRect(res, new Vector2(1920f, 1080f));
            var frameRect = new Rect2(root.VideoFrame.Position, root.VideoFrame.Size);
            Check(RectNearlyEqual(videoSurface.ContentRect, expectedFrame), $"Live 1080p VideoSurface.ContentRect matches {label} ({expectedFrame})");
            Check(RectNearlyEqual(frameRect, expectedFrame), $"Live 1080p VideoViewportFrame matches {label} ({expectedFrame}) with 0 drift");
            Check(RectNearlyEqual(hud.GetGlobalRect(), expectedFrame), $"Live 1080p BattleHud matches {label} ({expectedFrame}) with 0 drift");
            Check(RectNearlyEqual(customUi.GetGlobalRect(), expectedFrame), $"Live 1080p CustomUiLayer matches {label} ({expectedFrame}) with 0 drift");
            Check(RectNearlyEqual(panels.GetGlobalRect(), expectedFrame), $"Live 1080p PanelHost matches {label} ({expectedFrame}) with 0 drift");
        }

        // 13c. Live non-16:9 video (1440x1080 on 2560x1440)
        root.Size = new Vector2(2560f, 1440f);
        videoSurface.SetLiveState(true, 1440, 1080);
        var expected43 = VideoSurface.ComputeFittedRect(new Vector2(2560f, 1440f), new Vector2(1440f, 1080f));
        Check(RectNearlyEqual(videoSurface.ContentRect, expected43)
              && RectNearlyEqual(new Rect2(root.VideoFrame.Position, root.VideoFrame.Size), expected43)
              && RectNearlyEqual(hud.GetGlobalRect(), expected43),
            $"Live 4:3 video locks VideoViewportFrame and BattleHud to {expected43}");

        // 13d. Presented Texture2D (800x600 on 2560x1440)
        videoSurface.SetLiveState(false, 0, 0);
        var sampleTex = ImageTexture.CreateFromImage(Image.CreateEmpty(800, 600, false, Image.Format.Rgba8));
        videoSurface.PresentTexture(sampleTex);
        var expectedTexRect = VideoSurface.ComputeFittedRect(new Vector2(2560f, 1440f), new Vector2(800f, 600f));
        Check(RectNearlyEqual(videoSurface.ContentRect, expectedTexRect)
              && RectNearlyEqual(new Rect2(root.VideoFrame.Position, root.VideoFrame.Size), expectedTexRect)
              && RectNearlyEqual(hud.GetGlobalRect(), expectedTexRect),
            $"Presented 800x600 Texture2D locks VideoViewportFrame and BattleHud to {expectedTexRect}");
        videoSurface.PresentTexture(null);
        var restoredIdle = new Rect2(Vector2.Zero, new Vector2(2560f, 1440f));
        Check(RectNearlyEqual(videoSurface.ContentRect, restoredIdle) && RectNearlyEqual(hud.GetGlobalRect(), restoredIdle),
            "Clearing Texture2D restores VideoViewportFrame and BattleHud to full rect");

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
            var navRect = settingsPanel.NavRailControl.GetGlobalRect();
            var pageHostRect = settingsPanel.PageHostControl.GetGlobalRect();
            var actionBarRect = settingsPanel.ActionBarControl.GetGlobalRect();
            Check(panelRect.Encloses(navRect) && panelRect.Encloses(pageHostRect) && panelRect.Encloses(actionBarRect),
                "SettingsPanel NavRail, PageHost and ActionBar stay inside panel bounds");
            Check(!navRect.Intersects(pageHostRect), "SettingsPanel NavRail and PageHost do not overlap");
            Check(!pageHostRect.Intersects(actionBarRect) && !actionBarRect.Intersects(footerRect),
                "SettingsPanel ActionBar sits cleanly between PageHost and Footer");
            var pageHost = settingsPanel.PageHostControl;
            foreach (var pageId in new[]
            {
                SettingsPanel.PageMatch,
                SettingsPanel.PageControls,
                SettingsPanel.PageVideo,
                SettingsPanel.PageNetwork,
                SettingsPanel.PageLayout,
                SettingsPanel.PageHotkeys,
            })
            {
                settingsPanel.SelectPage(pageId);
                var activePage = settingsPanel.GetPage(pageId);
                var hostRect = pageHost.GetGlobalRect();
                var activeRect = activePage?.GetGlobalRect() ?? default;
                Check(activePage is not null && activePage.Visible && hostRect.Encloses(activeRect),
                    $"SettingsPanel page '{pageId}' fits inside PageHost bounds (host={hostRect}, page={activeRect})");
            }
            settingsPanel.SelectPage(SettingsPanel.PageMatch);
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
        Check(!hud.GetNode<Control>("ExpBar").Visible && hud.GetNode<Control>("LocalLevelLabel").Visible,
            "Heavy has no experience bar but shows its level when Level > 0");
        Check(upperLeftSlot.MountedWidgetId == VehicleProfileRegistry.WidgetSuperCapCompass
              && upperRightSlot.MountedWidgetId == VehicleProfileRegistry.WidgetHeavyLob
              && upperLeftSlot.GetChildCount() == 1
              && upperRightSlot.GetChildCount() == 1
              && customUi.HasOverlayWidget(VehicleProfileRegistry.OverlayAimBox),
            "Switching to Heavy #1 mounts SuperCapCompass + HeavyLob + AimOverlay without orphan nodes");
        Check(!root.Store.SelectRobot(2, TeamSide.Red), "Reserved RM2027 robot ID 2 cannot be selected");

        root.Store.SelectRobot(3, TeamSide.Red);
        Check(hud.GetNode<Control>("ExpBar").Visible && hud.GetNode<Control>("LocalLevelLabel").Visible,
            "Returning to infantry restores experience and level");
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
                PnxBinCodec.SchemaSentry, 1, common, aim, null, null, sentry, null, out var pnxFrame, out _);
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
        var movedCmd = CustomProtocolRenderer.BuildSingleFigureCommand(
            nameId: 0x001122u,
            operateType: 2,
            figureType: 1,
            layer: 3,
            colorId: 6,
            width: 3,
            startX: 860,
            startY: 460,
            detailsCOrRadius: 0,
            endX: 1060,
            endY: 620);
        root.Bus.Publish(new CustomByteBlockReceivedEvent(movedCmd));
        Check(renderer.PrimitiveCount == 1, "Moving same-name graphic across layers replaces prior layer entry");
        renderer.ClearAll();
        Check(renderer.PrimitiveCount == 0, "CustomProtocolRenderer.ClearAll() resets primitive count to 0");

        // 0x0110 character payload slices by details_b byte length before UTF-8 decoding
        var charBuf = new byte[47];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(charBuf, 0x0110);
        charBuf[2] = 0x33;
        var word = 1u | (7u << 3) | (1u << 6) | (2u << 23); // details_b = 2 bytes
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(charBuf.AsSpan(5), word);
        charBuf[17] = (byte)'O';
        charBuf[18] = (byte)'K';
        charBuf[19] = (byte)'X';
        root.Bus.Publish(new CustomByteBlockReceivedEvent(charBuf));
        Check(renderer.PrimitiveCount == 1, "CustomProtocolRenderer registers 0x0110 character primitive");
        renderer.ClearAll();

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
            settingsPanel.SelectPage(SettingsPanel.PageMatch);
            var matchPage = settingsPanel.GetPage(SettingsPanel.PageMatch);
            var loginStatusRect = settingsPanel.LoginStatusLabel.GetGlobalRect();
            Check(settingsPanel.LoginStatusLabel.IsVisibleInTree() && matchPage is not null && matchPage.GetGlobalRect().Encloses(loginStatusRect),
                "SettingsPanel LoginStatusLabel is visible inside Match page");

            settingsPanel.SelectPage(SettingsPanel.PageNetwork);
            var networkPage = settingsPanel.GetPage(SettingsPanel.PageNetwork);
            var networkBox = networkPage!.GetGlobalRect();
            var roleRect = settingsPanel.ClientRoleChoice.GetGlobalRect();
            var portRect = settingsPanel.RelayPortEdit.GetGlobalRect();
            var statusRect = settingsPanel.RelayStatusLabel.GetGlobalRect();
            Check(settingsPanel.ClientRoleChoice.IsVisibleInTree() && settingsPanel.RelayPortEdit.IsVisibleInTree() && settingsPanel.RelayStatusLabel.IsVisibleInTree(),
                "SettingsPanel multi-client controls are visible on network page");
            Check(networkBox.Encloses(roleRect) && networkBox.Encloses(portRect) && networkBox.Encloses(statusRect),
                "SettingsPanel multi-client controls stay inside network page");
            Check(!roleRect.Intersects(portRect) && !roleRect.Intersects(statusRect) && !portRect.Intersects(statusRect),
                $"SettingsPanel multi-client controls do not overlap each other (role={roleRect}, port={portRect}, status={statusRect})");
            Check(settingsPanel.TeamSyncModeChoice is not null
                  && settingsPanel.TeamSyncModeChoice.IsVisibleInTree()
                  && settingsPanel.TeamSyncModeChoice.Selected == (int)TeamSyncMode.Off,
                "SettingsPanel TeamSyncModeChoice is visible on network page and defaults to Off");
            settingsPanel.SelectPage(SettingsPanel.PageMatch);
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
        using var host = new RuntimeSessionHost(hostStore, hostCmds, hostDisp, _ => { }, _ => { });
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
        using var staticHost = new RuntimeSessionHost(staticStore, new TerminalCommands(staticStore), hostDisp, _ => { }, _ => { });
        staticHost.Sync(baseMqtt, baseMulti, staticDemo: true);
        var staticClock = staticStore.State.RemainingSeconds;
        staticHost.Tick(1.1);
        Check(staticStore.State.RemainingSeconds == staticClock, "Static demo mode keeps RemainingSeconds unchanged on Tick(1.1)");

        // 20b. RuntimeSessionHost secondary radar format detection, failed-listener recovery, and CLI precedence
        var secondaryRole = new MultiClientConfig(ClientRole.Secondary, "127.0.0.1", 13333, TeamSyncMode.Off);
        Check(RuntimeSessionHost.HasTransportChanged(baseMqtt, baseMqtt with { RadarWireFormat = "flat" }, secondaryRole, secondaryRole),
            "Secondary detects RadarWireFormat change even when direct MQTT is disabled");
        Check(!RuntimeSessionHost.HasTransportChanged(baseMqtt, baseMqtt with { RadarWireFormat = " NESTED " }, secondaryRole, secondaryRole),
            "Secondary ignores equivalent RadarWireFormat spelling");

        {
            using var occupiedRelay = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            occupiedRelay.ExclusiveAddressUse = true;
            occupiedRelay.Start();
            var occupiedPort = ((System.Net.IPEndPoint)occupiedRelay.LocalEndpoint).Port;
            var retryStore = new TerminalStore(new RmClient.Core.Events.EventBus(), DemoScenario.CreateInitialState);
            var relayStates = new List<RmClient.Core.Events.Runtime.RelayRuntimeState>();
            using var relaySub = retryStore.Bus.Subscribe<RmClient.Core.Events.Runtime.MultiClientTopologyChangedEvent>(e => relayStates.Add(e.RelayState));
            using var retryHost = new RuntimeSessionHost(retryStore, new TerminalCommands(retryStore), hostDisp, _ => { }, _ => { });
            var primaryCfg = new MultiClientConfig(ClientRole.Primary, "127.0.0.1", occupiedPort, TeamSyncMode.Off);
            retryHost.Sync(baseMqtt, primaryCfg, staticDemo: true);
            Check(relayStates.Count > 0 && relayStates[^1] == RmClient.Core.Events.Runtime.RelayRuntimeState.Failed,
                "Occupied relay port reports Failed");
            occupiedRelay.Stop();
            retryHost.Sync(baseMqtt, primaryCfg, staticDemo: true);
            Check(relayStates[^1] == RmClient.Core.Events.Runtime.RelayRuntimeState.Listening,
                "Re-syncing same Primary config recovers Listening after port release");
        }

        {
            using var occupiedLan = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            occupiedLan.ExclusiveAddressUse = true;
            occupiedLan.Start();
            var lanPort = ((System.Net.IPEndPoint)occupiedLan.LocalEndpoint).Port;
            var lanStore = new TerminalStore(new RmClient.Core.Events.EventBus(), DemoScenario.CreateInitialState);
            using var lanHost = new RuntimeSessionHost(lanStore, new TerminalCommands(lanStore), hostDisp, _ => { }, _ => { });
            var lanCfg = new MultiClientConfig(ClientRole.Standalone, "127.0.0.1", 13333, TeamSyncMode.LanHub, "127.0.0.1", lanPort, true);
            lanHost.Sync(baseMqtt, lanCfg, staticDemo: true);
            Check(lanHost.CoordinationTransport is null, "Occupied LanHub port leaves CoordinationTransport null");
            occupiedLan.Stop();
            lanHost.Sync(baseMqtt, lanCfg, staticDemo: true);
            Check(lanHost.CoordinationTransport?.IsActive == true,
                "Re-syncing same LanHub config starts hub after port release");
        }

        {
            var cliSettings = new UserSettingsData { ClientRole = ClientRole.Secondary, TeamSyncMode = TeamSyncMode.LanHub };
            Check(StartupOptionsResolver.ResolveConfigPath(["--role=secondary", "--role=primary"]) is null,
                "A final primary role uses the primary settings file");
            Check(!StartupOptionsResolver.ResolveMqttConfig(cliSettings, ["--mqtt", "--mqtt-client-id=102"]).Enabled,
                "A reserved CLI ID cannot start MQTT with a fallback identity");
            Check(StartupOptionsResolver.ResolveMqttConfig(cliSettings, ["--mqtt", "--mqtt-client-id=105"]).ClientId == "105",
                "Blue infantry 5 is a valid CLI identity");
            var demoThenMqttArgs = new[] { "--demo", "--mqtt" };
            Check(StartupOptionsResolver.ResolveMqttConfig(cliSettings, demoThenMqttArgs).Enabled
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, demoThenMqttArgs).Role == ClientRole.Secondary
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, demoThenMqttArgs).TeamSyncMode == TeamSyncMode.LanHub,
                "--demo --mqtt applies last mode flag consistently across MQTT and MultiClient");
            var mqttThenDemoArgs = new[] { "--mqtt", "--demo" };
            Check(!StartupOptionsResolver.ResolveMqttConfig(cliSettings, mqttThenDemoArgs).Enabled
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, mqttThenDemoArgs).Role == ClientRole.Standalone
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, mqttThenDemoArgs).TeamSyncMode == TeamSyncMode.Off,
                "--mqtt --demo forces demo mode consistently across MQTT and MultiClient");
            var staticOverrideArgs = new[] { "--static-demo", "--mqtt" };
            Check(!StartupOptionsResolver.ResolveMqttConfig(cliSettings, staticOverrideArgs).Enabled
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, staticOverrideArgs).Role == ClientRole.Standalone
                  && StartupOptionsResolver.ResolveMultiClientConfig(cliSettings, staticOverrideArgs).TeamSyncMode == TeamSyncMode.Off,
                "--static-demo overrides --mqtt consistently");
        }

        CheckKeyboardRelease(Check);
        CheckSettingsRoundTrip(Check);
        CheckOfficial176Features(root, hud, panels, Check);
        CheckSwarmUpdates(root, panels, Check);
        CheckRobotIconCatalog(Check);

        Check(root.MouseFilter == Control.MouseFilterEnum.Ignore, "Root OperatorTerminal has MouseFilter.Ignore");
        Check(hud.GetNode<Button>("%RunePrompt").Text == "U", "RunePrompt hotkey label defaults to U");

        root.Store.UpdateEnemyCredits(420, "雷达");
        var enemyCredits = hud.GetNode<Label>("%EnemyCredits");
        var videoStatus = hud.GetNode<Label>("%VideoStatus");
        Check(enemyCredits.Visible && !enemyCredits.GetRect().Intersects(videoStatus.GetRect()),
            "EnemyCredits is visible and does not overlap VideoStatus");
        root.Settings.Current.GetHudLayout(HudElementIds.TopBar).Visible = false;
        root.Settings.NotifyChanged();
        Check(!enemyCredits.Visible, "Hiding TopBar hides EnemyCredits");
        root.Settings.Current.GetHudLayout(HudElementIds.TopBar).Visible = true;
        root.Settings.NotifyChanged();
        Check(enemyCredits.Visible, "Showing TopBar restores EnemyCredits visibility");

        var netSettingsPanel = panels.GetPanel(PanelHost.Settings) as Ui.Panels.SettingsPanel;
        var netPage = netSettingsPanel?.GetPage("network");
        Check(netPage is not null && netPage.GetInitialFocusControl() is not LineEdit,
            "NetworkMultiClientSettingsPage initial focus control is not a LineEdit");

        root.Store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Blue, 5));
        Check(!hud.StatusOverlay.IsRespawnVisible, "Offline startup does not imply death");
        panels.ShowPanel(PanelHost.Scoreboard);
        var blueRows = panels.GetPanel(PanelHost.Scoreboard)!.GetNode<Control>("Body/BlueTeam");
        var rowLabels = new List<Label>();
        CollectNodes(blueRows, rowLabels);
        Check(rowLabels.Any(label => label.Text == "5" && label.IsVisibleInTree()),
            "Live scoreboard shows blue infantry 5 in the sixth row");
        root.Store.UpdateRobotHealth(TeamSide.Blue, 5, 0);
        Check(hud.StatusOverlay.IsDeadNoticeVisible && !hud.StatusOverlay.IsRespawnVisible,
            "An explicit zero health sample without pending respawn shows dead notice, not respawn buttons");
        root.Store.UpdateRobotHealth(TeamSide.Blue, 5, 180, 200, true);
        Check(!hud.StatusOverlay.IsRespawnVisible && !hud.StatusOverlay.IsDeadNoticeVisible,
            "A positive health update hides dead notice and respawn");

        // Protocol blue IDs normalize cleanly and GPU video transfer requires CUDA even via CLI
        Check(VehicleProfileRegistry.ResolveVehicleKind(101) == VehicleKind.Heavy
              && VehicleProfileRegistry.ResolveVehicleKind(103) == VehicleKind.Infantry,
            "VehicleProfileRegistry normalizes blue protocol robot IDs");
        var videoOverrideCfg = StartupOptionsResolver.ResolveVideoConfig(
            new UserSettingsData { VideoDecoder = "cuda", VideoTransfer = "gpu" },
            ["--video-decoder=software"]);
        Check(videoOverrideCfg.Decoder == "software" && videoOverrideCfg.Transfer == "auto",
            "ResolveVideoConfig normalizes gpu transfer to auto when decoder is not cuda");

        // TacticalUplinkPublisher throttles failed live retries and clears aim on robot switch
        var uplinkStore = new TerminalStore();
        var uplinkTransport = new SelfTestCommandTransport { AcceptCustomControl = false };
        var uplinkCmds = new TerminalCommands(uplinkStore, uplinkTransport);
        using var uplinkPub = new TacticalUplinkPublisher(uplinkStore, uplinkCmds, _ => { });
        uplinkPub.Tick(0.2);
        for (var i = 0; i < 10; i++)
        {
            uplinkPub.Tick(0.016);
        }
        Check(uplinkTransport.CustomControlCalls == 2,
            $"TacticalUplinkPublisher throttles failed live retries to 10 Hz (calls={uplinkTransport.CustomControlCalls})");

        CheckIntegrationAlignments(root, hud, panels, Check);
        CheckAlign213Features(root, hud, panels, Check);

        root.Store.ResetDemo();
        }
        catch (Exception ex)
        {
            failures.Add($"Unhandled exception: {ex.Message}");
            GD.PushError($"[SelfTest EXCEPTION] {ex}");
        }
        finally
        {
            GD.Print($"Godot C# SelfTest summary: {checks - failures.Count}/{checks} passed, {failures.Count} failed.");
            root.GetTree().Quit(failures.Count == 0 ? 0 : 1);
        }
    }

    private static void CheckIntegrationAlignments(AppRoot root, BattleHud hud, PanelHost panels, Action<bool, string> check)
    {
        var store = root.Store!;

        // 1. Module four-state wiring (BattleHud + ModulesPanel)
        store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 3));
        store.SetModuleState("main_controller", ModuleConnectionState.Online);
        store.SetModuleState("uwb", ModuleConnectionState.NonstandardOnline);
        store.SetModuleState("small_shooter", ModuleConnectionState.Fault);
        store.SetModuleState("power_manager", ModuleConnectionState.Offline);
        store.SetModuleState("rfid", ModuleConnectionState.Unknown);
        check(BattleHud.ResolveModuleVisualState(store.State, "main_controller") == BattleHud.ModuleVisualState.Online
              && BattleHud.ResolveModuleVisualState(store.State, "uwb") == BattleHud.ModuleVisualState.Warning
              && BattleHud.ResolveModuleVisualState(store.State, "small_shooter") == BattleHud.ModuleVisualState.Warning
              && BattleHud.ResolveModuleVisualState(store.State, "power_manager") == BattleHud.ModuleVisualState.Offline
              && BattleHud.ResolveModuleVisualState(store.State, "rfid") == BattleHud.ModuleVisualState.Unknown,
            "BattleHud maps ModuleStates four-state values cleanly");
        check(MatchTextFormatter.FormatModuleName("uwb") == "UWB定位"
              && MatchTextFormatter.FormatModuleName("light_strip") == "灯条模块"
              && MatchTextFormatter.FormatModuleName("armor") == "装甲模块"
              && MatchTextFormatter.FormatModuleName("main_controller") == "主控模块"
              && MatchTextFormatter.FormatModuleName("capacitor") == "电容模块"
              && MatchTextFormatter.FormatModuleName("modular_42mm") == "42mm权限",
            "MatchTextFormatter module names match BattleHud");
        panels.ShowPanel(PanelHost.Modules);
        var modPanel = panels.GetPanel(PanelHost.Modules) as ModulesPanel;
        check(modPanel is not null
              && HasLabelContaining(modPanel, "已连接")
              && HasLabelContaining(modPanel, "在线·不规范")
              && HasLabelContaining(modPanel, "故障")
              && HasLabelContaining(modPanel, "未连接")
              && HasLabelContaining(modPanel, "未同步"),
            "ModulesPanel displays all four-state labels from ModuleStates");
        panels.CloseAll();

        // 2. Buff formatting: permanent (0/0 & -1/-1), debuff (type=2 negative), cooldown multiplier (type=3)
        var permZero = new RobotBuffEntry(1, 15, 0, 0);
        var permNeg = new RobotBuffEntry(4, 20, -1, -1);
        var debuff = new RobotBuffEntry(2, -20, 10, 8);
        var cooldown = new RobotBuffEntry(3, 2, 10, 5);
        check(BuffBarWidget.IsPermanent(permZero) && BuffBarWidget.IsPermanent(permNeg),
            "BuffBarWidget treats both 0/0 and -1/-1 as permanent buffs");
        check(BuffBarWidget.IsDebuff(debuff) && BuffBarWidget.ResolveDisplayName(debuff) == "易伤",
            "BuffBarWidget renders negative defense buff as 易伤 debuff");
        check(BuffBarWidget.FormatLevel(cooldown.BuffType, cooldown.BuffLevel) == "2x",
            "BuffBarWidget formats cooldown buff as multiplier (2x)");

        // 3. Outpost spin stopped event updates BattleHud label
        store.UpdateBaseHealth(TeamSide.Red, 5000, 5000, 1000);
        store.SetOutpostSpinStopped(TeamSide.Red, true);
        check(hud.GetNode<Label>("%RedOutpost").Text.Contains("停转"),
            "OutpostSpinStoppedEvent updates BattleHud outpost label with 停转");
        store.SetOutpostSpinStopped(TeamSide.Red, false);

        // 4. Blue-team minimap 180-degree rotation round-trip on real click
        store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Blue, 3));
        panels.ShowPanel(PanelHost.Map);
        var mapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
        if (mapPanel is not null)
        {
            var map = mapPanel.ArenaMapView;
            Vector2? emitted = null;
            Action<Vector2, string> handler = (pt, _) => emitted = pt;
            map.MarkerRequested += handler;
            try
            {
                var clickPos = new Vector2(map.Size.X * 0.2f, map.Size.Y * 0.3f);
                map._GuiInput(new InputEventMouseButton
                {
                    ButtonIndex = MouseButton.Left,
                    Pressed = true,
                    Position = clickPos,
                });
            }
            finally
            {
                map.MarkerRequested -= handler;
                map.ClearMarkers();
            }
            check(emitted.HasValue
                  && MathF.Abs(emitted.Value.X - 0.8f) < 0.02f
                  && MathF.Abs(emitted.Value.Y - 0.7f) < 0.02f,
                $"Blue-team minimap rotates left click to world coords (got={emitted})");
        }
        panels.CloseAll();

        // 5. Non-infantry sentry control allowed; invalid shooter/chassis rejected
        var cmdStore = new TerminalStore();
        cmdStore.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 7));
        cmdStore.UpdateMatchStage(1, 1, 1, 0, false, 255, 0);
        var cmdTransport = new SelfTestCommandTransport();
        var cmds = new TerminalCommands(cmdStore, cmdTransport);
        check(cmds.SendPerformanceSelection(0, 0, 1),
            "Non-infantry robot 7 can send sentry_control-only performance selection");
        check(!cmds.SendPerformanceSelection(1, 1, 0),
            "Non-infantry robot 7 rejects shooter/chassis performance selection");

        // 6. Live remote exchange guard blocks unavailable remote ammo/health
        cmdStore.UpdateRobotCombatState(true, 0, false, false);
        check(!cmds.RemoteExchange(RemoteExchangeKind.Ammo)
              && !cmds.RemoteExchange(RemoteExchangeKind.Health)
              && cmdTransport.RemoteExchangeCalls == 0,
            "Live remote exchange rejects commands when CanRemoteAmmo/CanRemoteHeal are false");

        // 7. DartStatusUpdatedEvent refreshes StagePanel and gateState=3 keeps launch disabled
        store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 8));
        panels.ShowPanel(PanelHost.Rune);
        var stagePanel = panels.GetPanel(PanelHost.Rune) as StagePanel;
        stagePanel?.SetDartMode(true);
        store.UpdateDartStatus(targetId: 1, gateState: 3);
        var launchBtn = stagePanel is not null ? FindButton(stagePanel, "确认发射飞镖") : null;
        check(store.State.Dart.GateState == 3 && !store.State.Dart.IsOpen && launchBtn is { Disabled: true },
            "Dart gateState=3 stays emergency-stopped and keeps launch button disabled");
        store.UpdateDartStatus(targetId: 1, gateState: 2);
        launchBtn = stagePanel is not null ? FindButton(stagePanel, "确认发射飞镖") : null;
        check(store.State.Dart.IsOpen && launchBtn is { Disabled: false },
            "DartStatusUpdatedEvent refreshes StagePanel and enables launch when gateState=2");
        panels.CloseAll();

        // 8. Local custom ASCII marker deduplicates against remote mode=4 echo even when local kind is Defend
        store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 3));
        panels.ShowPanel(PanelHost.Map);
        var asciiMapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
        if (asciiMapPanel is not null)
        {
            var m = asciiMapPanel.ArenaMapView;
            m.ClearMarkers();
            var pt = new NormalizedPoint(0.45f, 0.55f);
            store.Bus.Publish(new MapMarkerSubmittedEvent(pt, MapMarkerKind.Defend, 0, EnemyId: 103, AsciiCode: 'C'));
            store.Bus.Publish(new RemoteMapMarkerReceivedEvent(pt, MapMarkerKind.Attack, EnemyId: 103, Mode: 4, MarkType: 2, AsciiCode: 'C'));
            check(m.MarkerCount == 1,
                $"Local custom ASCII marker deduplicates with remote mode=4 echo (count={m.MarkerCount})");
            m.ClearMarkers();
        }
        panels.CloseAll();
    }

    private static void CheckRobotIconCatalog(Action<bool, string> check)
    {
        int[] robotIds = { 1, 3, 6, 7, 8, 9 };
        TeamSide[] sides = { TeamSide.Red, TeamSide.Blue };
        foreach (var id in robotIds)
        {
            foreach (var side in sides)
            {
                var portrait = RobotIconCatalog.GetPortrait(id, side);
                var scoreboard = RobotIconCatalog.GetScoreboardIcon(id, side);
                var squad = RobotIconCatalog.GetSquadPixelIcon(id, side);
                check(portrait is not null && portrait.GetWidth() > 0 && portrait.GetHeight() > 0,
                    $"RobotIconCatalog portrait loaded for robot {id} ({side})");
                check(scoreboard is not null && scoreboard.GetWidth() > 0 && scoreboard.GetHeight() > 0,
                    $"RobotIconCatalog scoreboard 3D portrait loaded for robot {id} ({side})");
                check(squad is not null && squad.GetWidth() > 0 && squad.GetHeight() > 0,
                    $"RobotIconCatalog squad pixel icon loaded for robot {id} ({side})");
            }
        }
    }

    private static void CheckSwarmUpdates(AppRoot root, PanelHost panels, Action<bool, string> check)
    {
        // (a) Held panels hide Close button and retain valid focus inside panel
        foreach (var id in new[] { PanelHost.Scoreboard, PanelHost.Modules, PanelHost.Help })
        {
            panels.ShowPanel(id);
            var panel = panels.GetPanel(id);
            var closeBtn = panel?.GetNodeOrNull<Button>("Close");
            check(panel is not null && panel.HideCloseButton, $"Held panel {id} sets HideCloseButton=true");
            check(closeBtn is not null && !closeBtn.Visible && closeBtn.FocusMode == Control.FocusModeEnum.None,
                $"Held panel {id} Close button is hidden and non-focusable");
            var focusOwner = root.GetViewport().GuiGetFocusOwner();
            check(focusOwner is not null && panel is not null && panel.IsAncestorOf(focusOwner),
                $"Held panel {id} has valid focus owner inside panel");
        }
        panels.CloseAll();

        // (b) ModulesPanel uses color indicator nodes instead of disconnected text
        panels.ShowPanel(PanelHost.Modules);
        var modulesPanel = panels.GetPanel(PanelHost.Modules) as ModulesPanel;
        check(modulesPanel is not null, "ModulesPanel is available");
        if (modulesPanel is not null)
        {
            var hasOfflineText = HasLabelContaining(modulesPanel, "离线 / 未连接");
            check(!hasOfflineText, "ModulesPanel does not render '离线 / 未连接' plain text");
            check(HasLabelContaining(modulesPanel, "17 mm 弹丸")
                && HasLabelContaining(modulesPanel, "42 mm 弹丸")
                && HasLabelContaining(modulesPanel, "撞击伤害")
                && HasLabelContaining(modulesPanel, "飞镖溅射")
                && HasLabelContaining(modulesPanel, "模块离线")
                && HasLabelContaining(modulesPanel, "机器人离线")
                && HasLabelContaining(modulesPanel, "判罚扣血")
                && HasLabelContaining(modulesPanel, "裁判击杀"),
                "ModulesPanel renders all eight damage category labels");

            var moduleGrid = modulesPanel.Body.GetNodeOrNull<Control>("ModuleGrid");
            var indicators = new List<ColorRect>();
            if (moduleGrid is not null)
            {
                CollectNodes(moduleGrid, indicators);
            }
            var expectedCount = root.Store!.State.Modules.Count;
            check(indicators.Count == expectedCount && expectedCount > 0,
                $"ModulesPanel renders {expectedCount} ColorRect status indicators");
            check(indicators.All(r => r.Color == UiKit.Green || r.Color == UiKit.Red || r.Color == UiKit.Gold || r.Color == UiKit.Dim),
                "ModulesPanel status indicators use valid four-state colors");
        }
        panels.CloseAll();

        // (c) SettingsPanel removes "键鼠控制来源", remembers active page, supports hotkey capture & conditional controls
        panels.ShowPanel(PanelHost.Settings);
        var settingsPanel = panels.GetPanel(PanelHost.Settings) as SettingsPanel;
        check(settingsPanel is not null, "SettingsPanel is available");
        if (settingsPanel is not null)
        {
            check(!HasLabelContaining(settingsPanel, "键鼠控制来源"),
                "SettingsPanel no longer contains '键鼠控制来源'");
            check(settingsPanel.ActivePageId == SettingsPanel.PageMatch,
                "SettingsPanel opens on Match page initially");
            check(!settingsPanel.RelayPortEdit.IsVisibleInTree() && !settingsPanel.TeamSyncModeChoice.IsVisibleInTree(),
                "SettingsPanel hides network controls when Match page is active");
            foreach (var pageId in new[]
            {
                SettingsPanel.PageMatch,
                SettingsPanel.PageControls,
                SettingsPanel.PageVideo,
                SettingsPanel.PageNetwork,
                SettingsPanel.PageLayout,
                SettingsPanel.PageHotkeys,
            })
            {
                settingsPanel.SelectPage(pageId);
                check(settingsPanel.ActivePageId == pageId,
                    $"SettingsPanel switches to page '{pageId}'");
            }

            // Tab memory check across close & reopen
            settingsPanel.SelectPage(SettingsPanel.PageVideo);
            panels.CloseAll();
            panels.ShowPanel(PanelHost.Settings);
            check(settingsPanel.ActivePageId == SettingsPanel.PageVideo,
                "SettingsPanel remembers last active page across close/reopen");

            // Conditional control check on Controls page
            settingsPanel.SelectPage(SettingsPanel.PageControls);
            var controlsPage = settingsPanel.GetPage(SettingsPanel.PageControls);
            var heatRingToggle = controlsPage is not null ? FindButton(controlsPage, "显示准心热量环") : null;
            var crosshairToggle = controlsPage is not null ? FindButton(controlsPage, "显示准心") : null;
            check(crosshairToggle is not null && heatRingToggle is not null, "Controls page exposes crosshair and heat-ring toggles");
            if (crosshairToggle is CheckButton chBtn && heatRingToggle is CheckButton hrBtn)
            {
                chBtn.ButtonPressed = false;
                check(hrBtn.Disabled, "Disabling ShowCrosshair disables heat-ring toggle");
                chBtn.ButtonPressed = true;
                check(!hrBtn.Disabled, "Enabling ShowCrosshair re-enables heat-ring toggle");
            }

            // Interactive hotkey capture + Esc cancel + conflict check + valid capture
            settingsPanel.SelectPage(SettingsPanel.PageHotkeys);
            var hotkeysPage = settingsPanel.GetPage(SettingsPanel.PageHotkeys) as RmClient.App.Ui.Panels.Settings.HotkeysMacrosSettingsPage;
            check(hotkeysPage is not null, "HotkeysMacrosSettingsPage is available");
            if (hotkeysPage is not null)
            {
                var origMapKey = root.Settings!.Current.GetHotkey("map");
                hotkeysPage.BeginCaptureHotkey("map", "战术小地图");
                check(settingsPanel.IsCapturingHotkey, "BeginCaptureHotkey activates capture mode");
                SendKey(root, Key.Escape, pressed: true);
                check(!settingsPanel.IsCapturingHotkey && panels.CurrentPanel == PanelHost.Settings,
                    "Esc cancels hotkey capture without closing SettingsPanel");

                hotkeysPage.BeginCaptureHotkey("map", "战术小地图");
                SendKey(root, Key.P, pressed: true); // Conflicts with 'settings'
                check(root.Settings.Current.GetHotkey("map") == origMapKey,
                    "Conflicting hotkey capture is rejected");

                hotkeysPage.BeginCaptureHotkey("map", "战术小地图");
                SendKey(root, Key.Key3, pressed: true, alt: true);
                check(root.Settings.Current.GetHotkey("map") == "Alt+3",
                    "Valid chord capture updates CustomHotkeys");

                root.Settings.Current.CustomHotkeys["map"] = origMapKey;
                root.Settings.NotifyChanged();
            }

            settingsPanel.SelectPage(SettingsPanel.PageMatch);
        }
        panels.CloseAll();

        // (c2) EnemyCredits HUD projection & HudLayoutEditOverlay center-snap check
        var hud = root.GetNode<BattleHud>("%BattleHud");
        var enemyCreditsLabel = hud.GetNodeOrNull<Label>("%EnemyCredits");
        check(enemyCreditsLabel is not null && !enemyCreditsLabel.Visible,
            "EnemyCredits HUD label exists and is hidden by default");
        root.Store!.UpdateEnemyCredits(420, "雷达");
        check(enemyCreditsLabel is not null && enemyCreditsLabel.Visible && enemyCreditsLabel.Text.Contains("420"),
            "UpdateEnemyCredits shows EnemyCredits HUD label with value");
        root.Store.UpdateEnemyCredits(null);
        check(enemyCreditsLabel is not null && !enemyCreditsLabel.Visible,
            "Clearing EnemyCredits hides EnemyCredits HUD label");

        var prevRootSize = root.Size;
        root.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        root.Size = new Vector2(2560f, 1440f);
        var overlay = root.VideoFrame.GetNodeOrNull<HudLayoutEditOverlay>("HudLayoutEditOverlay");
        check(overlay is not null, "HudLayoutEditOverlay is available");
        if (overlay is not null)
        {
            root.Settings!.Current.ResetHudLayout(HudElementIds.PanelSettings);
            root.Settings.NotifyChanged();
            overlay.SetActive(true);
            overlay.SetEditingPanel(PanelHost.Settings);
            var settingsBounds = hud.LayoutController.GetZoneBounds(HudElementIds.PanelSettings, root.Settings.Current);
            var startPos = settingsBounds.GetCenter();

            overlay._GuiInput(new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = startPos,
            });
            overlay._GuiInput(new InputEventMouseMotion
            {
                Position = startPos + new Vector2(80f, 60f),
            });
            check(!overlay.IsSnappedCenterX && !overlay.IsSnappedCenterY,
                "Dragging panel away from center does not trigger center snap");

            overlay._GuiInput(new InputEventMouseMotion
            {
                Position = startPos + new Vector2(5f, -4f),
            });
            check(overlay.IsSnappedCenterX && overlay.IsSnappedCenterY,
                "Dragging panel within 12px of center triggers horizontal & vertical center snap");

            overlay._GuiInput(new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = startPos + new Vector2(5f, -4f),
            });
            overlay.SetActive(false);
            root.Settings.Current.ResetHudLayout(HudElementIds.PanelSettings);
            root.Settings.NotifyChanged();
        }
        root.Size = prevRootSize;
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        // (c3) FPS mouse capture state machine (home captured, panel/Esc released, LMB re-captured)
        root.Store!.ResetDemo();
        panels.CloseAll();
        check(root.ShouldCaptureMouse(), "Mouse capture is enabled on main HUD without panels");
        SendKey(root, Key.P, pressed: true);
        check(panels.CurrentPanel == PanelHost.Settings && !root.ShouldCaptureMouse(),
            "Opening Settings panel releases mouse capture");
        SendKey(root, Key.P, pressed: true);
        check(string.IsNullOrEmpty(panels.CurrentPanel) && root.ShouldCaptureMouse(),
            "Closing Settings panel restores mouse capture");
        SendKey(root, Key.Escape, pressed: true);
        check(!root.ShouldCaptureMouse(), "Pressing Esc on main HUD releases mouse capture");
        using var mousePress = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true };
        root._UnhandledInput(mousePress);
        check(root.ShouldCaptureMouse(), "Left-clicking main HUD re-enables mouse capture");

        // (d) Default quick macro hotkey (F2) buys 50x 17mm ammo directly without opening a panel
        root.Store!.ResetDemo();
        root.GetViewport().GuiGetFocusOwner()?.ReleaseFocus();
        root.Settings!.Current.ResetQuickMacros();
        root.Settings.NotifyChanged();
        var creditsBefore = root.Store.State.Credits;
        var ammoBefore = root.Store.State.GetActiveRobot()!.Ammo;
        SendKey(root, Key.F2, pressed: true);
        SendKey(root, Key.F2, pressed: false);
        check(string.IsNullOrEmpty(panels.CurrentPanel), "Quick macro F2 executes without opening any panel");
        check(root.Store.State.Credits == creditsBefore - 50, "Quick macro F2 deducts 50 credits");
        check(root.Store.State.GetActiveRobot()!.Ammo == ammoBefore + 50, "Quick macro F2 adds 50 17mm ammo");

        // (e) MapPanel restricts team broadcast when CommanderOnlyBroadcast=true and !IsCommanderClient
        var savedIsCommander = root.Settings.Current.IsCommanderClient;
        var savedCommanderOnly = root.Settings.Current.CommanderOnlyBroadcast;
        try
        {
            root.Settings.Current.IsCommanderClient = false;
            root.Settings.Current.CommanderOnlyBroadcast = true;
            root.Settings.NotifyChanged();

            panels.ShowPanel(PanelHost.Map);
            var mapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
            check(mapPanel is not null, "MapPanel is available for commander broadcast check");
            if (mapPanel is not null)
            {
                check(mapPanel.SelectedReceiverId != TerminalCommands.TeamReceiver
                      && mapPanel.SelectedReceiverId != TerminalCommands.TeamReceiverExcludeSentry
                      && mapPanel.SelectedReceiverId != 7,
                    "MapPanel defaults away from team broadcast and sentry #7 when restricted");
                mapPanel.SelectReceiverById(TerminalCommands.TeamReceiver);
                check(mapPanel.SelectedReceiverId != TerminalCommands.TeamReceiver,
                    "MapPanel blocks selecting team broadcast when restricted");

                var optionButtons = new List<OptionButton>();
                CollectNodes(mapPanel, optionButtons);
                var receiverChoice = optionButtons.FirstOrDefault(o =>
                    o.ItemCount > 0 && o.GetItemText(0).Contains("全队广播"));
                check(receiverChoice is not null
                      && receiverChoice.IsItemDisabled(0)
                      && receiverChoice.ItemCount > 1
                      && receiverChoice.IsItemDisabled(1),
                    "MapPanel disables both team broadcast OptionButton items when restricted");

                root.Settings.Current.IsCommanderClient = true;
                root.Settings.NotifyChanged();
                mapPanel.SelectReceiverById(TerminalCommands.TeamReceiverExcludeSentry);
                check(mapPanel.SelectedReceiverId == TerminalCommands.TeamReceiverExcludeSentry,
                    "MapPanel allows exclude-sentry team broadcast when IsCommanderClient=true");
                mapPanel.SelectReceiverById(TerminalCommands.TeamReceiver);
                check(mapPanel.SelectedReceiverId == TerminalCommands.TeamReceiver,
                    "MapPanel allows include-sentry team broadcast when IsCommanderClient=true");
            }
            panels.CloseAll();
        }
        finally
        {
            root.Settings.Current.IsCommanderClient = savedIsCommander;
            root.Settings.Current.CommanderOnlyBroadcast = savedCommanderOnly;
            root.Settings.NotifyChanged();
        }
    }

    private static void CheckAlign213Features(AppRoot root, BattleHud hud, PanelHost panels, Action<bool, string> check)
    {
        var store = root.Store!;
        var savedVideoEnabled = root.Settings.Current.VideoEnabled;
        var savedSensitivity = root.Settings.Current.Sensitivity;
        var savedVsync = root.Settings.Current.VSync;
        var savedIsCommander = root.Settings.Current.IsCommanderClient;
        var savedCommanderOnly = root.Settings.Current.CommanderOnlyBroadcast;
        try
        {
            // 1. Pre-match Stage 1/2/3 overlay and performance setup tip
            store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 3));
            store.UpdateMatchStage(1, 1, 1, 180, false, 255, 0);
            check(hud.StatusOverlay.IsPreMatchVisible && hud.StatusOverlay.IsPerfTipVisible,
                "213: Stage 1 shows pre-match overlay and performance setup tip when shooter==0");
            store.UpdateMatchStage(1, 1, 2, 15, false, 255, 0);
            check(hud.StatusOverlay.IsPreMatchVisible && hud.StatusOverlay.IsPerfTipVisible,
                "213: Stage 2 (15s self-check) shows pre-match overlay and performance tip");
            store.UpdatePerformanceSelection(1, 1, 0);
            check(!hud.StatusOverlay.IsPerfTipVisible,
                "213: Selecting performance profile hides Stage 2 reminder tip");
            store.UpdateMatchStage(1, 1, 3, 5, false, 255, 0);
            check(hud.StatusOverlay.IsPreMatchVisible && !hud.StatusOverlay.IsPerfTipVisible,
                "213: Stage 3 shows 5s countdown overlay without perf tip");
            store.UpdateMatchStage(1, 1, 4, 420, false, 255, 0);
            check(!hud.StatusOverlay.IsPreMatchVisible,
                "213: Stage 4 hides pre-match overlay");

            // 2. Penalty real countdown (>10s not truncated) and persistent red card (type=3)
            store.UpdatePenalty(1, 15, 1);
            check(hud.StatusOverlay.IsPenaltyVisible && HasLabelContaining(hud.StatusOverlay, "15"),
                "213: Penalty banner preserves real duration >10s");
            store.UpdatePenalty(3, 0, 2);
            check(hud.StatusOverlay.IsPenaltyVisible && HasLabelContaining(hud.StatusOverlay, "红牌"),
                "213: Red card penalty (type=3) displays persistently");
            hud.StatusOverlay._Process(30.0);
            check(hud.StatusOverlay.IsPenaltyVisible,
                "213: Red card penalty remains visible across elapsed time");
            store.UpdateMatchStage(2, 1, 1, 180, false, 255, 0);
            check(!hud.StatusOverlay.IsPenaltyVisible,
                "213: New round stage 1 clears persistent red card penalty");

            // 3. Video loss banner in live mode when VideoEnabled=true and video offline
            root.Settings.Current.VideoEnabled = true;
            store.SetVideoStatus("图传 · 离线", false);
            root.Settings.NotifyChanged();
            check(hud.StatusOverlay.IsVideoLossVisible,
                "213: Video loss banner shows in live mode when VideoEnabled and video offline");
            store.SetVideoStatus("图传 · 在线", true);
            check(!hud.StatusOverlay.IsVideoLossVisible,
                "213: Video loss banner hides when video stream recovers");

            // 4. CombatEdgeOverlay low health (<25%) and barrel overheat (>=90%)
            store.UpdateRobotHealth(TeamSide.Red, 3, 100, 1000, online: true);
            check(hud.EdgeOverlay.IsLowHealthActive,
                "213: CombatEdgeOverlay activates low-health vignette below 25% HP");
            store.UpdateRobotHealth(TeamSide.Red, 3, 800, 1000, online: true);
            check(!hud.EdgeOverlay.IsLowHealthActive,
                "213: CombatEdgeOverlay clears low-health vignette when HP recovers");
            store.UpdateRobotLimits(TeamSide.Red, 3, level: 1, maxHealth: 1000, heatLimit: 300f, heatCooldownRate: 20f, powerLimit: 60f, bufferEnergyLimit: 60f, chassisEnergyLimit: 100f);
            store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 275f, 40f);
            check(hud.EdgeOverlay.IsOverheatActive,
                "213: CombatEdgeOverlay activates overheat vignette at >=90% heat");
            store.UpdateRobotHeatAndPower(TeamSide.Red, 3, 100f, 40f);
            check(!hud.EdgeOverlay.IsOverheatActive,
                "213: CombatEdgeOverlay clears overheat vignette below 90% heat");

            // 5. BuffBarWidget vulnerable, cooldown/power multiplier, non-permanent max=0 & left>0
            var vuln = new RobotBuffEntry(2, -20, 10, 6);
            var nonPerm = new RobotBuffEntry(1, 20, 0, 5);
            var powerMult = new RobotBuffEntry(4, 2, 10, 4);
            var powerPct = new RobotBuffEntry(4, 25, 10, 4);
            check(BuffBarWidget.FormatSummaryItem(vuln).Contains("20% 易伤"),
                "213: BuffBarWidget formats negative defense buff as 20% 易伤");
            check(!BuffBarWidget.IsPermanent(nonPerm),
                "213: BuffBarWidget treats max=0,left>0 as timed (non-permanent)");
            check(BuffBarWidget.FormatLevel(powerMult.BuffType, powerMult.BuffLevel) == "2x"
                  && BuffBarWidget.FormatLevel(powerPct.BuffType, powerPct.BuffLevel) == "+25%",
                "213: BuffBarWidget distinguishes power multiplier vs percentage");

            // 6. custom_controller module name, multi-peripheral sync, DemoStateReset reprojection, and no false red
            check(MatchTextFormatter.FormatModuleName("custom_controller") == "自定义控制器",
                "213: MatchTextFormatter maps custom_controller to 自定义控制器");
            root.Bus.Publish(new PeripheralConnectionChangedEvent("pad-a", true));
            root.Bus.Publish(new PeripheralConnectionChangedEvent("pad-b", true));
            check(BattleHud.ResolveModuleVisualState(store.State, "custom_controller") == BattleHud.ModuleVisualState.Online,
                "213: custom_controller indicator turns Online when peripherals connect");
            store.LoadSnapshot(LiveScenario.CreateInitialState(TeamSide.Red, 3));
            check(store.State.ModuleStates.TryGetValue("custom_controller", out var ccAfterReset)
                  && ccAfterReset == ModuleConnectionState.Online,
                "213: custom_controller stays Online in ModuleStates after LoadSnapshot/DemoStateResetEvent");
            root.Bus.Publish(new PeripheralConnectionChangedEvent("pad-b", false));
            check(BattleHud.ResolveModuleVisualState(store.State, "custom_controller") == BattleHud.ModuleVisualState.Online,
                "213: custom_controller stays Online while another peripheral remains connected");
            root.Bus.Publish(new PeripheralConnectionChangedEvent("pad-a", false));
            check(BattleHud.ResolveModuleVisualState(store.State, "custom_controller") == BattleHud.ModuleVisualState.Unknown
                  && store.State.ModuleStates.TryGetValue("custom_controller", out var ccAfterOff)
                  && ccAfterOff == ModuleConnectionState.Unknown,
                "213: custom_controller returns to Unknown (never red Offline) when all peripherals disconnect");

            // 7. MapPanel exclude-sentry vs include-sentry broadcast & radar click-enemy/ghost clear
            root.Settings.Current.IsCommanderClient = true;
            root.Settings.Current.CommanderOnlyBroadcast = false;
            root.Settings.NotifyChanged();
            panels.ShowPanel(PanelHost.Map);
            var mapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
            if (mapPanel is not null)
            {
                check(mapPanel.ReceiverIds.Contains(TerminalCommands.TeamReceiverExcludeSentry)
                      && mapPanel.ReceiverIds.Contains(TerminalCommands.TeamReceiver),
                    "213: MapPanel exposes both exclude-sentry (-2) and include-sentry (-1) options");
                mapPanel.SelectReceiverById(TerminalCommands.TeamReceiverExcludeSentry);
                check(mapPanel.SelectedReceiverId == TerminalCommands.TeamReceiverExcludeSentry,
                    "213: MapPanel resolves exclude-sentry option to TeamReceiverExcludeSentry (-2)");
                mapPanel.SelectReceiverById(TerminalCommands.TeamReceiver);
                check(mapPanel.SelectedReceiverId == TerminalCommands.TeamReceiver,
                    "213: MapPanel resolves include-sentry option to TeamReceiver (-1)");

                var map = mapPanel.ArenaMapView;
                var clickedEnemyId = 0;
                void OnEnemyClick(NormalizedPoint _, int id) => clickedEnemyId = id;
                map.EnemyTargetClicked += OnEnemyClick;
                try
                {
                    store.Bus.Publish(new RadarPositionsUpdatedEvent(new[]
                    {
                        new RadarTargetSample(TeamSide.Blue, 3, new NormalizedPoint(0.6f, 0.4f), HighlightState: 2, IsValid: true),
                    }));
                    var viewPt = new Vector2(map.Size.X * 0.6f, map.Size.Y * 0.4f);
                    map._GuiInput(new InputEventMouseButton
                    {
                        ButtonIndex = MouseButton.Left,
                        Pressed = true,
                        Position = viewPt,
                    });
                    check(clickedEnemyId == 3,
                        "213: Clicking enemy radar marker triggers EnemyTargetClicked with local enemy ID");

                    // Invalid (0,0) radar update clears ghost so subsequent click no longer picks enemy
                    clickedEnemyId = 0;
                    store.Bus.Publish(new RadarPositionsUpdatedEvent(new[]
                    {
                        new RadarTargetSample(TeamSide.Blue, 3, NormalizedPoint.Zero, HighlightState: 0, IsValid: false),
                    }));
                    map._GuiInput(new InputEventMouseButton
                    {
                        ButtonIndex = MouseButton.Left,
                        Pressed = true,
                        Position = viewPt,
                    });
                    check(clickedEnemyId == 0,
                        "213: Invalid (0,0) radar sample clears ghost target");
                }
                finally
                {
                    map.EnemyTargetClicked -= OnEnemyClick;
                }
                mapPanel.SetSentryMode(false);
                var keyO = new InputEventKey { Keycode = Key.O, PhysicalKeycode = Key.O, Pressed = true };
                mapPanel._UnhandledKeyInput(keyO);
                check(mapPanel.CustomAscii == 'O',
                    "213: MapPanel accepts ceded panel key O as custom marker instead of dead-keying");
                var keyU = new InputEventKey { Keycode = Key.U, PhysicalKeycode = Key.U, Pressed = true };
                mapPanel._UnhandledKeyInput(keyU);
                check(mapPanel.CustomAscii == 'U',
                    "213: MapPanel accepts ceded panel key U as custom marker instead of dead-keying");
            }
            panels.CloseAll();

            // 10. Quit confirmation dialog swallows all keys without leaking to underlying ExchangePanel
            store.SelectRobot(1, TeamSide.Red);
            panels.ShowPanel(PanelHost.Exchange);
            var exchangeForQuit = panels.GetPanel(PanelHost.Exchange) as ExchangePanel;
            if (exchangeForQuit is not null)
            {
                root.ShowQuitConfirmation();
                check(root.IsQuitConfirmationOpen,
                    "213: Quit confirmation modal opens cleanly");
                SendKey(root, Key.K, pressed: true);
                check(root.IsQuitConfirmationOpen && !exchangeForQuit.IsConfirmationOpen,
                    "213: Quit modal blocks K from leaking to ExchangePanel assembly action");
                SendKey(root, Key.Enter, pressed: true);
                check(!root.IsQuitConfirmationOpen && !exchangeForQuit.IsConfirmationOpen,
                    "213: Quit modal handles Enter on focused Cancel without leaking to ExchangePanel");
                root.ShowQuitConfirmation();
                SendKey(root, Key.Escape, pressed: true);
                check(!root.IsQuitConfirmationOpen,
                    "213: Escape dismisses quit confirmation modal");
            }
            panels.CloseAll();

            // 8. StagePanel dart CycleDartTarget immediately dispatches SendDartCommand(launchConfirm=false)
            panels.ShowPanel(PanelHost.Rune);
            var stagePanel = panels.GetPanel(PanelHost.Rune) as StagePanel;
            if (stagePanel is not null)
            {
                var dartTransport = new SelfTestCommandTransport();
                var dartStore = new TerminalStore(initialStateFactory: () => LiveScenario.CreateInitialState(TeamSide.Red, 6));
                var dartCommands = new TerminalCommands(dartStore, dartTransport);
                dartStore.UpdateBaseHealth(TeamSide.Blue, 5000, 5000, 0);
                dartStore.UpdateDartStatus(targetId: 2, gateState: 0);
                try
                {
                    stagePanel.Bind(dartStore, dartCommands, root.Settings);
                    stagePanel.SetDartMode(true);
                    stagePanel.CycleDartTarget();
                    check(dartTransport.DartCalls.Count == 1
                          && dartTransport.DartCalls[0] == (3, false, false),
                        "213: Cycling dart target immediately dispatches SendDartCommand(launchConfirm=false)");
                }
                finally
                {
                    stagePanel.Bind(store, root.Commands!, root.Settings);
                }
            }
            panels.CloseAll();

            // 9. Sensitivity lower bound = 1f and VSync default/persistence clamp
            var cfgCheck = new UserSettingsData();
            check(!cfgCheck.VSync && cfgCheck.VoiceHintsEnabled,
                "213: UserSettingsData defaults VSync=false and VoiceHintsEnabled=true");
            cfgCheck.ApplyRawValues(new Dictionary<string, object?>
            {
                ["sensitivity"] = 0f,
                ["vsync"] = true,
            });
            check(MathF.Abs(cfgCheck.Sensitivity - 1f) < 0.001f && cfgCheck.VSync,
                "213: UserSettingsData clamps sensitivity to 1 and persists VSync=true");
        }
        finally
        {
            root.Settings.Current.VideoEnabled = savedVideoEnabled;
            root.Settings.Current.Sensitivity = savedSensitivity;
            root.Settings.Current.VSync = savedVsync;
            root.Settings.Current.IsCommanderClient = savedIsCommander;
            root.Settings.Current.CommanderOnlyBroadcast = savedCommanderOnly;
            root.Settings.NotifyChanged();
        }
    }

    private static bool HasLabelContaining(Node root, string needle)
    {
        if (root is Label label && label.Text.Contains(needle, StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var child in root.GetChildren())
        {
            if (HasLabelContaining(child, needle))
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectNodes<T>(Node root, List<T> results) where T : Node
    {
        if (root is T match)
        {
            results.Add(match);
        }
        foreach (var child in root.GetChildren())
        {
            CollectNodes(child, results);
        }
    }

    private static void CheckOfficial176Features(AppRoot root, BattleHud hud, PanelHost panels, Action<bool, string> check)
    {
        var store = root.Store!;
        check(hud.ConnectionStatus is not null && hud.InputStatus is not null,
            "ConnectionStatusWidget and InputStatusWidget are mounted on BattleHud");

        var connRect = ComputeActualZoneVisualRect(hud, HudElementIds.ConnectionStatus);
        var upperRightRect = ComputeActualZoneVisualRect(hud, HudElementIds.UpperRightSlot);
        var inputRect = ComputeActualZoneVisualRect(hud, HudElementIds.InputStatus);
        check(connRect.HasValue && inputRect.HasValue, "ConnectionStatus and InputStatus compute valid visual rects");
        if (connRect.HasValue && upperRightRect.HasValue)
        {
            check(!connRect.Value.Intersects(upperRightRect.Value),
                $"ConnectionStatus {connRect.Value} does not overlap UpperRightSlot {upperRightRect.Value}");
        }

        var redBar = hud.GetNode<BeveledBar>("%RedBaseBar");
        redBar.ShieldRatio = 0.4f;
        redBar.Invulnerable = true;
        check(MathF.Abs(redBar.ShieldRatio - 0.4f) < 0.001f && redBar.Invulnerable,
            "Base BeveledBar supports virtual shield and invulnerability border");
        redBar.ShieldRatio = 0f;
        store.UpdateTeamCombatStats(TeamSide.Red, 1, 2, 3, 0, 0);
        check(!redBar.Invulnerable && redBar.ShieldRatio == 0f, "Base control state is not a shield and base status 1 is unprotected");
        var redZoneControl = hud.GetNode<Label>("RedZoneControl");
        check(redZoneControl.Visible && redZoneControl.Text.Contains("基地 敌临") && redZoneControl.Text.Contains("前哨 敌临"),
            "HUD displays base and outpost zone control states");
        store.UpdateTeamCombatStats(TeamSide.Red, 0, 0, 0, 0, 0);
        check(redBar.Invulnerable && !redZoneControl.Visible, "Base status 0 shows the defense border and hides empty zone control");

        var fortress = hud.GetNode<Label>("%Fortress");
        var fortressSecondary = hud.GetNode<Label>("FortressSecondary");
        store.UpdateSpecialMechanisms([3], [12]);
        check(fortress.Text.Contains("R前哨 己方 12s") && !fortressSecondary.Visible, "Outpost mechanism 3 positive time displays ally progress");
        store.UpdateSpecialMechanisms([4], [-9]);
        check(fortress.Text.Contains("B前哨 敌方 9s") && !fortress.Text.Contains("-9"), "Outpost mechanism 4 negative time displays enemy progress without minus sign");
        store.UpdateSpecialMechanisms([1], [-12]);
        check(fortress.Text.Contains("己方堡垒 敌方 12s") && !fortress.Text.Contains("-12"), "Fortress mechanism 1 negative time displays enemy progress without minus sign");
        store.UpdateSpecialMechanisms([2], [18]);
        check(fortress.Text.Contains("敌方堡垒 己方 18s"), "Fortress mechanism 2 positive time displays ally progress");
        store.UpdateSpecialMechanisms([1, 3, 4], [10, -8, 6]);
        check(fortress.Text.Contains("己方堡垒 己方 10s (+2)")
            && fortressSecondary.Visible
            && fortressSecondary.Text.Contains("R前哨 敌方 8s")
            && fortressSecondary.Text.Contains("B前哨 己方 6s"),
            "HUD renders all concurrent GlobalSpecialMechanism entries");
        store.UpdateSpecialMechanisms([], []);

        store.UpdateRobotBuff(store.State.ActiveTeam, store.State.ActiveRobotId, 1, 10, 5, 5);
        check(hud.GetNode<Label>("LocalBuffStrip").Text.Contains("攻击+10"), "RM2027 buff type 1 displays attack");

        store.PushFloatingEvent(1, "自检飘字事件", FloatingEventTone.Positive);
        check(hud.FloatingEvents.VisibleCount >= 1, "FloatingEventBanner displays pushed event");

        store.UpdateRobotRespawnStatus(true, 5, 10, true, 100, true);
        check(hud.StatusOverlay.IsRespawnVisible, "Respawn overlay appears when pending respawn");
        SendKey(root, Key.Y, pressed: true);
        check(!hud.StatusOverlay.IsRespawnVisible, "Key Y triggers free respawn and clears respawn overlay");

        store.UpdatePenalty(1, 5, 1);
        check(hud.StatusOverlay.IsPenaltyVisible, "Penalty overlay appears on PenaltyReceivedEvent");

        store.UpdateMatchStage(1, 1, 5, 120, false, 1, 1);
        check(hud.StatusOverlay.IsSettlementVisible, "Settlement banner appears when stage==5 and gameResult!=255");
        store.UpdateTeamScore(TeamSide.Red, 17);
        check(HasLabelContaining(hud.StatusOverlay, $"比分 17 : {store.State.Blue.Score}"),
            "Settlement banner refreshes when the score arrives after the stage");

        panels.ShowPanel(PanelHost.Settings);
        var settingsPanel = panels.GetPanel(PanelHost.Settings) as SettingsPanel;
        check(settingsPanel is not null && settingsPanel.PerfShooterChoice is not null && settingsPanel.PerfChassisChoice is not null,
            "SettingsPanel exposes performance selection controls");
        if (settingsPanel is { PerfShooterChoice: { } shooterChoice, PerfChassisChoice: { } chassisChoice })
        {
            store.SelectRobot(3, store.State.ActiveTeam);
            settingsPanel.SelectPage(SettingsPanel.PageMatch);
            store.UpdateMatchStage(1, 1, 1, 0, false, 255, 0);
            shooterChoice.Select(2);
            shooterChoice.EmitSignal(OptionButton.SignalName.ItemSelected, 2);
            chassisChoice.Select(1);
            chassisChoice.EmitSignal(OptionButton.SignalName.ItemSelected, 1);
            store.UpdateMatchStage(1, 1, 1, 1, false, 255, 0);
            check(shooterChoice.Selected == 2 && chassisChoice.Selected == 1,
                "Preparation telemetry preserves an unsubmitted performance draft");
            PressButton(settingsPanel, "应用性能体系");
            check(store.State.PerformanceSelection.Shooter == 2 && store.State.PerformanceSelection.Chassis == 1,
                "Applying performance submits the preserved draft");
        }

        store.SelectRobot(1, store.State.ActiveTeam);
        panels.ShowPanel(PanelHost.Exchange);
        var exchangePanel = panels.GetPanel(PanelHost.Exchange) as ExchangePanel;
        check(exchangePanel is { IsAssemblyMode: true }, "Robot 1 opens ExchangePanel in assembly mode");
        if (exchangePanel is not null)
        {
            PressButton(exchangePanel, "开始装配 [K]");
            check(exchangePanel.IsConfirmationOpen,
                "Starting assembly asks for secondary confirmation");
            PressButton(exchangePanel, "确认开始");
            check(store.State.RobotMessage.Contains("开始装配") && store.State.TechCoreMotion.BasicState == 3,
                "Starting assembly dispatches operation 0 after confirmation");
            PressButton(exchangePanel, "退出装配 [L]");
            check(exchangePanel.IsConfirmationOpen,
                "Cancelling assembly asks for secondary confirmation");
            PressButton(exchangePanel, "确认退出");
            check(store.State.TechCoreMotion.BasicState == 1 && store.State.TechCoreMotion.RemainTimeAllSeconds == 0,
                "Cancelling assembly dispatches operation 2 after confirmation");
        }

        panels.ShowPanel(PanelHost.Rune);
        var runePanel = panels.GetPanel(PanelHost.Rune) as StagePanel;
        runePanel?.SetDartMode(true);
        store.UpdateBaseHealth(TeamSide.Blue, 5000, 5000, 0);
        check(runePanel is not null && runePanel.IsDartMode && runePanel.SelectedDartTarget == 2,
            "StagePanel auto-advances off destroyed outpost to target 2");
        runePanel?.CycleDartTarget();
        check(runePanel is not null && runePanel.SelectedDartTarget == 3,
            "StagePanel supports dart control mode and J-key target cycling");

        panels.ShowPanel(PanelHost.Map);
        var mapPanel = panels.GetPanel(PanelHost.Map) as MapPanel;
        mapPanel?.SetSentryMode(true);
        check(mapPanel is not null && mapPanel.IsSentryMode, "MapPanel supports tactical sentry support mode");
        if (mapPanel is not null)
        {
            mapPanel.SelectReceiverById(3);
            PressButton(mapPanel, "转发标记给哨兵：关");
            PressButton(mapPanel, "确认开启");
            mapPanel.SetSentryMode(false);
            check(mapPanel.ForwardToSentry && mapPanel.SelectedReceiverId == 7,
                "Marker page displays the effective sentry receiver while forwarding is enabled");
            using var letter = new InputEventKey { PhysicalKeycode = Key.E, Pressed = true };
            mapPanel._UnhandledKeyInput(letter);
            check(mapPanel.CustomAscii == 0, "Reserved macro letter E cannot become a custom marker");
            mapPanel.SetSentryMode(true);
            PressButton(mapPanel, "转发标记给哨兵：开");
            check(!mapPanel.ForwardToSentry && mapPanel.SelectedReceiverId == 3,
                "Disabling forwarding restores the previously selected receiver");
        }
        panels.CloseAll();
    }

    private static void CheckKeyboardRelease(Action<bool, string> check)
    {
        var store = new TerminalStore();
        var commands = new TerminalCommands(store);
        var transport = new SelfTestCommandTransport();
        commands.SetTransport(transport);
        uint keys = 0;
        var bridgeSettings = new UserSettingsService(store.Bus);
        bridgeSettings.Current.Sensitivity = 50f;
        using var bridge = new InputUplinkBridge(commands, bridgeSettings, () => keys);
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
        bridge.Tick(tick, combatInputAllowed: false);
        bridge.Tick(tick, combatInputAllowed: false);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (0, 0, 0, false, false, 2u, false), default, default, default, default }),
            "Suppression releases held input without resampling keys and retries a rejected release");
        check(bridge.KeyboardFramesSent == 8, "Rejected release does not count as a sent frame");

        transport.KeyboardCalls.Clear();
        using var motion = new InputEventMouseMotion { Relative = new Vector2(3f, 0f) };
        keys = 0;
        bridge.OnInputEvent(motion, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (3, 0, 0, false, false, 0u, false), default }),
            "Pure relative motion at sensitivity=50 uses 1.0x scale and sends one neutral stop frame when idle");

        transport.KeyboardCalls.Clear();
        bridgeSettings.Current.Sensitivity = 100f;
        using var fastMotion = new InputEventMouseMotion { Relative = new Vector2(3f, -2f) };
        bridge.OnInputEvent(fastMotion, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (6, -4, 0, false, false, 0u, false) }),
            "Sensitivity=100 scales relative motion by 2.0x");

        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (6, -4, 0, false, false, 0u, false), default }),
            "Stopping after scaled relative motion sends a neutral stop frame");

        transport.KeyboardCalls.Clear();
        bridgeSettings.Current.Sensitivity = 25f;
        using var slowMotion = new InputEventMouseMotion { Relative = new Vector2(1f, 0f) };
        bridge.OnInputEvent(slowMotion, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.Count == 0,
            "Sub-pixel relative motion accumulates without dropping slow movement");
        bridge.OnInputEvent(slowMotion, combatInputAllowed: true);
        bridge.Tick(tick, combatInputAllowed: true);
        check(transport.KeyboardCalls.SequenceEqual(new[] { (1, 0, 0, false, false, 0u, false) }),
            "Accumulated sub-pixel motion flushes once >= 1 pixel");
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
            var missingPath = System.IO.Path.Combine(dir.FullName, "does-not-exist.json");
            var missingService = new UserSettingsService(new RmClient.Core.Events.EventBus(), new Settings.GodotSettingsRepository(missingPath));
            check(missingService.Load() != 0, "Missing custom settings JSON returns non-zero error code");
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
                    hud.GetNodeOrNull<Control>("%RedScore"),
                    hud.GetNodeOrNull<Control>("%BlueScore"), hud.GetNodeOrNull<Control>("EconomyPlate"),
                    hud.GetNodeOrNull<Control>("%Credits"), hud.GetNodeOrNull<Control>("RedLogo"),
                    hud.GetNodeOrNull<Control>("BlueLogo"), hud.GetNodeOrNull<Control>("%RedBaseHealth"),
                    hud.GetNodeOrNull<Control>("%BlueBaseHealth"),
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
                    hud.GetNodeOrNull<Control>("%HeatBar"),
                    hud.GetNodeOrNull<Control>("LocalLevelLabel"), hud.GetNodeOrNull<Control>("ExpLabel"),
                    hud.GetNodeOrNull<Control>("ExpBar"), hud.GetNodeOrNull<Control>("LocalBuffStrip"),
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
            case HudElementIds.ConnectionStatus:
                nodes.Add(hud.ConnectionStatus);
                break;
            case HudElementIds.InputStatus:
                nodes.Add(hud.InputStatus);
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

    private static void SendKey(AppRoot root, Key key, bool pressed, bool ctrl = false, bool alt = false, bool shift = false)
    {
        var ev = new InputEventKey
        {
            Keycode = key,
            PhysicalKeycode = key,
            Pressed = pressed,
            CtrlPressed = ctrl,
            AltPressed = alt,
            ShiftPressed = shift,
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
        public bool AcceptCustomControl { get; set; } = true;
        public int CustomControlCalls { get; private set; }
        public List<(int X, int Y, int Z, bool Left, bool Right, uint Keys, bool Middle)> KeyboardCalls { get; } = new();

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            PurchaseCalls++;
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind)
        {
            RemoteExchangeCalls++;
            return new CommandDispatchResult(true, "ok");
        }
        public int RemoteExchangeCalls { get; private set; }
        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam) => new(true, "ok");
        public CommandDispatchResult TriggerRune() => new(true, "ok");
        public CommandDispatchResult RequestRespawn(bool paid) => new(true, "ok");
        public CommandDispatchResult SendAssembly(int operation, int difficulty) => new(true, "ok");
        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl) => new(true, "ok");
        public CommandDispatchResult SendSentryControl(int commandId) => new(true, "ok");
        public List<(int TargetId, bool Open, bool LaunchConfirm)> DartCalls { get; } = new();
        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm)
        {
            DartCalls.Add((targetId, open, launchConfirm));
            return new(true, "ok");
        }
        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown)
        {
            KeyboardCalls.Add((mouseX, mouseY, mouseZ, leftDown, rightDown, keyboardValue, midDown));
            return new(AcceptKeyboard, AcceptKeyboard ? "ok" : "test rejection");
        }
        public CommandDispatchResult SendCustomControl(byte[] data)
        {
            CustomControlCalls++;
            return new(AcceptCustomControl, AcceptCustomControl ? "ok" : "rejected");
        }
    }
}
