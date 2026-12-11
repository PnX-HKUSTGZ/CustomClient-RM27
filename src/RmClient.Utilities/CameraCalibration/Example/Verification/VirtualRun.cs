using Godot;
using System;
using System.Linq;

namespace RmClient.CameraCalibration.Example;

// Drives the same controls as the interactive scene using a loopback stream or local file.
public partial class VirtualRun : Main
{
    private string output = "";
    private enum Stage { File, Preview, FirstSample, Cancelled, Calibrating, Finished }
    private Stage stage;
    private long shownAtCancel;
    private bool collectedBeforeResize, observedReset;

    public override void _Ready()
    {
        base._Ready();
        if (stage == Stage.Finished) return;
        var args = OS.GetCmdlineUserArgs();
        string? Option(string key) => args.FirstOrDefault(s => s.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
        try
        {
            output = Option("--output") ?? throw new ArgumentException("Missing --output");
            if (Option("--video") is string path) StartOffline(path);
            else
            {
                SetPort(int.Parse(Option("--port") ?? "3334"));
                StartPreview(); stage = Stage.Preview;
                GD.Print("Receiver ready");
            }
        }
        catch (Exception error) { Fail(error.Message); }
    }

    public override void _Process(double delta)
    {
        if (stage == Stage.Finished) return;
        base._Process(delta);
        if (stage == Stage.Finished) return;
        try
        {
            using var state = VideoState();
            long shown = state["shown_total"].AsInt64();
            if (stage == Stage.Calibrating)
            {
                int width = state["width"].AsInt32();
                if (width == 720 && Accepted >= 2) collectedBeforeResize = true;
                if (collectedBeforeResize && width == 960 && Accepted == 0) observedReset = true;
            }
            if (Result is { } value)
            {
                if (stage == Stage.Calibrating && !observedReset)
                    throw new InvalidOperationException("Did not observe the sample set reset on source resolution change");
                value.Save(output);
                var saved = CalibrationResult.Load(output);
                if (!value.CameraMatrix.SequenceEqual(saved.CameraMatrix) || !value.Distortion.SequenceEqual(saved.Distortion) ||
                    !value.Views.SequenceEqual(saved.Views) || value.RmsPx != saved.RmsPx || value.Board != saved.Board)
                    throw new InvalidOperationException("Saved calibration differs on reload");
                GD.Print($"Calibration saved and loaded: {saved.Width}x{saved.Height} RMS={saved.RmsPx:F4} shown={shown}");
                stage = Stage.Finished; GetTree().Quit();
            }
            else if (stage == Stage.Preview && shown > 2)
            {
                StartOnline(); stage = Stage.FirstSample;
            }
            else if (stage == Stage.FirstSample && Accepted >= 2)
            {
                Cancel(); shownAtCancel = shown; stage = Stage.Cancelled;
                GetWindow().Size = new Vector2I(820, 520);
            }
            else if (stage == Stage.Cancelled && !Busy && shown > shownAtCancel + 2)
            {
                GD.Print("Preview continued after cancellation and window resize");
                StartOnline(); stage = Stage.Calibrating;
            }
        }
        catch (Exception error) { Fail(error.Message); }
    }

    protected override void Fail(string message)
    {
        GD.PrintErr(message); stage = Stage.Finished; GetTree().Quit(1);
    }
}
