# Frontend Layout & Vehicle Slot Design

> Status: Active Specification  
> Visual Style: Preserves existing `UiKit` / `HudPlate` / `BeveledBar` tactical slate aesthetic.

## 1. Design Goals

1. **Preserve Existing Visual Identity**: Keep the current `UiKit` palette, `HudPlate` chamfered panels, `BeveledBar` gauges, and `official_theme.tres` untouched.
2. **Free Upper-Left and Upper-Right HUD Quadrants**: Consolidate match clock, score, economy, alive counts, and base/outpost status into a unified **Top-Center Match Bar**, leaving both upper-left and upper-right regions open for vehicle-specific operator widgets.
3. **Modular Vehicle-Specific Slots**: Mount widgets into `UpperLeftSlot` and `UpperRightSlot` based on `RmClient.Core.Profiles` (`VehicleKind` -> widget bindings) driven by `ActiveRobotChangedEvent` and domain events.
4. **Anchor-Exact Customizable HUD Zones & Secondary Panels**: All 12 HUD zones and 10 secondary modal panels compute their base rects dynamically from scene anchors/offsets (`HudLayoutController`) and support offset (`±3200`), proportional scale (`30%–250%`, `1%` step), and opacity (`5%–100%`, `1%` step) without drifting on resize or aspect ratio changes.
5. **Edit-Mode Secondary Panel Wakeup**: While in layout edit mode (`HudLayoutEditOverlay`), operators can wake up and customize any secondary panel either by pressing its normal hotkey (`M`, `H`, `U`, `O`, `I`, `Tab`, `` ` ``, `P`, `F8`, `F12`, with held keys staying open) or by clicking its semi-transparent quick-wakeup button above the toolbar.
6. **Unified Collapsible & Draggable Minimap**: `MinimapDock` wraps `ArenaMap` (`%MiniMap`) and syncs live combat dragging directly to `HudElementIds.Minimap` offsets, with collapse state persisted in `UserSettingsData`.

## 2. HUD Spatial Partitioning (2560x1440 Reference, Zero Overlap)

| Zone ID (`HudElementIds`) | Label | Anchor | Default Bounds (`2560x1440`) | Contents |
|---|---|---|---|---|
| `top_bar` | 顶部比赛条 | TopCenter (`0.5, 0`) | `x: 680..1880, y: 16..188` | Round/Phase, Clock, Score, Base HP, Outposts, Alive counts, Credits, Video/Connection badge |
| `upper_left_slot` | 左上定制插槽 | TopLeft (`0, 0`) | `x: 20..360, y: 20..152` | Vehicle-specific primary widget (`VehicleTelemetryWidget`) |
| `upper_right_slot` | 右上定制插槽 | TopRight (`1, 0`) | `x: 2200..2540, y: 20..152` | Vehicle-specific secondary widget (hidden automatically when unmounted) |
| `red_squad` | 红方小队 | BottomLeft (`0, 1`) | `x: 20..350, y: 1042..1350` | Red squad title + 5 `RobotCard`s (IDs 1, 3, 4, 6, 7) |
| `blue_squad` | 蓝方小队 | BottomRight (`1, 1`) | `x: 2210..2540, y: 1042..1350` | Blue squad title + 5 `RobotCard`s (IDs 1, 3, 4, 6, 7) |
| `messages` | 系统事件与消息 | BottomLeft (`0, 1`) | `x: 372..808, y: 1144..1350` | `SystemFrame`/`SystemEvents` + `RobotFrame`/`RobotMessages` |
| `local_status` | 本地状态与技能 | BottomCenter (`0.5, 1`) | `x: 828..1794, y: 1234..1388` | `LocalPortrait`, `ActiveId`, Health/Ammo, Energy/Buffer/Heat bars, `ExchangePrompt` (`H`), `RunePrompt` (`U`) |
| `minimap` | 战术小地图 | BottomRight (`1, 1`) | `x: 1824..2184, y: 1126..1350` | `MinimapDock` drag header + collapse button (`28px` collapsed / `224px` expanded) + `%MiniMap` |
| `module_status` | 模块状态指示 | BottomLeft (`0, 1`) | `x: 20..~575, y: 1370..1428` | `ModuleStatusBar` two-row link & subsystem status indicators |
| `muzzle_info` | 弹速指示 | Center (`0.5, 0.5`) | `x: 1456..1580, y: 690..736` | `MuzzleLabel` + `MuzzleSpeed` beside crosshair |
| `connection_status` | 右上连接状态 | TopRight (`1, 0`) | `TopRight` corner | `ConnectionStatusWidget` live link/relay/sync status pill |
| `input_status` | 键鼠输入状态 | BottomRight (`1, 1`) | `BottomRight` corner | `InputStatusWidget` uplink trigger/control ratio & active key summary |

## 3. Architecture & Data Flow

- **`RmClient.Core.Profiles`** (Pure C#, no Godot dependency):
  - `VehicleKind`: `Unknown`, `Heavy`, `Infantry`, `Aerial`, `Sentry`, `Dart` (ID 2/102 reserved in RM2027).
  - `HudSlotId`: `UpperLeft`, `UpperRight`.
  - `VehicleHudProfile` & `VehicleProfileRegistry`: Maps robot IDs to per-slot widget keys.
- **`RmClient.Core.Settings`** (Pure C#, no Godot dependency):
  - `HudElementIds`: 12 non-overlapping HUD zone identifiers and labels.
  - `HudElementLayout`: `OffsetX`, `OffsetY`, `Scale`, `Opacity`, `Visible` with `Clamp()` and `Reset()`.
- **`RmClient.App.Ui.Hud` & `Widgets`**:
  - `HudLayoutController`: Computes anchor-aware base bounds from live host size, applies uniform scale from top-left pivot `(0, 0)`, clamps viewport drags, and manages visibility cleanly.
  - `HudLayoutEditOverlay`: Interactive overlay with outside label pills, proportional cursor-tracking corner resize handle, smallest-area hit testing, arrow-key nudging, and non-overlapping floating toolbar.
  - `MinimapDock`: Syncs live drag offsets directly into `HudElementIds.Minimap` and notifies `HudLayoutController` on collapse/expand.
