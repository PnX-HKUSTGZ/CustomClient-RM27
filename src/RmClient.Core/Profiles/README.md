# Vehicle Profiles

Defines vehicle-specific HUD slot layouts and widget bindings (`VehicleHudProfiles.cs`)
for Heavy (ID 1), Infantry (ID 3/4/5), Aerial (ID 6), Sentry (ID 7), and Dart (ID 8).
ID 2/102 is reserved in RM2027 and resolves to `VehicleKind.Unknown`.

Responsibilities:
- Define `VehicleKind` and HUD slot identifiers (`UpperLeft`, `UpperRight`).
- Map robot IDs to default widget sets with per-operator `UserSettingsData.VehicleSlotOverrides`.
- Stay independent from Godot scene types.
