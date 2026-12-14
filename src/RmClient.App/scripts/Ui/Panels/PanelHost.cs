using System;
using System.Collections.Generic;
using Godot;
using RmClient.App.Theme;
using RmClient.App.Ui.Components;
using RmClient.App.Ui.Hud;
using RmClient.Core.Commands;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

/// <summary>
/// Manages mutually exclusive modal panel visibility. Keyboard shortcuts remain in AppRoot.
/// </summary>
public partial class PanelHost : Control
{
    public event Action? ClearRequested;
    public event Action? LayoutEditRequested;
    public event Action<string>? PanelChanged;

    public const string Scoreboard = "scoreboard";
    public const string Modules = "modules";
    public const string Settings = "settings";
    public const string Supply17 = "supply17";
    public const string Supply42 = "supply42";
    public const string Map = "map";
    public const string Help = "help";
    public const string Exchange = "exchange";
    public const string Rune = "rune";
    public const string Settlement = "settlement";

    public static readonly string[] PanelIds =
    {
        Scoreboard, Modules, Settings, Supply17, Supply42, Map, Help, Exchange, Rune, Settlement,
    };

    private static readonly Dictionary<string, string> PanelPaths = new(StringComparer.Ordinal)
    {
        [Scoreboard] = "Scoreboard",
        [Modules] = "Modules",
        [Settings] = "Settings",
        [Supply17] = "Supply17",
        [Supply42] = "Supply42",
        [Map] = "Map",
        [Help] = "Help",
        [Exchange] = "Exchange",
        [Rune] = "Rune",
        [Settlement] = "Settlement",
    };

    private readonly Dictionary<string, TerminalPanel> _panels = new(StringComparer.Ordinal);
    private readonly List<(TerminalPanel Panel, Action Handler)> _closeHandlers = new();
    private SettingsPanel? _settingsPanel;
    private string _current = string.Empty;
    private TerminalStore? _store;
    private TerminalCommands? _commands;
    private UserSettingsService? _settings;
    private HudLayoutController? _layoutController;
    private bool _resizeHooked;
    private int _prewarmStep;

    private static readonly string[] PrewarmRefreshPanelIds = { Scoreboard, Modules, Map, Help };
    private static readonly int[] DynamicGlyphSizes = { 12, 13, 15, 16, 17, 18, 19, 20, 21, 22, 24 };
    private const string DynamicPrewarmChars =
        "0123456789.:/%-+|—◉▶◆◇▰LvmsW红蓝己敌全队广播本机离线正常故障未知重装步兵空中哨兵飞镖雷达伤害控制度血量基地前哨";

    public string CurrentPanel => _current;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        foreach (var id in PanelIds)
        {
            var panel = GetNodeOrNull<TerminalPanel>(PanelPaths[id]);
            if (panel is null)
            {
                GD.PushError($"Missing terminal panel: {id}");
                continue;
            }
            _panels[id] = panel;
            var capturedId = id;
            Action closeHandler = () => HidePanel(capturedId);
            panel.CloseRequested += closeHandler;
            _closeHandlers.Add((panel, closeHandler));
            panel.SetActive(false);
        }

        if (_panels.TryGetValue(Settings, out var settingsPanel) && settingsPanel is SettingsPanel preferences)
        {
            _settingsPanel = preferences;
            preferences.ClearRequested += OnSettingsClearRequested;
            preferences.LayoutEditRequested += OnSettingsLayoutEditRequested;
        }

        if (_store is not null && _commands is not null && _settings is not null)
        {
            BindChildren();
        }
        if (_layoutController is not null && _settings is not null)
        {
            BindLayout(_layoutController);
        }
        if (!string.IsNullOrEmpty(_current))
        {
            ShowPanel(_current);
        }
        SetProcess(DisplayServer.GetName() != "headless");
    }

    public override void _Process(double delta)
    {
        var iconCount = RobotIconCatalog.PrewarmCount;
        if (_prewarmStep < iconCount)
        {
            RobotIconCatalog.PrewarmAt(_prewarmStep++);
            return;
        }

        if (_prewarmStep == iconCount)
        {
            _prewarmStep++;
            foreach (var id in PrewarmRefreshPanelIds)
            {
                if (_panels.TryGetValue(id, out var panel) && IsInstanceValid(panel) && !panel.Visible)
                {
                    panel.Refresh();
                }
            }
            return;
        }

        PrewarmPanelGlyphs();
        SetProcess(false);
    }

    public override void _ExitTree()
    {
        foreach (var (panel, handler) in _closeHandlers)
        {
            if (IsInstanceValid(panel))
            {
                panel.CloseRequested -= handler;
            }
        }
        _closeHandlers.Clear();

        if (_settingsPanel is not null && IsInstanceValid(_settingsPanel))
        {
            _settingsPanel.ClearRequested -= OnSettingsClearRequested;
            _settingsPanel.LayoutEditRequested -= OnSettingsLayoutEditRequested;
        }
        if (_resizeHooked)
        {
            Resized -= ApplyLayouts;
            _resizeHooked = false;
        }
        _settingsPanel = null;
    }

    public void BindLayout(HudLayoutController controller)
    {
        _layoutController = controller;
        _settingsPanel?.SetLayoutController(controller);
        if (!IsNodeReady())
        {
            return;
        }
        foreach (var (id, panel) in _panels)
        {
            _layoutController.RegisterZone(HudElementIds.PanelIdToLayoutId(id), new Control?[] { panel }, forceIncludeInBounds: true);
        }
        if (!_resizeHooked)
        {
            Resized += ApplyLayouts;
            _resizeHooked = true;
        }
        ApplyLayouts();
    }

    public void SetPreviewMode(bool preview)
    {
        foreach (var panel in _panels.Values)
        {
            panel.SuppressInitialFocus = preview;
        }
    }

    public void ApplyLayouts()
    {
        if (_layoutController is null || _settings is null)
        {
            return;
        }
        foreach (var id in _panels.Keys)
        {
            _layoutController.ApplyZone(HudElementIds.PanelIdToLayoutId(id), _settings.Current);
        }
    }

    private void OnSettingsClearRequested()
    {
        ClearRequested?.Invoke();
    }

    private void OnSettingsLayoutEditRequested()
    {
        LayoutEditRequested?.Invoke();
    }

    public void Bind(TerminalStore store, TerminalCommands commands, UserSettingsService settings)
    {
        _store = store;
        _commands = commands;
        _settings = settings;
        if (IsNodeReady())
        {
            BindChildren();
        }
    }

    private void BindChildren()
    {
        if (_store is null || _commands is null || _settings is null)
        {
            return;
        }
        foreach (var panel in _panels.Values)
        {
            panel.Bind(_store, _commands, _settings);
        }
    }

    public void TogglePanel(string id)
    {
        if (_current == id)
        {
            HidePanel(id);
        }
        else
        {
            ShowPanel(id);
        }
    }

    public void ShowPanel(string id)
    {
        if (!_panels.ContainsKey(id) || _current == id)
        {
            return;
        }
        if (_panels.TryGetValue(_current, out var activePanel))
        {
            activePanel.SetActive(false);
        }
        _current = id;
        _panels[id].SetActive(true);
        if (_layoutController is not null && _settings is not null)
        {
            _layoutController.ApplyZone(HudElementIds.PanelIdToLayoutId(id), _settings.Current);
        }
        PanelChanged?.Invoke(_current);
    }

    public void HidePanel(string id)
    {
        if (_panels.TryGetValue(id, out var panel))
        {
            panel.SetActive(false);
        }
        if (_current == id)
        {
            _current = string.Empty;
            PanelChanged?.Invoke(_current);
        }
    }

    public void CloseAll()
    {
        if (string.IsNullOrEmpty(_current))
        {
            return;
        }
        foreach (var panel in _panels.Values)
        {
            panel.SetActive(false);
        }
        _current = string.Empty;
        PanelChanged?.Invoke(_current);
    }

    public bool TryDismissActiveConfirmation()
    {
        if (!string.IsNullOrEmpty(_current)
            && _panels.TryGetValue(_current, out var activePanel)
            && activePanel.IsConfirmationOpen)
        {
            return activePanel.DismissConfirmation();
        }
        return false;
    }

    public bool TryAcceptActiveConfirmation()
    {
        if (!string.IsNullOrEmpty(_current)
            && _panels.TryGetValue(_current, out var activePanel)
            && activePanel.IsConfirmationOpen)
        {
            return activePanel.AcceptConfirmation();
        }
        return false;
    }

    public bool HasActiveConfirmation =>
        !string.IsNullOrEmpty(_current)
        && _panels.TryGetValue(_current, out var activePanel)
        && activePanel.IsConfirmationOpen;

    public bool TryHandleActiveKeyCapture(InputEventKey keyEvent) =>
        _current == Settings
        && _settingsPanel is not null
        && _settingsPanel.IsCapturingHotkey
        && _settingsPanel.TryHandleKeyCapture(keyEvent);

    public TerminalPanel? GetPanel(string id)
    {
        return _panels.TryGetValue(id, out var panel) ? panel : null;
    }

    private void PrewarmPanelGlyphs()
    {
        if (!IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }
        try
        {
            var ts = TextServerManager.GetPrimaryInterface();
            var font = UiKit.Font();
            var rids = font.GetRids();
            if (ts is null || rids.Count == 0)
            {
                return;
            }

            var bucket = new Dictionary<int, HashSet<char>>();
            foreach (var panel in _panels.Values)
            {
                if (IsInstanceValid(panel))
                {
                    CollectControlGlyphs(panel, bucket);
                }
            }
            foreach (var size in DynamicGlyphSizes)
            {
                AddChars(bucket, size, DynamicPrewarmChars);
            }

            foreach (var (fontSize, chars) in bucket)
            {
                var sizeVec = new Vector2I(fontSize, 0);
                foreach (var ch in chars)
                {
                    if (char.IsControl(ch))
                    {
                        continue;
                    }
                    foreach (var rid in rids)
                    {
                        var glyph = ts.FontGetGlyphIndex(rid, fontSize, ch, 0);
                        if (glyph > 0)
                        {
                            ts.FontGetGlyphTextureIdx(rid, sizeVec, glyph);
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // Best-effort warmup; ignore platform-specific TextServer quirks.
        }
    }

    private static void CollectControlGlyphs(Node root, Dictionary<int, HashSet<char>> bucket)
    {
        switch (root)
        {
            case Label label:
                AddChars(bucket, label.GetThemeFontSize("font_size"), label.Text);
                break;
            case OptionButton option:
            {
                var size = option.GetThemeFontSize("font_size");
                AddChars(bucket, size, option.Text);
                for (var i = 0; i < option.ItemCount; i++)
                {
                    AddChars(bucket, size, option.GetItemText(i));
                }
                break;
            }
            case BaseButton button:
                AddChars(bucket, button.GetThemeFontSize("font_size"), button is Button b ? b.Text : string.Empty);
                break;
            case LineEdit lineEdit:
            {
                var size = lineEdit.GetThemeFontSize("font_size");
                AddChars(bucket, size, lineEdit.Text);
                AddChars(bucket, size, lineEdit.PlaceholderText);
                break;
            }
        }

        foreach (var child in root.GetChildren())
        {
            CollectControlGlyphs(child, bucket);
        }
    }

    private static void AddChars(Dictionary<int, HashSet<char>> bucket, int fontSize, string? text)
    {
        if (string.IsNullOrEmpty(text) || fontSize <= 0)
        {
            return;
        }
        if (!bucket.TryGetValue(fontSize, out var set))
        {
            set = new HashSet<char>();
            bucket[fontSize] = set;
        }
        foreach (var ch in text)
        {
            set.Add(ch);
        }
    }
}
