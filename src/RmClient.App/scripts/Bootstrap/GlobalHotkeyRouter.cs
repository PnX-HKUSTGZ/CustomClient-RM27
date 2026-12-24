using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Ui.Hud;
using RmClient.App.Ui.Panels;
using RmClient.Core.Commands;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;

namespace RmClient.App.Bootstrap;

/// <summary>
/// Owns global keyboard routing, held/persistent panel stack state, and HUD layout edit mode transitions.
/// </summary>
public sealed class GlobalHotkeyRouter
{
    private readonly BattleHud _hud;
    private readonly PanelHost _panels;
    private readonly HudLayoutEditOverlay _layoutEditOverlay;
    private readonly UserSettingsService _settings;
    private readonly TerminalCommands _commands;
    private readonly Func<ITelemetrySource?> _getTelemetry;
    private readonly Action _triggerFocusMacro;
    private readonly Action<string> _showFeedback;
    private readonly Func<Control?> _getFocusOwner;

    private const ulong RemoteExchangeConfirmWindowMsec = 2500;

    private readonly List<string> _heldPanels = new();
    private readonly Dictionary<string, HotkeyChord> _actionHotkeys = new(StringComparer.Ordinal);
    private readonly List<(QuickMacroBinding Binding, HotkeyChord Chord)> _quickMacros = new();
    private string _persistentPanel = string.Empty;
    private string _pendingRemoteMacroId = string.Empty;
    private ulong _pendingRemoteMacroDeadlineMsec;

    private static readonly (string ActionId, string PanelId)[] HeldPanelActions =
    {
        ("scoreboard", PanelHost.Scoreboard),
        ("modules", PanelHost.Modules),
        ("help", PanelHost.Help),
    };

    private static readonly (string ActionId, string PanelId)[] PersistentPanelActions =
    {
        ("settings", PanelHost.Settings),
        ("map", PanelHost.Map),
        ("supply17", PanelHost.Supply17),
        ("supply42", PanelHost.Supply42),
        ("exchange", PanelHost.Exchange),
        ("rune", PanelHost.Rune),
        ("settlement", PanelHost.Settlement),
    };

    private readonly record struct HotkeyChord(Key Key, bool Ctrl, bool Alt, bool Shift, bool Meta = false)
    {
        public bool Matches(InputEventKey keyEvent, Key key) =>
            key == Key
            && keyEvent.CtrlPressed == Ctrl
            && keyEvent.AltPressed == Alt
            && keyEvent.ShiftPressed == Shift
            && keyEvent.MetaPressed == Meta;
    }

    public GlobalHotkeyRouter(
        BattleHud hud,
        PanelHost panels,
        HudLayoutEditOverlay layoutEditOverlay,
        UserSettingsService settings,
        TerminalCommands commands,
        Func<ITelemetrySource?> getTelemetry,
        Action triggerFocusMacro,
        Action<string> showFeedback,
        Func<Control?> getFocusOwner)
    {
        _hud = hud ?? throw new ArgumentNullException(nameof(hud));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _layoutEditOverlay = layoutEditOverlay ?? throw new ArgumentNullException(nameof(layoutEditOverlay));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
        _getTelemetry = getTelemetry ?? throw new ArgumentNullException(nameof(getTelemetry));
        _triggerFocusMacro = triggerFocusMacro ?? throw new ArgumentNullException(nameof(triggerFocusMacro));
        _showFeedback = showFeedback ?? throw new ArgumentNullException(nameof(showFeedback));
        _getFocusOwner = getFocusOwner ?? throw new ArgumentNullException(nameof(getFocusOwner));
        RefreshBindings();
    }

    public void RefreshBindings()
    {
        _actionHotkeys.Clear();
        foreach (var (actionId, defaultKey, _) in UserSettingsData.DefaultHotkeyDefinitions)
        {
            var rawKey = _settings.Current.GetHotkey(actionId);
            if (TryParseHotkey(rawKey, out var chord) || TryParseHotkey(defaultKey, out chord))
            {
                _actionHotkeys[actionId] = chord;
            }
        }

        _quickMacros.Clear();
        ClearPendingRemoteMacro();
        foreach (var macro in _settings.Current.QuickMacros)
        {
            if (!macro.Enabled || string.IsNullOrWhiteSpace(macro.Hotkey))
            {
                continue;
            }
            if (TryParseHotkey(macro.Hotkey, out var chord))
            {
                _quickMacros.Add((macro.Clone(), chord));
            }
        }
    }

    public bool HandleKeyEvent(InputEventKey keyEvent)
    {
        if (keyEvent.Echo)
        {
            return false;
        }

        var key = keyEvent.PhysicalKeycode != Key.None ? keyEvent.PhysicalKeycode : keyEvent.Keycode;
        if (_hud.IsLayoutEditMode)
        {
            return HandleLayoutEditKey(key, keyEvent);
        }
        if (_panels.TryHandleActiveKeyCapture(keyEvent))
        {
            return true;
        }

        var focusOwner = _getFocusOwner();
        if (focusOwner is LineEdit or TextEdit)
        {
            if (key == Key.Escape && keyEvent.Pressed)
            {
                if (_panels.TryDismissActiveConfirmation())
                {
                    return true;
                }
                focusOwner.ReleaseFocus();
                _persistentPanel = string.Empty;
                _heldPanels.Clear();
                _panels.CloseAll();
                return true;
            }
            return false;
        }

        if (_panels.HasActiveConfirmation)
        {
            if (!keyEvent.Pressed)
            {
                return false;
            }
            var plain = !keyEvent.CtrlPressed && !keyEvent.AltPressed && !keyEvent.ShiftPressed && !keyEvent.MetaPressed;
            if (plain && (key == Key.Y || key == Key.Enter || key == Key.KpEnter))
            {
                return _panels.TryAcceptActiveConfirmation();
            }
            if (plain && (key == Key.N || key == Key.Escape))
            {
                return _panels.TryDismissActiveConfirmation();
            }
            return true;
        }

        var heldId = FindHeldPanelForEvent(keyEvent, key);
        if (!string.IsNullOrEmpty(heldId))
        {
            SetHeldPanel(heldId, keyEvent.Pressed);
            return true;
        }

        if (!keyEvent.Pressed)
        {
            return false;
        }

        foreach (var (actionId, panelId) in PersistentPanelActions)
        {
            if (MatchesAction(actionId, keyEvent, key))
            {
                if (IsActivePanelReservedKey(actionId, key, keyEvent))
                {
                    return false;
                }
                TogglePanel(panelId);
                return true;
            }
        }

        if (string.IsNullOrEmpty(_panels.CurrentPanel) && MatchesAction("focus_macro", keyEvent, key))
        {
            _triggerFocusMacro();
            return true;
        }

        if (MatchesAction("fullscreen", keyEvent, key))
        {
            _settings.Current.Fullscreen = !_settings.Current.Fullscreen;
            _settings.NotifyChanged();
            var saveErr = _settings.Save();
            if (saveErr != 0)
            {
                _showFeedback($"全屏设置保存失败（错误 {saveErr}）");
            }
            return true;
        }

        if (string.IsNullOrEmpty(_panels.CurrentPanel))
        {
            foreach (var (macro, chord) in _quickMacros)
            {
                if (chord.Matches(keyEvent, key))
                {
                    ExecuteQuickMacro(macro);
                    return true;
                }
            }
        }

        var noModifiers = !keyEvent.CtrlPressed && !keyEvent.AltPressed && !keyEvent.ShiftPressed && !keyEvent.MetaPressed;
        var handled = false;
        switch (key)
        {
            case Key.Escape when noModifiers:
                _persistentPanel = string.Empty;
                _heldPanels.Clear();
                _panels.CloseAll();
                handled = true;
                break;
            case Key.F5 when noModifiers:
                if (_commands.IsLiveTransport)
                {
                    _showFeedback("MQTT 实时模式下不支持重置演示状态");
                    handled = true;
                    break;
                }
                var telemetry = _getTelemetry();
                telemetry?.Stop();
                telemetry?.SetPaused(false);
                _commands.ResetDemo();
                if (!StartupOptionsResolver.HasCmdlineArg("--static-demo"))
                {
                    telemetry?.Start();
                }
                handled = true;
                break;
            case Key.F6 when noModifiers:
                if (_commands.IsLiveTransport)
                {
                    _showFeedback("MQTT 实时模式下比赛时间由裁判系统同步");
                    handled = true;
                    break;
                }
                var currentTelemetry = _getTelemetry();
                var nextPaused = !(currentTelemetry?.IsPaused ?? false);
                currentTelemetry?.SetPaused(nextPaused);
                _showFeedback(nextPaused ? "计时已暂停" : "计时已继续");
                handled = true;
                break;
            case Key.Y when noModifiers:
                if (string.IsNullOrEmpty(_panels.CurrentPanel) && _hud.StatusOverlay.IsRespawnVisible)
                {
                    _commands.RequestRespawn(paid: false);
                    handled = true;
                }
                break;
            case Key.F1 when noModifiers:
                if (string.IsNullOrEmpty(_panels.CurrentPanel) && _hud.StatusOverlay.IsRespawnVisible)
                {
                    _commands.RequestRespawn(paid: true);
                    handled = true;
                }
                break;
        }

        return handled;
    }

    public void ReleaseHeldPanels()
    {
        if (_heldPanels.Count == 0)
        {
            return;
        }
        _heldPanels.Clear();
        if (!string.IsNullOrEmpty(_persistentPanel))
        {
            _panels.ShowPanel(_persistentPanel);
        }
        else
        {
            _panels.CloseAll();
        }
    }

    public void TogglePanel(string id)
    {
        ClearPendingRemoteMacro();
        _heldPanels.Clear();
        _persistentPanel = _panels.CurrentPanel == id ? string.Empty : id;
        _panels.TogglePanel(id);
    }

    public void OnPanelChanged(string currentPanel)
    {
        if (string.IsNullOrEmpty(currentPanel))
        {
            _persistentPanel = string.Empty;
            _heldPanels.Clear();
        }
    }

    public void EnterLayoutEdit()
    {
        _persistentPanel = string.Empty;
        _heldPanels.Clear();
        _panels.CloseAll();
        _panels.SetPreviewMode(true);
        _hud.SetLayoutEditMode(true);
    }

    public void WakeEditPanel(string? panelId)
    {
        _persistentPanel = string.Empty;
        _heldPanels.Clear();
        if (string.IsNullOrEmpty(panelId))
        {
            _panels.CloseAll();
            _layoutEditOverlay.SetEditingPanel(null);
            return;
        }
        _panels.SetPreviewMode(true);
        _panels.ShowPanel(panelId);
        _layoutEditOverlay.SetEditingPanel(panelId);
    }

    public void ExitLayoutEdit()
    {
        _panels.SetPreviewMode(false);
        _panels.CloseAll();
    }

    private bool HandleLayoutEditKey(Key key, InputEventKey keyEvent)
    {
        var editPanelId = FindAnyPanelForEvent(keyEvent, key);
        if (!keyEvent.Pressed)
        {
            return !string.IsNullOrEmpty(editPanelId);
        }
        if (key == Key.Escape)
        {
            if (_layoutEditOverlay.ActivePanelId is not null)
            {
                WakeEditPanel(null);
            }
            else
            {
                _hud.SetLayoutEditMode(false);
                ExitLayoutEdit();
                var saveErr = _settings.Save();
                if (saveErr != 0)
                {
                    _showFeedback($"布局设置保存失败（错误 {saveErr}）");
                }
            }
            return true;
        }
        if (_layoutEditOverlay.HandleNudgeKey(key, keyEvent.ShiftPressed))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(editPanelId))
        {
            var nextId = _layoutEditOverlay.ActivePanelId == editPanelId ? null : editPanelId;
            WakeEditPanel(nextId);
            return true;
        }
        return false;
    }

    private bool MatchesAction(string actionId, InputEventKey keyEvent, Key key) =>
        _actionHotkeys.TryGetValue(actionId, out var chord) && chord.Matches(keyEvent, key);

    private string FindHeldPanelForEvent(InputEventKey keyEvent, Key key)
    {
        foreach (var (actionId, panelId) in HeldPanelActions)
        {
            if (!_actionHotkeys.TryGetValue(actionId, out var chord))
            {
                continue;
            }
            if (keyEvent.Pressed)
            {
                if (chord.Matches(keyEvent, key))
                {
                    return panelId;
                }
            }
            else if (key == chord.Key && _heldPanels.Contains(panelId))
            {
                return panelId;
            }
        }
        return string.Empty;
    }

    private string FindAnyPanelForEvent(InputEventKey keyEvent, Key key)
    {
        foreach (var (actionId, panelId) in HeldPanelActions)
        {
            if (_actionHotkeys.TryGetValue(actionId, out var chord)
                && (keyEvent.Pressed ? chord.Matches(keyEvent, key) : key == chord.Key))
            {
                return panelId;
            }
        }
        foreach (var (actionId, panelId) in PersistentPanelActions)
        {
            if (_actionHotkeys.TryGetValue(actionId, out var chord)
                && (keyEvent.Pressed ? chord.Matches(keyEvent, key) : key == chord.Key))
            {
                return panelId;
            }
        }
        return string.Empty;
    }

    private bool IsActivePanelReservedKey(string actionId, Key key, InputEventKey keyEvent)
    {
        if (actionId == "settings")
        {
            return false;
        }
        return _panels.CurrentPanel switch
        {
            PanelHost.Map => actionId != "map"
                && (_panels.GetPanel(PanelHost.Map) as MapPanel)?.IsSentryMode != true
                && IsMapPanelReservedKey(key, keyEvent),
            PanelHost.Exchange => actionId != "exchange"
                && IsExchangePanelReservedKey(
                    key,
                    keyEvent,
                    (_panels.GetPanel(PanelHost.Exchange) as ExchangePanel)?.IsAssemblyMode == true),
            PanelHost.Rune => actionId != "rune"
                && (_panels.GetPanel(PanelHost.Rune) as StagePanel)?.IsDartMode == true
                && IsDartPanelReservedKey(key, keyEvent),
            _ => false,
        };
    }

    private static bool IsMapPanelReservedKey(Key key, InputEventKey keyEvent) =>
        !keyEvent.CtrlPressed && !keyEvent.AltPressed && !keyEvent.MetaPressed
        && (key is Key.A or Key.B or Key.I or Key.Key1 or Key.Key2 or Key.Key3 or Key.Key4
            || (key >= Key.A && key <= Key.Z && DomainLabels.IsAllowedMapClickAscii((int)key)));

    private static bool IsExchangePanelReservedKey(Key key, InputEventKey keyEvent, bool isAssemblyMode)
    {
        if (keyEvent.CtrlPressed || keyEvent.AltPressed || keyEvent.ShiftPressed || keyEvent.MetaPressed)
        {
            return false;
        }
        if (isAssemblyMode)
        {
            return key is Key.Key1 or Key.Key2 or Key.Key3 or Key.Key4
                or Key.Kp1 or Key.Kp2 or Key.Kp3 or Key.Kp4
                or Key.K or Key.L;
        }
        return key is Key.Key1 or Key.Key2 or Key.Key3 or Key.Kp1 or Key.Kp2 or Key.Kp3;
    }

    private static bool IsDartPanelReservedKey(Key key, InputEventKey keyEvent) =>
        !keyEvent.CtrlPressed && !keyEvent.AltPressed && !keyEvent.MetaPressed
        && key is Key.J or Key.F or Key.L;

    private void ClearPendingRemoteMacro()
    {
        _pendingRemoteMacroId = string.Empty;
        _pendingRemoteMacroDeadlineMsec = 0;
    }

    private bool ExecuteQuickMacro(QuickMacroBinding macro) => macro.ActionType switch
    {
        "purchase_ammo" => _commands.PurchaseAmmo(macro.Param1, macro.Param2),
        "remote_exchange" when Enum.IsDefined(typeof(RemoteExchangeKind), macro.Param1) =>
            ExecuteRemoteExchangeMacro(macro, (RemoteExchangeKind)macro.Param1),
        "tactical_macro" when macro.Param1 is > 0 and <= byte.MaxValue
            && Enum.IsDefined(typeof(TacticalMacroKind), (byte)macro.Param1)
            && (TacticalMacroKind)macro.Param1 != TacticalMacroKind.None =>
            _commands.SendTacticalMacro(
                (TacticalMacroKind)macro.Param1,
                new NormalizedPoint(0.5f, 0.5f),
                enemyId: macro.Param2),
        _ => false,
    };

    private bool ExecuteRemoteExchangeMacro(QuickMacroBinding macro, RemoteExchangeKind kind)
    {
        var now = Time.GetTicksMsec();
        if (string.Equals(_pendingRemoteMacroId, macro.Id, StringComparison.Ordinal)
            && now <= _pendingRemoteMacroDeadlineMsec)
        {
            ClearPendingRemoteMacro();
            return _commands.RemoteExchange(kind);
        }

        _pendingRemoteMacroId = macro.Id;
        _pendingRemoteMacroDeadlineMsec = now + RemoteExchangeConfirmWindowMsec;
        var hotkeyLabel = Ui.Panels.Settings.HotkeyFormatter.ToDisplayLabel(macro.Hotkey);
        _showFeedback($"再次按下 [{hotkeyLabel}] 确认远程兑换（{macro.Name}，2.5 秒内有效）");
        return false;
    }

    private static bool TryParseHotkey(string? text, out HotkeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var ctrl = false;
        var alt = false;
        var shift = false;
        var key = Key.None;

        for (var i = 0; i < parts.Length; i++)
        {
            var token = HotkeyRules.NormalizeKeyToken(parts[i]);
            if (i < parts.Length - 1)
            {
                if (token == "Ctrl")
                {
                    ctrl = true;
                    continue;
                }
                if (token == "Alt")
                {
                    alt = true;
                    continue;
                }
                if (token == "Shift")
                {
                    shift = true;
                    continue;
                }
                return false;
            }

            if (!TryParseSingleKey(token, out key))
            {
                return false;
            }
        }

        if (key == Key.None)
        {
            return false;
        }

        chord = new HotkeyChord(key, ctrl, alt, shift);
        return true;
    }

    private static bool TryParseSingleKey(string token, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        token = Ui.Panels.Settings.HotkeyFormatter.NormalizeKeyToken(token);
        if (token.Length == 1)
        {
            var ch = token[0];
            if (ch is >= '0' and <= '9')
            {
                key = Key.Key0 + (ch - '0');
                return true;
            }
        }

        if (!int.TryParse(token, out _) && Enum.TryParse<Key>(token, ignoreCase: true, out var parsed) && parsed != Key.None)
        {
            key = parsed;
            return true;
        }

        var found = OS.FindKeycodeFromString(token);
        if (found != Key.None)
        {
            key = found;
            return true;
        }
        return false;
    }

    private void SetHeldPanel(string id, bool pressed)
    {
        if (pressed)
        {
            if (_heldPanels.Count == 0)
            {
                _persistentPanel = _panels.CurrentPanel;
            }
            if (!_heldPanels.Contains(id))
            {
                _heldPanels.Add(id);
            }
            _panels.ShowPanel(id);
        }
        else
        {
            _heldPanels.Remove(id);
            if (_heldPanels.Count > 0)
            {
                _panels.ShowPanel(_heldPanels[^1]);
            }
            else if (!string.IsNullOrEmpty(_persistentPanel))
            {
                _panels.ShowPanel(_persistentPanel);
            }
            else
            {
                _panels.CloseAll();
            }
        }
    }
}
