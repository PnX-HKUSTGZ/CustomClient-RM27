using Godot;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels.Settings;

/// <summary>
/// Base class for modular settings pages hosted inside SettingsPanel.
/// </summary>
public abstract partial class SettingsPageBase : Control
{
    public abstract string PageId { get; }
    public abstract string NavTitle { get; }
    public abstract string NavSubtitle { get; }

    protected SettingsPageContext Ctx { get; private set; } = null!;
    protected bool IsSyncing { get; private set; }

    public void Initialize(SettingsPageContext ctx)
    {
        Ctx = ctx;
        Name = $"Page_{PageId}";
        SetAnchorsPreset(LayoutPreset.TopLeft);
        Position = Vector2.Zero;
        if (GetParent() is Control parent)
        {
            Size = parent.Size;
        }
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        BuildUi();
        ForceLayoutNow();
    }

    public void Sync(UserSettingsData cfg, MatchState state)
    {
        IsSyncing = true;
        try
        {
            SyncUi(cfg, state);
        }
        finally
        {
            IsSyncing = false;
        }
    }

    public virtual Control? GetInitialFocusControl() => null;

    protected void UpdateSetting(System.Action<UserSettingsData> mutator)
    {
        if (IsSyncing)
        {
            return;
        }
        var settings = Ctx.GetSettings();
        if (settings is null)
        {
            return;
        }
        mutator(settings.Current);
        Ctx.ScheduleSave();
    }

    public virtual void OnActivated()
    {
        ForceLayoutNow();
    }

    public void ForceLayoutNow()
    {
        if (GetParent() is Control parent)
        {
            Position = Vector2.Zero;
            Size = parent.Size;
        }
        foreach (var child in GetChildren())
        {
            if (child is Control ctrl)
            {
                ctrl.Position = Vector2.Zero;
                ctrl.Size = Size;
            }
        }
        ForceSortRecursive(this);
        ForceSortRecursive(this);
    }

    private static void ForceSortRecursive(Node node)
    {
        if (node is Control ctrl && !ctrl.Visible)
        {
            return;
        }
        if (node is Container container)
        {
            container.Notification((int)Container.NotificationSortChildren);
        }
        foreach (var child in node.GetChildren())
        {
            ForceSortRecursive(child);
        }
    }

    public virtual void OnDeactivated()
    {
    }

    protected abstract void BuildUi();

    protected abstract void SyncUi(UserSettingsData cfg, MatchState state);
}
