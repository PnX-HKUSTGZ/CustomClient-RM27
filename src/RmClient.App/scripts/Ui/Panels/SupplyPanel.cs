using System;
using Godot;
using RmClient.App.Theme;
using RmClient.Core.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.State;

namespace RmClient.App.Ui.Panels;

public partial class SupplyPanel : TerminalPanel
{
    [Export]
    public int Caliber { get; set; } = 17;

    private int _amount;
    private Label _ammoValue = null!;
    private Label _creditsValue = null!;
    private Label _maxValue = null!;
    private Label _selection = null!;
    private Button _initialStepButton = null!;
    private Button _confirmButton = null!;

    public int PendingAmount => _amount;

    protected override void RegisterEventSubscriptions()
    {
        SubscribeRefresh<ActiveRobotChangedEvent>();
        SubscribeRefresh<CreditsUpdatedEvent>();
        SubscribeRefresh<RobotAmmoUpdatedEvent>();
        SubscribeRefresh<Core.Events.Runtime.ModuleStatusUpdatedEvent>();
        SubscribeRefresh<DemoStateResetEvent>();
    }

    protected override void BuildContent()
    {
        var section = Body.GetNode<Control>("Supply");

        // 1. Top summary card (current ammo / credits / max affordable)
        var card = UiKit.CreatePanel(section, new Rect2(16f, 14f, 788f, 74f), new Color(0.045f, 0.065f, 0.095f, 0.85f));
        TextAt(card, "当前弹量", new Rect2(20f, 8f, 230f, 22f), 14, UiKit.Muted);
        _ammoValue = TextAt(card, "—", new Rect2(20f, 32f, 230f, 34f), 24, UiKit.Text);

        TextAt(card, "金币余额", new Rect2(279f, 8f, 230f, 22f), 14, UiKit.Muted);
        _creditsValue = TextAt(card, "—", new Rect2(279f, 32f, 230f, 34f), 24, UiKit.Gold);

        TextAt(card, "最大可兑", new Rect2(538f, 8f, 230f, 22f), 14, UiKit.Muted);
        _maxValue = TextAt(card, "—", new Rect2(538f, 32f, 230f, 34f), 24, UiKit.Cyan);

        // 2. One-click quick preset bar
        TextAt(section, "一键快捷档位", new Rect2(16f, 96f, 240f, 22f), 14, UiKit.Muted);
        int[] presets = Caliber == 17 ? new[] { 50, 100, 200 } : new[] { 5, 10, 20 };
        const float presetWidth = 188f;
        const float presetGap = 12f;
        for (var i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            ButtonAt(
                section,
                $"{preset} 发",
                new Rect2(16f + i * (presetWidth + presetGap), 122f, presetWidth, 42f),
                () => SetAmount(preset));
        }
        ButtonAt(
            section,
            "最大可兑",
            new Rect2(16f + 3 * (presetWidth + presetGap), 122f, presetWidth, 42f),
            SelectMaxAffordable);

        // 3. Compact fine-tune bar & prominent confirm button
        _selection = TextAt(section, string.Empty, new Rect2(16f, 174f, 788f, 28f), 19, UiKit.Cyan, HorizontalAlignment.Center);

        int[] fineSteps = Caliber == 17
            ? new[] { -50, -10, 10, 20 }
            : new[] { -10, -5, 5, 20 };
        const float fineWidth = 149f;
        const float fineGap = 10.75f;
        for (var i = 0; i < fineSteps.Length; i++)
        {
            var delta = fineSteps[i];
            var label = delta > 0 ? $"+{delta}" : delta.ToString();
            var btn = ButtonAt(
                section,
                label,
                new Rect2(16f + i * (fineWidth + fineGap), 208f, fineWidth, 40f),
                () => AdjustAmount(delta));
            if ((Caliber == 17 && delta == 10) || (Caliber != 17 && delta == 5))
            {
                _initialStepButton = btn;
            }
        }
        ButtonAt(
            section,
            "清零",
            new Rect2(16f + 4 * (fineWidth + fineGap), 208f, fineWidth, 40f),
            ClearAmount);

        _confirmButton = ButtonAt(section, "兑换 · 需确认", new Rect2(16f, 264f, 788f, 48f), RequestPurchase);
        _confirmButton.AddThemeStyleboxOverride("normal", UiKit.CreateButtonStyle(new Color(0.11f, 0.14f, 0.19f, 0.96f), UiKit.Accent));
        _confirmButton.AddThemeStyleboxOverride("hover", UiKit.CreateButtonStyle(new Color(0.15f, 0.19f, 0.25f, 1f), UiKit.Accent));
        _confirmButton.AddThemeFontSizeOverride("font_size", 20);
        _confirmButton.Disabled = true;
        SetProcessUnhandledKeyInput(false);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!IsVisibleInTree() || IsConfirmationOpen || @event is not InputEventKey key || !key.Pressed || key.Echo)
        {
            return;
        }
        var focused = GetViewport()?.GuiGetFocusOwner();
        if (focused is Button btn && btn != _confirmButton)
        {
            return;
        }
        var code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        if (code is Key.Enter or Key.KpEnter && _amount > 0)
        {
            RequestPurchase();
            GetViewport().SetInputAsHandled();
        }
    }

    protected override Control? GetInitialFocusControl() => _initialStepButton;

    public override void SetActive(bool active)
    {
        if (!active)
        {
            _amount = 0;
        }
        SetProcessUnhandledKeyInput(active);
        base.SetActive(active);
    }

    public override void Refresh()
    {
        if (Store is null)
        {
            return;
        }
        var robot = Store.State.GetActiveRobot();
        var ammo = robot?.Ammo ?? 0;
        var cost = _amount > 0 ? TerminalCommands.GetPurchaseCost(_amount, Caliber) : 0;
        var maxAffordable = ComputeMaxExchangeable(ammo);
        var shooterModuleKey = Caliber == 42 ? "big_shooter" : "small_shooter";
        var shooterOnline = Store.State.Modules.TryGetValue(shooterModuleKey, out var sOn)
            ? sOn
            : (!Store.State.Modules.TryGetValue("shooter", out var legacyOn) || legacyOn);
        var shooterWarn = shooterOnline ? string.Empty : "  |  ⚠ 测速模块离线";

        UiKit.SetLabelText(_ammoValue, $"{ammo} / {TerminalCommands.MaxAmmo}");
        UiKit.SetLabelText(_creditsValue, $"{Store.State.Credits}");
        UiKit.SetLabelText(_maxValue, $"{maxAffordable} 发");
        UiKit.SetLabelText(_selection, $"本次 +{_amount} 发   ·   预计消耗 {cost} 金币   （{Caliber} mm 单次上限 {TerminalCommands.MaxPurchaseAmount}）{shooterWarn}");
        _confirmButton.Disabled = _amount <= 0;
    }

    private int ComputeMaxExchangeable(int currentAmmo)
    {
        if (Store is null)
        {
            return 0;
        }
        var unitCost = Caliber == 42 ? TerminalCommands.Ammo42UnitCost : TerminalCommands.Ammo17UnitCost;
        var maxAffordable = Math.Min(TerminalCommands.MaxPurchaseAmount, Store.State.Credits / Math.Max(unitCost, 1));
        if (!Store.State.IsLiveMode)
        {
            var room = Math.Max(0, TerminalCommands.MaxAmmo - currentAmmo);
            maxAffordable = Math.Min(maxAffordable, room);
        }
        if (Caliber == 17)
        {
            maxAffordable = (maxAffordable / 10) * 10;
        }
        return Math.Max(0, maxAffordable);
    }

    private void SetAmount(int targetAmount)
    {
        _amount = Math.Clamp(targetAmount, 0, TerminalCommands.MaxPurchaseAmount);
        RefreshIfReady();
    }

    private void SelectMaxAffordable()
    {
        if (Store is null)
        {
            return;
        }
        var ammo = Store.State.GetActiveRobot()?.Ammo ?? 0;
        SetAmount(ComputeMaxExchangeable(ammo));
    }

    private void AdjustAmount(int delta)
    {
        _amount = Math.Clamp(_amount + delta, 0, TerminalCommands.MaxPurchaseAmount);
        RefreshIfReady();
    }

    private void ClearAmount()
    {
        _amount = 0;
        CancelConfirmation();
        RefreshIfReady();
    }

    private bool Validate(int amount, int robotId, TeamSide team)
    {
        if (Store is null || Commands is null)
        {
            SetFeedback("接口未绑定，无法兑换。", isError: true);
            return false;
        }
        var robot = Store.State.GetActiveRobot();
        if (robot is null || robot.Id != robotId || Store.State.ActiveTeam != team)
        {
            SetFeedback("登录机器人已改变，请重新确认。", isError: true);
            return false;
        }
        var cost = TerminalCommands.GetPurchaseCost(amount, Caliber);
        if (cost < 0 || amount <= 0)
        {
            SetFeedback($"请先选择 1–{TerminalCommands.MaxPurchaseAmount} 发弹量。", isError: true);
            return false;
        }
        if (Store.State.IsLiveMode)
        {
            if (Caliber == 17 && amount % 10 != 0)
            {
                SetFeedback("RM2027 17 mm 补弹数量必须是 10 的倍数。", isError: true);
                return false;
            }
            return true;
        }
        if (cost > Store.State.Credits)
        {
            SetFeedback("余额不足，兑换已拒绝。", isError: true);
            return false;
        }
        if (robot.Ammo + amount > TerminalCommands.MaxAmmo)
        {
            SetFeedback("兑换后弹量超过 1000，请清零后重新选择。", isError: true);
            return false;
        }
        return true;
    }

    private void RequestPurchase()
    {
        if (Store is null)
        {
            return;
        }
        var robot = Store.State.GetActiveRobot();
        var activeTeam = Store.State.ActiveTeam;
        if (robot is null || !Validate(_amount, robot.Id, activeTeam))
        {
            return;
        }
        var amount = _amount;
        var robotId = robot.Id;
        var cost = TerminalCommands.GetPurchaseCost(amount, Caliber);
        var suffix = Store.State.IsLiveMode ? "确认后将发送 MQTT 补弹指令。" : "确认后将发送补弹指令。";
        AskConfirmation(
            $"向 {robot.Id}号 {robot.Title} 补给 {amount} 发 {Caliber} mm 弹丸？\n消耗 {cost} 金币，当前余额 {Store.State.Credits}。{suffix}",
            () => ExecutePurchase(amount, robotId, activeTeam),
            confirmText: "确认兑换");
    }

    private void ExecutePurchase(int amount, int robotId, TeamSide team)
    {
        if (!Validate(amount, robotId, team))
        {
            return;
        }
        if (RunCommand(c => c.PurchaseAmmo(amount, Caliber)))
        {
            _amount = 0;
        }
        RefreshIfReady();
    }
}
