using Godot;
using RmClient.CameraCalibration;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace RmClient.CameraCalibration.Example;

public partial class Main : MarginContainer
{
    private Label status = null!;
    private SpinBox columns = null!, rows = null!, spacing = null!, port = null!;
    private Button preview = null!, online = null!, offline = null!, cancel = null!, save = null!, load = null!;
    private Control surface = null!;
    private GodotObject native = null!;
    private bool playing, onlineActive;
    protected bool Busy => cancellation != null;
    protected int Accepted { get; private set; }
    protected CalibrationResult? Result => result;
    protected Godot.Collections.Dictionary VideoState()
    {
        using var snapshot = native.Call("snapshot", false);
        return snapshot.AsGodotDictionary();
    }
    private (long Stream, long Resource) generation, jobGeneration;
    private CircleBoard board = null!;
    private CalibrationSession? session;
    private CancellationTokenSource? cancellation;
    private Task<CalibrationProgress>? work;
    private CalibrationProgress? pending;
    private CalibrationResult? result;
    private double sampleDelay;

    public override void _Ready()
    {
        var layout = new VBoxContainer();
        AddChild(layout);
        status = new Label { Text = "打开标定视频，或启动图传预览。" };
        var settings = new HFlowContainer(); layout.AddChild(settings);
        columns = Number(settings, "圆点列数", 7, 2, 100, 1);
        rows = Number(settings, "行数", 5, 2, 100, 1);
        spacing = Number(settings, "圆心距 (mm)", 20, .01, 1000, .01);
        port = Number(settings, "UDP 端口", 3334, 1, 65535, 1);
        var actions = new HFlowContainer(); layout.AddChild(actions);
        preview = ActionButton(actions, "启动图传预览", StartPreview);
        online = ActionButton(actions, "在线标定", StartOnline);
        offline = ActionButton(actions, "打开标定视频", () => ChooseFile(FileDialog.FileModeEnum.OpenFile, false, StartOffline));
        cancel = ActionButton(actions, "取消标定", Cancel);
        save = ActionButton(actions, "保存结果", () => ChooseFile(FileDialog.FileModeEnum.SaveFile, true, p => { result!.Save(p); status.Text = "已保存 " + p; }));
        load = ActionButton(actions, "加载结果", () => ChooseFile(FileDialog.FileModeEnum.OpenFile, true, p => ShowResult(CalibrationResult.Load(p))));
        layout.AddChild(status);
        status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        if (!ClassDB.ClassExists("RmVideoSession"))
        {
            foreach (var button in new[] { preview, online, offline, cancel, save, load }) button.Disabled = true;
            Fail("rm_video 扩展加载失败，请重新构建示例。");
            return;
        }
        using var nativeInstance = ClassDB.Instantiate("RmVideoSession");
        using var surfaceInstance = ClassDB.Instantiate("RmVideoSurface");
        native = nativeInstance.AsGodotObject();
        surface = (Control)surfaceInstance.AsGodotObject();
        surface.SizeFlagsVertical = SizeFlags.ExpandFill; layout.AddChild(surface);
        layout.MoveChild(status, -1);
        Refresh(); preview.GrabFocus();
    }

    private static SpinBox Number(Container container, string label, double value, double min, double max, double step)
    {
        var pair = new HBoxContainer();
        container.AddChild(pair);
        pair.AddChild(new Label { Text = label });
        var input = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = value };
        pair.AddChild(input);
        return input;
    }

    private Button ActionButton(Container container, string label, Action action)
    {
        var button = new Button { Text = label }; container.AddChild(button);
        button.Pressed += () => { try { action(); } catch (Exception error) { Fail(error.Message); } };
        return button;
    }

    private void ChooseFile(FileDialog.FileModeEnum mode, bool json, Action<string> selected)
    {
        var dialog = new FileDialog { FileMode = mode, Access = FileDialog.AccessEnum.Filesystem,
            Filters = json ? new[] { "*.json ; 标定数据" } : new[] { "*.mp4,*.mkv,*.avi,*.mov,*.hevc ; 视频", "* ; 全部文件" } };
        AddChild(dialog);
        dialog.FileSelected += p => { try { selected(p); } catch (Exception error) { Fail(error.Message); } finally { dialog.QueueFree(); } };
        dialog.Canceled += dialog.QueueFree;
        if (mode == FileDialog.FileModeEnum.SaveFile) dialog.CurrentFile = "camera-calibration.json";
        dialog.PopupCenteredRatio(.8f);
    }

    protected void SetPort(int value) => port.Value = value;

    protected void StartPreview()
    {
        using var config = new Godot.Collections.Dictionary { ["port"] = (int)port.Value, ["transfer"] = "yuv" };
        if (!native.Call("start", config).AsBool())
        {
            using var state = VideoState();
            throw new InvalidOperationException(state["error"].AsString());
        }
        surface.Call("set_session", native); playing = true; status.Text = "等待图传画面。"; Refresh();
    }

    private CircleBoard BoardOptions() => new((int)columns.Value, (int)rows.Value, spacing.Value);

    private void Begin(CircleBoard selected)
    {
        board = selected;
        cancellation = new(); result = null; pending = null; Accepted = 0;
    }
    protected void StartOnline()
    {
        var selected = BoardOptions();
        session = new(selected);
        Begin(selected); generation = default; onlineActive = true;
        status.Text = "等待完整圆阵。"; Refresh();
    }
    protected void StartOffline(string path)
    {
        Begin(BoardOptions()); var token = cancellation!.Token;
        work = Task.Run(() => { var solved = OfflineVideo.Run(path, board, token, p => Volatile.Write(ref pending, p));
            return new CalibrationProgress(solved.Views.Length, "标定完成。", solved); }, token);
        status.Text = "读取标定视频…"; Refresh();
    }
    protected void Cancel()
    {
        cancellation?.Cancel(); onlineActive = false; native.Call("cancel_gray_sample");
        status.Text = "已取消标定。";
        if (work == null) Finish();
    }
    private void Finish()
    {
        if (onlineActive) native.Call("cancel_gray_sample");
        onlineActive = false; work = null; session = null; pending = null;
        cancellation?.Dispose(); cancellation = null; Refresh();
    }
    private void Refresh()
    {
        bool busy = cancellation != null;
        preview.Disabled = playing || busy; online.Disabled = !playing || busy; offline.Disabled = busy;
        cancel.Disabled = !busy; save.Disabled = busy || result == null; load.Disabled = busy;
        columns.Editable = rows.Editable = spacing.Editable = !busy; port.Editable = !playing;
    }

    public override void _Process(double delta)
    {
        if (native == null) return;
        try
        {
            if (playing) PollPreview();
            if (cancellation == null) return;
            if (Interlocked.Exchange(ref pending, null) is { } update && !cancellation.IsCancellationRequested) ShowProgress(update);
            if (work != null)
            {
                if (!work.IsCompleted) return;
                var completed = work.GetAwaiter().GetResult(); work = null;
                if (cancellation.IsCancellationRequested) { Finish(); return; }
                if (onlineActive && jobGeneration != generation) return;
                ShowProgress(completed);
                if (completed.Result != null) { ShowResult(completed.Result); Finish(); return; }
            }
            if (!onlineActive) return;
            SampleOnline(delta);
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true) { Finish(); }
        catch (Exception error) { Finish(); Fail(error.Message); }
    }
    private void PollPreview()
    {
        using var state = VideoState();
        if (state["state"].AsString() == "Faulted")
        {
            playing = false; surface.Call("clear"); native.Call("stop");
            if (onlineActive) Cancel();
            Refresh(); Fail(state["error"].AsString()); return;
        }
        if (onlineActive)
        {
            var current = (state["accepted_stream"].AsInt64(), state["accepted_resource"].AsInt64());
            if (generation != current)
            {
                generation = current;
                session = new(board);
                Accepted = 0;
                status.Text = "等待当前码流的标定样本。";
            }
        }
    }

    private void SampleOnline(double delta)
    {
        sampleDelay -= delta;
        if (sampleDelay > 0) return;
        using var response = native.Call("take_gray_sample");
        using var sample = response.AsGodotDictionary();
        if (sample.Count == 0) { native.Call("request_gray_sample"); return; }
        if (sample.ContainsKey("error")) throw new InvalidOperationException(sample["error"].AsString());
        jobGeneration = (sample["stream_generation"].AsInt64(), sample["resource_generation"].AsInt64());
        if (jobGeneration != generation) return;
        var frame = new GrayFrame(sample["pixels"].AsByteArray(), sample["width"].AsInt32(),
            sample["height"].AsInt32(), sample["stride"].AsInt32(), sample["sequence"].AsInt64());
        var active = session!;
        work = Task.Run(() => active.Add(frame));
        sampleDelay = .08;
    }

    private void ShowProgress(CalibrationProgress progress)
    {
        Accepted = progress.Accepted;
        status.Text = $"已采样 {progress.Accepted} 个姿态。{progress.Message}";
    }
    private void ShowResult(CalibrationResult value)
    {
        result = value; var k = value.CameraMatrix;
        status.Text = $"{value.Width} × {value.Height}　{value.Views.Length} 个姿态　RMS {value.RmsPx:F3} px　fx {k[0]:F1}　fy {k[4]:F1}　cx {k[2]:F1}　cy {k[5]:F1}";
        Refresh();
    }
    protected virtual void Fail(string message) => status.Text = message;
    public override void _ExitTree()
    {
        cancellation?.Cancel();
        if (work != null)
        {
            try { work.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (Exception error) { GD.PrintErr(error.Message); }
        }
        cancellation?.Dispose();
        if (native != null) { surface.Call("clear"); native.Call("stop"); native.Dispose(); }
    }
}
