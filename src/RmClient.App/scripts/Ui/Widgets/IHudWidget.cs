using RmClient.Core.State;

namespace RmClient.App.Ui.Widgets;

/// <summary>
/// Contract for modular vehicle-specific HUD widgets mounted into upper HUD slots.
/// </summary>
public interface IHudWidget
{
    string WidgetId { get; }
    void Bind(TerminalStore store);
    void Unbind();
}
