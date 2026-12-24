using System;
using System.Text;
using Godot;
using RmClient.Core.Settings;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Converts Godot Key events to canonical hotkey strings compatible with GlobalHotkeyRouter,
/// formats display labels, and checks conflicts across panel hotkeys and quick macros.
/// </summary>
public static class HotkeyFormatter
{
    public const string CaptureRestrictionHint =
        "硬件 Fn 键无法被系统捕获；16 个车控透传键（WASD/Shift/Ctrl/QERFGZXCVB）不可单独绑定";

    public static bool IsModifierOnly(Key key) => key is
        Key.Ctrl or Key.Alt or Key.Shift or Key.Meta or
        Key.Capslock or Key.Numlock or Key.Scrolllock;

    public static bool TryFormatKeyEvent(InputEventKey keyEvent, out string canonical)
    {
        canonical = string.Empty;
        var key = keyEvent.PhysicalKeycode != Key.None ? keyEvent.PhysicalKeycode : keyEvent.Keycode;
        if (key == Key.None || IsModifierOnly(key))
        {
            return false;
        }

        var keyToken = FormatSingleKey(key);
        if (string.IsNullOrEmpty(keyToken))
        {
            return false;
        }

        var sb = new StringBuilder();
        if (keyEvent.CtrlPressed)
        {
            sb.Append("Ctrl+");
        }
        if (keyEvent.AltPressed)
        {
            sb.Append("Alt+");
        }
        if (keyEvent.ShiftPressed)
        {
            sb.Append("Shift+");
        }
        sb.Append(keyToken);
        canonical = sb.ToString();
        return true;
    }

    public static string ToDisplayLabel(string? canonical)
    {
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return "未绑定";
        }

        var parts = canonical.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return "未绑定";
        }

        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i] switch
            {
                "Quoteleft" => "` (反引号)",
                "Escape" or "Esc" => "Esc",
                "Return" => "Enter",
                "Ctrl" or "Control" => "Ctrl",
                var kp when kp.Length == 3 && kp.StartsWith("Kp", StringComparison.Ordinal) && char.IsDigit(kp[2]) => $"小键盘 {kp[2]}",
                _ => parts[i],
            };
        }
        return string.Join(" + ", parts);
    }

    public static string? FindConflict(
        UserSettingsData cfg,
        string canonical,
        string? excludeActionId = null,
        string? excludeMacroId = null) =>
        HotkeyRules.FindConflict(cfg, canonical, excludeActionId, excludeMacroId);

    public static string NormalizeKeyToken(string token) =>
        HotkeyRules.NormalizeKeyToken(token);

    private static string FormatSingleKey(Key key)
    {
        if (key is >= Key.Key0 and <= Key.Key9)
        {
            return ((char)('0' + (key - Key.Key0))).ToString();
        }
        if (key is >= Key.Kp0 and <= Key.Kp9)
        {
            return $"Kp{(int)(key - Key.Kp0)}";
        }
        return key.ToString();
    }
}
