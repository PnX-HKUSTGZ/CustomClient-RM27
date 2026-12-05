using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Godot;
using RmClient.Core.Settings;

namespace RmClient.App.Settings;

/// <summary>
/// JSON persistence adapter for UserSettingsService, storing settings in a dedicated config/ folder.
/// </summary>
public sealed class GodotSettingsRepository : ISettingsRepository
{
    public const string LegacyCfgPath = "user://terminal_settings.cfg";
    public const string LegacySection = "preferences";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _jsonPath;

    public string ConfigFilePath => _jsonPath;

    public GodotSettingsRepository(string? customPath = null)
    {
        _jsonPath = string.IsNullOrWhiteSpace(customPath) ? ResolveDefaultJsonPath() : customPath;
    }

    public static string ResolveDefaultJsonPath(string? profileSuffix = null)
    {
        var fileName = string.IsNullOrWhiteSpace(profileSuffix)
            ? "client_settings.json"
            : $"client_settings_{profileSuffix.Trim()}.json";
        var resRoot = ProjectSettings.GlobalizePath("res://");
        if (!string.IsNullOrWhiteSpace(resRoot) && Directory.Exists(resRoot))
        {
            var repoConfigDir = Path.GetFullPath(Path.Combine(resRoot, "..", "..", "config"));
            var parentRepo = Path.GetDirectoryName(repoConfigDir);
            if (parentRepo is not null && File.Exists(Path.Combine(parentRepo, "RmClient.sln")))
            {
                return Path.Combine(repoConfigDir, fileName);
            }
        }
        return Path.Combine(ProjectSettings.GlobalizePath("user://"), "config", fileName);
    }

    public bool TryLoad(out Dictionary<string, object?> values, out int errorCode)
    {
        values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (File.Exists(_jsonPath))
        {
            try
            {
                var json = File.ReadAllText(_jsonPath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        values[prop.Name] = UnwrapJson(prop.Value);
                    }
                    errorCode = 0;
                    return true;
                }
            }
            catch (Exception ex)
            {
                GD.PushWarning($"Failed to load JSON settings from {_jsonPath}: {ex.Message}");
                errorCode = -1;
                return false;
            }
        }

        return TryLoadLegacyCfg(out values, out errorCode);
    }

    public int Save(IReadOnlyDictionary<string, object> values)
    {
        var tempPath = $"{_jsonPath}.{System.Environment.ProcessId}.tmp";
        try
        {
            var dir = Path.GetDirectoryName(_jsonPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(values, JsonOptions);
            File.WriteAllText(tempPath, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _jsonPath, overwrite: true);
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
            GD.PushError($"Failed to save JSON settings to {_jsonPath}: {ex.Message}");
            return -1;
        }
    }

    private static bool TryLoadLegacyCfg(out Dictionary<string, object?> values, out int errorCode)
    {
        values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var config = new ConfigFile();
        var err = config.Load(LegacyCfgPath);
        if (err != Error.Ok)
        {
            errorCode = (int)err;
            return false;
        }

        if (config.HasSection(LegacySection))
        {
            foreach (var key in config.GetSectionKeys(LegacySection))
            {
                values[key] = config.GetValue(LegacySection, key).VariantType switch
                {
                    Variant.Type.Bool => config.GetValue(LegacySection, key).AsBool(),
                    Variant.Type.Int => (int)config.GetValue(LegacySection, key).AsInt64(),
                    Variant.Type.Float => (float)config.GetValue(LegacySection, key).AsDouble(),
                    Variant.Type.String => config.GetValue(LegacySection, key).AsString(),
                    _ => null,
                };
            }
        }

        errorCode = 0;
        return true;
    }

    private static object? UnwrapJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt32(out var i) => i,
        JsonValueKind.Number when element.TryGetInt64(out var l) => l,
        JsonValueKind.Number => (float)element.GetDouble(),
        JsonValueKind.String => element.GetString(),
        _ => null,
    };
}
