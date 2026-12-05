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
    public static string? ResolveConfigPath()
    {
        var hasSecondaryRole = false;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                var path = arg["--config=".Length..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(path))
                {
                    return path;
                }
            }
            else if (string.Equals(arg, "--role=secondary", StringComparison.OrdinalIgnoreCase))
            {
                hasSecondaryRole = true;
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

    public static MqttConnectionConfig ResolveMqttConfig(UserSettingsData settings)
    {
        var cfg = settings.ToMqttConfig();
        var enabled = cfg.Enabled;
        var host = cfg.Host;
        var port = cfg.Port;
        var clientId = cfg.ClientId;
        var radarFormat = cfg.RadarWireFormat;

        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == "--mqtt")
            {
                enabled = true;
            }
            else if (arg == "--demo" || arg == "--static-demo")
            {
                enabled = false;
            }
            else if (arg.StartsWith("--mqtt-host=", StringComparison.Ordinal))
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
                var cid = arg["--mqtt-client-id=".Length..].Trim();
                if (cid.Length > 0 && cid.Length <= 64)
                {
                    clientId = cid;
                }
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

        if (HasCmdlineArg("--static-demo") || HasCmdlineArg("--self-test"))
        {
            enabled = false;
        }

        return new MqttConnectionConfig(enabled, host, port, clientId, radarFormat);
    }

    public static MultiClientConfig ResolveMultiClientConfig(UserSettingsData settings)
    {
        var cfg = settings.ToMultiClientConfig();
        var role = cfg.Role;
        var relayHost = cfg.RelayHost;
        var relayPort = cfg.RelayPort;
        var syncMode = cfg.TeamSyncMode;

        foreach (var arg in OS.GetCmdlineUserArgs())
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

        if (HasCmdlineArg("--static-demo") || HasCmdlineArg("--self-test"))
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

    public static VideoStreamConfig ResolveVideoConfig(UserSettingsData settings)
    {
        var cfg = settings.ToVideoConfig();
        var port = cfg.Port;
        var bind = cfg.BindAddress;
        var source = cfg.SourceAddress;
        var decoder = cfg.Decoder;
        var transfer = cfg.Transfer;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg.StartsWith("--video-port=", StringComparison.Ordinal)
                && int.TryParse(arg["--video-port=".Length..], out var parsedPort))
            {
                port = parsedPort;
            }
            else if (arg.StartsWith("--video-bind=", StringComparison.Ordinal))
            {
                bind = arg["--video-bind=".Length..];
            }
            else if (arg.StartsWith("--video-source=", StringComparison.Ordinal))
            {
                source = arg["--video-source=".Length..];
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
        return cfg with { Port = port, BindAddress = bind, SourceAddress = source, Decoder = decoder, Transfer = transfer };
    }
}
