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
/// Reserved Engineer telemetry decoded from PNX-Bin v1 schema 0x02 (16 bytes).
/// </summary>
public sealed record EngineerCustomTelemetry(
    ulong ReservedLow,
    ulong ReservedHigh);

/// <summary>
/// Reserved Dart telemetry decoded from PNX-Bin v1 schema 0x08 (8 bytes).
/// </summary>
public sealed record DartCustomTelemetry(
    ulong Reserved);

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
    double ReceivedUnixSeconds)
{
    public float CenterXNormalized => BoxCxNorm / 65535f;
    public float CenterYNormalized => BoxCyNorm / 65535f;
    public float WidthNormalized => BoxWNorm / 255f;
    public float HeightNormalized => BoxHNorm / 255f;
    public float DistanceMeters => DistanceCm / 100f;
}
