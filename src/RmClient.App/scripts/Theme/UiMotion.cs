using System;
using System.Collections.Generic;
using Godot;

namespace RmClient.App.Theme;

/// <summary>
/// Lightweight combat-first UI micro-feedback: zero entry delay, single short tween per channel,
/// immediate cancellation on rapid input, and automatic opt-out in headless or --no-ui-motion mode.
/// </summary>
public static class UiMotion
{
    public const float ValueTime = 0.06f;
    public const float FeedbackTime = 0.06f;
    private const string FeedbackMeta = "_ui_motion_button";

    private static readonly Dictionary<ulong, Dictionary<string, WeakReference<Tween>>> ActiveTweens = new();
    private static readonly HashSet<ulong> TrackedExitTargets = new();
    private static bool? _enabledCache;

    public static bool IsEnabled()
    {
        if (_enabledCache.HasValue)
        {
            return _enabledCache.Value;
        }
        var enabled = !Engine.IsEditorHint() && DisplayServer.GetName() != "headless";
        if (enabled)
        {
            foreach (var arg in OS.GetCmdlineUserArgs())
            {
                if (arg == "--no-ui-motion")
                {
                    enabled = false;
                    break;
                }
            }
        }
        _enabledCache = enabled;
        return enabled;
    }

    public static Tween? Animate(Node target, NodePath property, Variant value, float duration = ValueTime, string channel = "value")
    {
        Cancel(target, channel);
        if (!IsEnabled() || !target.IsInsideTree() || target.GetIndexed(property).Equals(value))
        {
            target.SetIndexed(property, value);
            return null;
        }

        var tween = target.CreateTween();
        tween.SetIgnoreTimeScale(true);
        tween.SetTrans(Tween.TransitionType.Quad).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(target, property, value, duration);

        var targetId = target.GetInstanceId();
        if (!ActiveTweens.TryGetValue(targetId, out var channels))
        {
            channels = new Dictionary<string, WeakReference<Tween>>(StringComparer.Ordinal);
            ActiveTweens[targetId] = channels;
        }
        TrackTargetExit(target, targetId);
        var tweenRef = new WeakReference<Tween>(tween);
        channels[channel] = tweenRef;

        tween.Finished += () => ReleaseChannel(targetId, tweenRef, channel);
        return tween;
    }

    public static void Cancel(Node target, string channel)
    {
        var targetId = target.GetInstanceId();
        if (!ActiveTweens.TryGetValue(targetId, out var channels))
        {
            return;
        }
        if (channels.TryGetValue(channel, out var tweenRef)
            && tweenRef.TryGetTarget(out var tween)
            && GodotObject.IsInstanceValid(tween)
            && tween.IsValid())
        {
            tween.Kill();
        }
        channels.Remove(channel);
        if (channels.Count == 0)
        {
            ActiveTweens.Remove(targetId);
        }
    }

    public static int ActiveCount(Node target)
    {
        var targetId = target.GetInstanceId();
        if (!ActiveTweens.TryGetValue(targetId, out var channels))
        {
            return 0;
        }
        var count = 0;
        foreach (var entry in channels.Values)
        {
            if (entry.TryGetTarget(out var tween)
                && GodotObject.IsInstanceValid(tween)
                && tween.IsValid()
                && tween.IsRunning())
            {
                count++;
            }
        }
        return count;
    }

    public static void Present(Control control)
    {
        var mod = control.Modulate;
        mod.A = 1f;
        control.Modulate = mod;
        control.Show();
    }

    public static void Dismiss(Control control)
    {
        control.Hide();
        var mod = control.Modulate;
        mod.A = 1f;
        control.Modulate = mod;
    }

    public static void Pulse(Control control)
    {
        if (!IsEnabled() || !control.IsVisibleInTree())
        {
            return;
        }
        control.SelfModulate = new Color(1.10f, 1.10f, 1.10f, 1.0f);
        Animate(control, new NodePath("self_modulate"), Variant.From(Colors.White), FeedbackTime, "feedback");
    }

    public static void AttachButtons(Node root)
    {
        if (!IsEnabled())
        {
            return;
        }
        if (root is BaseButton baseButton
            && !baseButton.HasMeta(FeedbackMeta)
            && !(baseButton is Button btn && btn.Flat))
        {
            var feedback = new ButtonFeedback { Name = "MotionFeedback", TargetButton = baseButton };
            baseButton.SetMeta(FeedbackMeta, true);
            baseButton.AddChild(feedback);
        }

        foreach (var child in root.GetChildren())
        {
            if (child is not ButtonFeedback)
            {
                AttachButtons(child);
            }
        }
    }

    private static void TrackTargetExit(Node target, ulong targetId)
    {
        if (!TrackedExitTargets.Add(targetId))
        {
            return;
        }
        Action? onExit = null;
        onExit = () =>
        {
            TrackedExitTargets.Remove(targetId);
            ClearTarget(targetId);
            if (GodotObject.IsInstanceValid(target) && onExit is not null)
            {
                target.TreeExiting -= onExit;
            }
        };
        target.TreeExiting += onExit;
    }

    private static void ClearTarget(ulong targetId)
    {
        if (!ActiveTweens.Remove(targetId, out var channels))
        {
            return;
        }
        foreach (var tweenRef in channels.Values)
        {
            if (tweenRef.TryGetTarget(out var tween)
                && GodotObject.IsInstanceValid(tween)
                && tween.IsValid())
            {
                tween.Kill();
            }
        }
    }

    private static void ReleaseChannel(ulong targetId, WeakReference<Tween> tweenRef, string channel)
    {
        if (!ActiveTweens.TryGetValue(targetId, out var channels))
        {
            return;
        }
        if (channels.TryGetValue(channel, out var current) && ReferenceEquals(current, tweenRef))
        {
            channels.Remove(channel);
        }
        if (channels.Count == 0)
        {
            ActiveTweens.Remove(targetId);
        }
    }
}
