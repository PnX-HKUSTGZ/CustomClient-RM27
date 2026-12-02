using System;

namespace RmClient.Core.State;

/// <summary>
/// Common scalar telemetry decoded from PNX-Bin v1 flags bit0 (12 bytes).
/// </summary>
public sealed record CommonVehicleExtension(
    ushort CapVoltageMv,
    byte CapEnergyPct,
    byte ChassisMode,
    short ChassisRelYawCdeg,
    short GimbalPitchCdeg,
    uint StatusBits)
{
    public float CapVoltageVolts => CapVoltageMv / 1000f;
    public float ChassisRelYawDegrees => ChassisRelYawCdeg / 100f;
    public float GimbalPitchDegrees => GimbalPitchCdeg / 100f;
}

/// <summary>
/// Hero-specific telemetry decoded from PNX-Bin v1 schema 0x01 (12 bytes).
/// </summary>
public sealed record HeroCustomTelemetry(
    short LobPitchCdeg,
    ushort FricLeftRpm,
    ushort FricRightRpm,
    bool FeederJammed,
    byte ZoomLevel,
    short BallisticOffsetX,
    short BallisticOffsetY)
{
    public float LobPitchDegrees => LobPitchCdeg / 100f;
}

/// <summary>
/// Infantry-specific telemetry decoded from PNX-Bin v1 schema 0x03 (8 bytes).
/// </summary>
public sealed record InfantryCustomTelemetry(
    short SpinRpm,
    byte RuneConfidence,
    byte ShootFreqHz,
    byte BoosterTempC);

/// <summary>
/// Sentry-specific telemetry decoded from PNX-Bin v1 schema 0x07 (12 bytes).
/// </summary>
public sealed record SentryCustomTelemetry(
    byte NavState,
    ushort NavTargetXCm,
    ushort NavTargetYCm,
    bool SubGimbalLocked,
    ushort DecisionCode)
{
    public float NavTargetXMeters => NavTargetXCm / 100f;
    public float NavTargetYMeters => NavTargetYCm / 100f;
}

/// <summary>
/// Engineer telemetry decoded from PNX-Bin v1 schema 0x02 (16 bytes).
/// </summary>
public sealed record EngineerCustomTelemetry(
    short Joint1Cdeg,
    short Joint2Cdeg,
    short Joint3Cdeg,
    short Joint4Cdeg,
    short Joint5Cdeg,
    short Joint6Cdeg,
    byte LimitAlarmBits,
    byte PumpVacuumKpa,
    byte OreSlotBits,
    byte ExchangeFsmStage);

/// <summary>
/// Dart telemetry decoded from PNX-Bin v1 schema 0x08 (8 bytes).
/// </summary>
public sealed record DartCustomTelemetry(
    ushort TensionPosMm,
    byte DartRemaining,
    short GuideOffsetPx,
    byte GateState);

/// <summary>
/// Scalar private vehicle custom state persisted in MatchState.
/// Hot high-frequency visual overlay frames bypass this record by design.
/// </summary>
public sealed record VehicleCustomState(
    bool HasData,
    byte SchemaId,
    byte LastSequence,
    long ReceivedFrames,
    long DroppedFrames,
    double LastUpdatedUnixSeconds,
    CommonVehicleExtension? Common,
    HeroCustomTelemetry? Hero,
    InfantryCustomTelemetry? Infantry,
    SentryCustomTelemetry? Sentry,
    EngineerCustomTelemetry? Engineer,
    DartCustomTelemetry? Dart)
{
    public static readonly VehicleCustomState Empty = new(
        HasData: false,
        SchemaId: 0,
        LastSequence: 0,
        ReceivedFrames: 0,
        DroppedFrames: 0,
        LastUpdatedUnixSeconds: 0.0,
        Common: null,
        Hero: null,
        Infantry: null,
        Sentry: null,
        Engineer: null,
        Dart: null);
}

/// <summary>
/// Optional MPC prediction & spin telemetry decoded from PNX-Bin v1 flags.bit3 (8 bytes).
/// </summary>
public sealed record AimMpcTelemetry(
    ushort PredXNorm,         // 0..10000 -> 0.0..1.0
    ushort PredYNorm,         // 0..10000 -> 0.0..1.0
    short TargetOmegaCradS,   // 0.01 rad/s (ekf_x[7] * 100)
    byte TrackerMeta,         // low4: 0=Lost,1=Detecting,2=Tracking,3=TempLost,4=Switching,5=BuffTrack,6=BuffRecover; high4: lock_id (0..3, 0xF=none)
    byte FireFlags)           // bit0=control, bit1=fire, bit2=high_speed_mode, bit3=buff_cooldown
{
    public float PredXNormalized => Math.Clamp((int)PredXNorm, 0, 10000) / 10000f;
    public float PredYNormalized => Math.Clamp((int)PredYNorm, 0, 10000) / 10000f;
    public float TargetOmegaRadPerSec => TargetOmegaCradS / 100f;
    public byte TrackerState => (byte)(TrackerMeta & 0x0F);
    public byte LockArmorId => (byte)((TrackerMeta >> 4) & 0x0F);
    public bool IsControlActive => (FireFlags & 0x01) != 0;
    public bool CanFire => (FireFlags & 0x02) != 0;
    public bool IsHighSpeedSpin => (FireFlags & 0x04) != 0;
}

/// <summary>
/// High-frequency aim-assist overlay frame dispatched directly over IEventBus without entering MatchState.
/// </summary>
public sealed record AimOverlayFrame(
    byte AimState,
    byte TargetId,
    ushort BoxCxNorm,
    ushort BoxCyNorm,
    byte BoxWNorm,
    byte BoxHNorm,
    ushort DistanceCm,
    byte Sequence,
    double ReceivedUnixSeconds,
    AimMpcTelemetry? Mpc = null)
{
    public float CenterXNormalized => Math.Clamp((int)BoxCxNorm, 0, 10000) / 10000f;
    public float CenterYNormalized => Math.Clamp((int)BoxCyNorm, 0, 10000) / 10000f;
    public float WidthNormalized => BoxWNorm / 255f;
    public float HeightNormalized => BoxHNorm / 255f;
    public float DistanceMeters => DistanceCm / 100f;
}
