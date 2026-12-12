using System;
using System.Collections.Generic;
using System.Text;

namespace RmClient.Core.Settings;

/// <summary>
/// Engine-independent hotkey normalization, reserved-key checks, and conflict detection
/// shared by UserSettingsData loading, GlobalHotkeyRouter, and the Settings UI.
/// </summary>
public static class HotkeyRules
{
    public static readonly HashSet<string> ReservedSystemKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Y", "F1", "F5", "F6", "Escape",
    };

    public static string NormalizeKeyToken(string token)
    {
        var trimmed = token.Trim();
        if (trimmed.Length == 1)
        {
            var ch = trimmed[0];
            if (ch == '`')
            {
                return "Quoteleft";
            }
            if (ch is >= 'a' and <= 'z')
            {
                return char.ToUpperInvariant(ch).ToString();
            }
            return trimmed;
        }
        if (trimmed.Equals("Control", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Ctrl", StringComparison.OrdinalIgnoreCase))
        {
            return "Ctrl";
        }
        if (trimmed.Equals("Alt", StringComparison.OrdinalIgnoreCase))
        {
            return "Alt";
        }
        if (trimmed.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            return "Shift";
        }
        if (trimmed.Equals("Esc", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Escape", StringComparison.OrdinalIgnoreCase))
        {
            return "Escape";
        }
        if (trimmed.Equals("Return", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Enter", StringComparison.OrdinalIgnoreCase))
        {
            return "Enter";
        }
        if (trimmed.Equals("Tab", StringComparison.OrdinalIgnoreCase))
        {
            return "Tab";
        }
        if (trimmed.Equals("Quoteleft", StringComparison.OrdinalIgnoreCase))
        {
            return "Quoteleft";
        }
        if (trimmed.Length is >= 2 and <= 3
            && (trimmed[0] is 'f' or 'F')
            && int.TryParse(trimmed[1..], out var fn)
            && fn is >= 1 and <= 24)
        {
            return $"F{fn}";
        }
        return trimmed;
    }

    public static string NormalizeCanonical(string? canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return string.Empty;
        }

        var parts = canonical.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        var ctrl = false;
        var alt = false;
        var shift = false;
        var keyToken = string.Empty;
        for (var i = 0; i < parts.Length; i++)
        {
            var normalized = NormalizeKeyToken(parts[i]);
            if (i < parts.Length - 1)
            {
                if (normalized == "Ctrl")
                {
                    ctrl = true;
                    continue;
                }
                if (normalized == "Alt")
                {
                    alt = true;
                    continue;
                }
                if (normalized == "Shift")
                {
                    shift = true;
                    continue;
                }
            }
            keyToken = normalized;
        }

        if (string.IsNullOrEmpty(keyToken))
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        if (ctrl) sb.Append("Ctrl+");
        if (alt) sb.Append("Alt+");
        if (shift) sb.Append("Shift+");
        sb.Append(keyToken);
        return sb.ToString();
    }

    public static bool IsReservedSystemKey(string? canonical)
    {
        var normalized = NormalizeCanonical(canonical);
        return normalized.Length > 0
            && !normalized.Contains('+', StringComparison.Ordinal)
            && ReservedSystemKeys.Contains(normalized);
    }

    public static bool IsDisallowedKey(string? canonical)
    {
        var normalized = NormalizeCanonical(canonical);
        return normalized.Length == 0
            || normalized.Length > 64
            || UserSettingsData.IsCombatControlKey(normalized)
            || IsReservedSystemKey(normalized);
    }

    public static string? FindConflict(
        UserSettingsData cfg,
        string canonical,
        string? excludeActionId = null,
        string? excludeMacroId = null)
    {
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return null;
        }

        var normalizedTarget = NormalizeCanonical(canonical);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return null;
        }
        if (UserSettingsData.IsCombatControlKey(normalizedTarget))
        {
            return "机器人战斗控制键";
        }
        if (IsReservedSystemKey(normalizedTarget))
        {
            return $"系统保留键「{normalizedTarget}」";
        }

        foreach (var (actionId, _, displayName) in UserSettingsData.DefaultHotkeyDefinitions)
        {
            if (!string.IsNullOrEmpty(excludeActionId) && string.Equals(actionId, excludeActionId, StringComparison.Ordinal))
            {
                continue;
            }
            var existing = cfg.GetHotkey(actionId);
            if (!string.IsNullOrWhiteSpace(existing)
                && string.Equals(NormalizeCanonical(existing), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return $"面板快捷键「{displayName}」";
            }
        }

        foreach (var macro in cfg.QuickMacros)
        {
            if (!macro.Enabled || string.IsNullOrWhiteSpace(macro.Hotkey))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(excludeMacroId) && string.Equals(macro.Id, excludeMacroId, StringComparison.Ordinal))
            {
                continue;
            }
            if (string.Equals(NormalizeCanonical(macro.Hotkey), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return $"一键宏「{macro.Name}」";
            }
        }

        return null;
    }
}
