using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace RmClient.CameraCalibration;

public readonly record struct GrayFrame(byte[] Pixels, int Width, int Height, int Stride, long Sequence);
public sealed record CalibrationProgress(int Accepted, string Message, CalibrationResult? Result = null);

// A session is driven serially by its input adapter. All coordinates are source-image pixels.
public sealed class CalibrationSession
{
    public const int MinimumViews = 12;
    private readonly CircleBoard board;
    private readonly List<View> views = new();
    private Size size;
    private CalibrationResult? result;
    private sealed record View(long Sequence, Point2f[] Centers, double X, double Y, double Scale, double TiltX, double TiltY);

    public CalibrationSession(CircleBoard board)
    {
        board.Validate();
        this.board = board;
    }

    public string NextPoseHint => views.Count == 0 ? "请让完整圆阵进入画面。" : CoverageHint() ?? "请改变标定板的位置、距离和倾角。";

    public CalibrationProgress Add(GrayFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < frame.Width || frame.Pixels is null ||
            frame.Pixels.LongLength < (long)(frame.Height - 1) * frame.Stride + frame.Width)
            throw new ArgumentException("灰度帧尺寸、行跨度或缓冲区长度无效。");
        var nextSize = new Size(frame.Width, frame.Height);
        bool reset = size != default && size != nextSize;
        if (reset) { views.Clear(); result = null; }
        size = nextSize;
        CalibrationProgress Status(string text) => new(views.Count, (reset ? "分辨率变化，已重新采样。" : "") + text, result);
        if (result != null) return Status("标定完成。");
        using var image = Mat.FromPixelData(size.Height, size.Width, MatType.CV_8UC1, frame.Pixels, frame.Stride);
        // Small rasterized circles have stepped edges even when the board is sharp.
        using var detector = SimpleBlobDetector.Create(new SimpleBlobDetector.Params { FilterByConvexity = false });
        if (!Cv2.FindCirclesGrid(image, new Size(board.Columns, board.Rows), out Point2f[] points, FindCirclesGridFlags.SymmetricGrid | FindCirclesGridFlags.Clustering, detector))
            return Status("未找到完整圆阵。");
        // Measure sharpness on the board, so background details cannot rescue a blurred pattern.
        var roi = Cv2.BoundingRect(points).Intersect(new Rect(0, 0, image.Cols, image.Rows));
        if (roi.Width <= 0 || roi.Height <= 0) return Status("圆阵超出画面边界。");
        using var region = new Mat(image, roi);
        using var edges = new Mat();
        Cv2.Laplacian(region, edges, MatType.CV_32F);
        Cv2.MeanStdDev(edges, out _, out Scalar contrast);
        if (contrast.Val0 < 5) return Status("圆点边缘模糊，请稳定标定板。");

        var tl = points[0]; var tr = points[board.Columns - 1];
        var bl = points[^board.Columns]; var br = points[^1];
        double top = tl.DistanceTo(tr), bottom = bl.DistanceTo(br), left = tl.DistanceTo(bl), right = tr.DistanceTo(br);
        if (left + right <= 0 || top + bottom <= 0) return Status("圆阵几何退化，请重新对准。");
        var view = new View(frame.Sequence, points, points.Average(p => (double)p.X) / size.Width,
            points.Average(p => (double)p.Y) / size.Height, Math.Sqrt((top + bottom) * (left + right) / (4 * size.Width * (double)size.Height)),
            (left - right) / (left + right), (top - bottom) / (top + bottom));
        if (views.Any(v => Math.Abs(v.X - view.X) < .06 && Math.Abs(v.Y - view.Y) < .06 && Math.Abs(v.Scale - view.Scale) < .05 &&
            Math.Abs(v.TiltX - view.TiltX) < .035 && Math.Abs(v.TiltY - view.TiltY) < .035)) return Status("姿态重复。" + NextPoseHint);
        views.Add(view);
        if (views.Count < MinimumViews) return Status("已采样，请变换位置和倾角。");
        string? missing = CoverageHint();
        if (missing != null)
        {
            if (views.Count >= 80) throw new InvalidOperationException("采样上限已到，请重新开始。" + missing);
            return Status(missing);
        }
        var solved = Solve();
        solved.Validate();
        result = solved;
        return Status("标定完成。");
    }

    private string? CoverageHint()
    {
        if (views.Min(v => v.X) > .4 || views.Max(v => v.X) < .6 || views.Min(v => v.Y) > .4 || views.Max(v => v.Y) < .6)
            return "请把标定板移向画面的左、右、上、下区域。";
        if (views.Max(v => v.TiltX) - views.Min(v => v.TiltX) < .07 ||
            views.Max(v => v.TiltY) - views.Min(v => v.TiltY) < .07)
            return "请分别绕水平轴和竖直轴倾斜标定板。";
        return null;
    }

    private CalibrationResult Solve()
    {
        var model = (from row in Enumerable.Range(0, board.Rows) from col in Enumerable.Range(0, board.Columns)
                     select new Point3f((float)(col * board.SpacingMm), (float)(row * board.SpacingMm), 0)).ToArray();
        double[,] camera = new double[3, 3];
        double[] distortion = new double[5];
        double rms = Cv2.CalibrateCamera(Enumerable.Repeat(model, views.Count), views.Select(v => v.Centers), size,
            camera, distortion, out Vec3d[] rotations, out Vec3d[] translations, CalibrationFlags.FixK3);
        var errors = new ViewError[views.Count];
        for (int i = 0; i < views.Count; ++i)
        {
            var r = rotations[i]; var t = translations[i];
            Cv2.ProjectPoints(model, new[] { r.Item0, r.Item1, r.Item2 }, new[] { t.Item0, t.Item1, t.Item2 },
                camera, distortion, out Point2f[] projected, out _);
            double mse = projected.Zip(views[i].Centers, (a, b) => Math.Pow(a.DistanceTo(b), 2)).Average();
            errors[i] = new ViewError(views[i].Sequence, Math.Sqrt(mse));
        }
        return new CalibrationResult(1, board, size.Width, size.Height, camera.Cast<double>().ToArray(),
            CalibrationResult.ModelName, distortion, rms, errors);
    }
}
