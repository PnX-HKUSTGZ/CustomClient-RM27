using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Settings;
using RmClient.App.Ui.Hud;
using RmClient.App.Ui.Panels;
using RmClient.Core.Commands;
using RmClient.Core.Settings;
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

    private readonly List<string> _heldPanels = new();
    private string _persistentPanel = string.Empty;
    private bool _paused;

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

        var heldId = key switch
        {
            Key.Tab => PanelHost.Scoreboard,
            Key.Quoteleft => PanelHost.Modules,
            Key.F12 => PanelHost.Help,
            _ => string.Empty,
        };

        if (!string.IsNullOrEmpty(heldId))
        {
            SetHeldPanel(heldId, keyEvent.Pressed);
            return true;
        }

        if (!keyEvent.Pressed)
        {
            return false;
        }

        var requested = string.Empty;
        var handled = false;
        switch (key)
        {
            case Key.P:
                requested = PanelHost.Settings;
                break;
            case Key.M:
                requested = PanelHost.Map;
                break;
            case Key.O:
                requested = PanelHost.Supply17;
                break;
            case Key.I:
                if (_panels.CurrentPanel == PanelHost.Map)
                {
                    return false;
                }
                requested = PanelHost.Supply42;
                break;
            case Key.H:
                requested = PanelHost.Exchange;
                break;
            case Key.F:
                requested = PanelHost.Rune;
                break;
            case Key.K:
                requested = PanelHost.Deployment;
                break;
            case Key.Escape:
                if (_panels.TryDismissActiveConfirmation())
                {
                    handled = true;
                    break;
                }
                _persistentPanel = string.Empty;
                _heldPanels.Clear();
                _panels.CloseAll();
                handled = true;
                break;
            case Key.F5:
                if (_commands.IsLiveTransport)
                {
                    _commands.ResetDemo();
                    handled = true;
                    break;
                }
                var telemetry = _getTelemetry();
                telemetry?.Stop();
                _commands.ResetDemo();
                if (!StartupOptionsResolver.HasCmdlineArg("--static-demo"))
                {
                    telemetry?.Start();
                }
                handled = true;
                break;
            case Key.F6:
                if (_commands.IsLiveTransport)
                {
                    _showFeedback("MQTT 实时模式下比赛时间由裁判系统同步");
                    handled = true;
                    break;
                }
                _paused = !_paused;
                _getTelemetry()?.SetPaused(_paused);
                _showFeedback(_paused ? "计时已暂停" : "计时已继续");
                handled = true;
                break;
            case Key.F7:
                _triggerFocusMacro();
                handled = true;
                break;
            case Key.F8:
                requested = PanelHost.Settlement;
                break;
            case Key.F11:
                _settings.Current.Fullscreen = !_settings.Current.Fullscreen;
                _settings.NotifyChanged();
                _settings.Save();
                handled = true;
                break;
        }

        if (!string.IsNullOrEmpty(requested))
        {
            TogglePanel(requested);
            handled = true;
        }

        return handled;
    }

    public void TogglePanel(string id)
    {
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
        if (!keyEvent.Pressed)
        {
            return key is Key.Tab or Key.Quoteleft or Key.F12 or Key.P or Key.M or Key.O or Key.I or Key.H or Key.F or Key.K or Key.F8;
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
                _settings.Save();
            }
            return true;
        }
        if (_layoutEditOverlay.HandleNudgeKey(key, keyEvent.ShiftPressed))
        {
            return true;
        }
        var editPanelId = key switch
        {
            Key.Tab => PanelHost.Scoreboard,
            Key.Quoteleft => PanelHost.Modules,
            Key.F12 => PanelHost.Help,
            Key.P => PanelHost.Settings,
            Key.M => PanelHost.Map,
            Key.O => PanelHost.Supply17,
            Key.I => PanelHost.Supply42,
            Key.H => PanelHost.Exchange,
            Key.F => PanelHost.Rune,
            Key.K => PanelHost.Deployment,
            Key.F8 => PanelHost.Settlement,
            _ => string.Empty,
        };
        if (!string.IsNullOrEmpty(editPanelId))
        {
            var nextId = _layoutEditOverlay.ActivePanelId == editPanelId ? null : editPanelId;
            WakeEditPanel(nextId);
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
