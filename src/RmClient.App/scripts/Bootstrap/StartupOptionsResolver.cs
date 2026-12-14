using System;
using Godot;
using RmClient.App.Video;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Resolves CLI startup overrides on top of persisted UserSettingsData.
/// </summary>
public static class StartupOptionsResolver
{
    public static string? ResolveConfigPath() => ResolveConfigPath(OS.GetCmdlineUserArgs());

    internal static string? ResolveConfigPath(string[] args)
    {
        var hasSecondaryRole = false;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                var path = arg["--config=".Length..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return path;
                }
            }
            else if (arg.StartsWith("--role=", StringComparison.Ordinal)
                     && UserSettingsData.TryParseClientRole(arg["--role=".Length..], out var role))
            {
                hasSecondaryRole = role == ClientRole.Secondary;
            }
        }

        return hasSecondaryRole
            ? Settings.GodotSettingsRepository.ResolveDefaultJsonPath("secondary")
            : null;
    }

    public static bool HasCmdlineArg(string flag)
    {
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == flag)
            {
                return true;
            }
        }
        return false;
    }

    private enum SessionModeOverride
    {
        None = 0,
        Mqtt = 1,
        Demo = 2,
        StaticDemo = 3,
    }

    private static SessionModeOverride ResolveSessionModeOverride(string[] args)
    {
        var mode = SessionModeOverride.None;
        foreach (var arg in args)
        {
            if (arg is "--static-demo" or "--self-test")
            {
                return SessionModeOverride.StaticDemo;
            }
            if (arg == "--mqtt")
            {
                mode = SessionModeOverride.Mqtt;
            }
            else if (arg == "--demo")
            {
                mode = SessionModeOverride.Demo;
            }
        }
        return mode;
    }

    public static MqttConnectionConfig ResolveMqttConfig(UserSettingsData settings) =>
        ResolveMqttConfig(settings, OS.GetCmdlineUserArgs(), warning => GD.PushWarning(warning));

    internal static MqttConnectionConfig ResolveMqttConfig(UserSettingsData settings, string[] args,
        Action<string>? warn = null)
    {
        var cfg = settings.ToMqttConfig();
        var enabled = cfg.Enabled;
        var host = cfg.Host;
        var port = cfg.Port;
        var clientId = cfg.ClientId;
        var radarFormat = cfg.RadarWireFormat;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--mqtt-host=", StringComparison.Ordinal))
            {
                var candidate = arg["--mqtt-host=".Length..].Trim();
                if (UserSettingsData.IsValidHost(candidate))
                {
                    host = candidate;
                }
            }
            else if (arg.StartsWith("--mqtt-port=", StringComparison.Ordinal)
                     && int.TryParse(arg["--mqtt-port=".Length..], out var parsedPort)
                     && parsedPort is >= 1 and <= 65535)
            {
                port = parsedPort;
            }
            else if (arg.StartsWith("--mqtt-client-id=", StringComparison.Ordinal))
            {
                clientId = arg["--mqtt-client-id=".Length..].Trim();
            }
            else if (arg.StartsWith("--mqtt-radar-format=", StringComparison.Ordinal))
            {
                var fmt = arg["--mqtt-radar-format=".Length..].Trim();
                if (fmt == "nested" || fmt == "flat")
                {
                    radarFormat = fmt;
                }
            }
        }

        switch (ResolveSessionModeOverride(args))
        {
            case SessionModeOverride.Mqtt:
                enabled = true;
                break;
            case SessionModeOverride.Demo:
            case SessionModeOverride.StaticDemo:
                enabled = false;
                break;
        }

        if (!LiveScenario.TryParseClientId(clientId, out _, out _))
        {
            warn?.Invoke("无效的 RM2027 机器人 ID，已禁用 MQTT 连接。");
            enabled = false;
            clientId = cfg.ClientId;
        }
        return new MqttConnectionConfig(enabled, host, port, clientId, radarFormat);
    }

    public static MultiClientConfig ResolveMultiClientConfig(UserSettingsData settings) =>
        ResolveMultiClientConfig(settings, OS.GetCmdlineUserArgs());

    internal static MultiClientConfig ResolveMultiClientConfig(UserSettingsData settings, string[] args)
    {
        var cfg = settings.ToMultiClientConfig();
        var role = cfg.Role;
        var relayHost = cfg.RelayHost;
        var relayPort = cfg.RelayPort;
        var syncMode = cfg.TeamSyncMode;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--role=", StringComparison.Ordinal))
            {
                var roleCode = arg["--role=".Length..].Trim();
                if (UserSettingsData.TryParseClientRole(roleCode, out var parsedRole))
                {
                    role = parsedRole;
                }
            }
            else if (arg.StartsWith("--relay-host=", StringComparison.Ordinal))
            {
                var candidate = arg["--relay-host=".Length..].Trim();
                if (UserSettingsData.IsValidHost(candidate))
                {
                    relayHost = candidate;
                }
            }
            else if (arg.StartsWith("--relay-port=", StringComparison.Ordinal)
                     && int.TryParse(arg["--relay-port=".Length..], out var parsedPort)
                     && parsedPort is >= 1 and <= 65535)
            {
                relayPort = parsedPort;
            }
        }

        var modeOverride = ResolveSessionModeOverride(args);
        if (modeOverride is SessionModeOverride.Demo or SessionModeOverride.StaticDemo)
        {
            role = ClientRole.Standalone;
            syncMode = TeamSyncMode.Off;
        }

        return new MultiClientConfig(
            role,
            relayHost,
            relayPort,
            syncMode,
            cfg.LanHubHost,
            cfg.LanHubPort,
            cfg.LanHubIsHost);
    }

    public static VideoStreamConfig ResolveVideoConfig(UserSettingsData settings) =>
        ResolveVideoConfig(settings, OS.GetCmdlineUserArgs());

    internal static VideoStreamConfig ResolveVideoConfig(UserSettingsData settings, string[] args)
    {
        var cfg = settings.ToVideoConfig();
        var port = cfg.Port;
        var bind = cfg.BindAddress;
        var source = cfg.SourceAddress;
        var decoder = cfg.Decoder;
        var transfer = cfg.Transfer;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--video-port=", StringComparison.Ordinal)
                && int.TryParse(arg["--video-port=".Length..], out var parsedPort)
                && parsedPort is >= 1 and <= 65535)
            {
                port = parsedPort;
            }
            else if (arg.StartsWith("--video-bind=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-bind=".Length..].Trim();
                if (UserSettingsData.IsValidIpv4(candidate))
                {
                    bind = candidate;
                }
            }
            else if (arg.StartsWith("--video-source=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-source=".Length..].Trim();
                if (string.IsNullOrEmpty(candidate) || UserSettingsData.IsValidIpv4(candidate))
                {
                    source = candidate;
                }
            }
            else if (arg.StartsWith("--video-decoder=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-decoder=".Length..].Trim();
                if (Array.IndexOf(UserSettingsData.ValidVideoDecoders, candidate) >= 0)
                {
                    decoder = candidate;
                }
            }
            else if (arg.StartsWith("--video-transfer=", StringComparison.Ordinal))
            {
                var candidate = arg["--video-transfer=".Length..].Trim();
                if (Array.IndexOf(UserSettingsData.ValidVideoTransfers, candidate) >= 0)
                {
                    transfer = candidate;
                }
            }
        }
        if (transfer == "gpu" && decoder != "cuda")
        {
            transfer = "auto";
        }
        return cfg with { Port = port, BindAddress = bind, SourceAddress = source, Decoder = decoder, Transfer = transfer };
    }
}
