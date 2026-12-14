using System;
using System.IO;
using Xunit;

namespace RmClient.CameraCalibration.Tests;

public sealed class CalibrationSessionTests
{
    private static GrayFrame RenderBoard(int width, int height, int left, int top, long sequence)
    {
        int stride = width + 13;
        byte[] pixels = new byte[height * stride];
        Array.Fill(pixels, (byte)238);
        for (int row = 0; row < 5; row++)
        for (int col = 0; col < 7; col++)
        for (int y = -6; y <= 6; y++)
        for (int x = -6; x <= 6; x++)
        {
            if (x*x + y*y <= 36) pixels[(top + row*22 + y) * stride + left + col*22 + x] = 12;
        }
        return new(pixels, width, height, stride, sequence);
    }

    [Fact]
    public void SourceStrideIsRespectedAndResolutionChangeDropsPreviousViews()
    {
        var session = new CalibrationSession(new(7, 5, 20));
        var first = RenderBoard(360, 240, 40, 40, 1);
        Assert.Equal(1, session.Add(first).Accepted);
        Assert.Equal(1, session.Add(first with { Sequence = 2 }).Accepted);
        Assert.Equal(2, session.Add(RenderBoard(360, 240, 90, 70, 3)).Accepted);
        var resized = session.Add(RenderBoard(480, 320, 90, 70, 4));
        Assert.Equal(1, resized.Accepted);
        Assert.Contains("分辨率变化", resized.Message);
        Assert.Null(resized.Result);
    }

    [Fact]
    public void TranslationsOfAFrontalBoardCannotTriggerCalibration()
    {
        var session = new CalibrationSession(new(7, 5, 20));
        int sequence = 0;
        CalibrationProgress? last = null;
        foreach (int x in new[] { 35, 155, 275, 395 })
        foreach (int y in new[] { 35, 145, 255 })
            last = session.Add(RenderBoard(640, 400, x, y, sequence++));
        Assert.Equal(12, last!.Accepted);
        Assert.Null(last.Result);
        Assert.Contains("倾斜", last.Message);
    }

    [Fact]
    public void EmptySceneKeepsWaitingForTheBoard()
    {
        var session = new CalibrationSession(new(7, 5, 20));
        var progress = session.Add(new(new byte[320 * 240], 320, 240, 320, 1));
        Assert.Equal(0, progress.Accepted);
        Assert.Contains("未找到完整圆阵", progress.Message);
        Assert.Null(progress.Result);
    }

    [Fact]
    public void InvalidInputsAreRejectedBeforeDetection()
    {
        Assert.Throws<ArgumentException>(() => new CalibrationSession(new(7, 5, 0)));
        var session = new CalibrationSession(new(7, 5, 20));
        Assert.Throws<ArgumentException>(() => session.Add(new(new byte[12], 8, 8, 8, 1)));
    }

    [Fact]
    public void WrongJsonVersionCannotReplaceSavedCalibration()
    {
        var result = new CalibrationResult(1, new(7, 5, 20), 640, 480,
            new double[] { 500, 0, 320, 0, 500, 240, 0, 0, 1 }, "pinhole-brown-k1-k2-p1-p2-k3",
            new double[5], .1, new[] { new ViewError(2, .1) });
        string file = Path.GetTempFileName();
        try
        {
            result.Save(file);
            Assert.Throws<InvalidDataException>(() => (result with { Version = 2 }).Save(file));
            Assert.Equal(result.CameraMatrix, CalibrationResult.Load(file).CameraMatrix);
            File.WriteAllText(file, "{}");
            Assert.Throws<InvalidDataException>(() => CalibrationResult.Load(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SyntheticPerspectivePosesSolveAccurateIntrinsics()
    {
        const int width = 640, height = 480;
        const double fx = 580.0, fy = 580.0, cx = 320.0, cy = 240.0;
        var board = new CircleBoard(7, 5, 20.0);
        var session = new CalibrationSession(board);

        // Diverse positions, scales, and pitch/yaw tilts satisfying CalibrationSession coverage.
        var poses = new (double Tx, double Ty, double Tz, double Rx, double Ry, double Rz)[]
        {
            (-110, -70, 360,  0.35,  0.30,  0.05),
            (  30, -75, 340,  0.30, -0.35, -0.05),
            (-115,  25, 380, -0.32,  0.28,  0.08),
            (  35,  30, 350, -0.35, -0.30, -0.06),
            ( -45, -25, 290,  0.25,  0.10,  0.03),
            ( -40, -20, 480, -0.22, -0.15, -0.04),
            (-100, -15, 330,  0.10,  0.38,  0.02),
            (  25, -20, 330, -0.10, -0.38, -0.02),
            ( -45, -65, 320,  0.38, -0.08,  0.04),
            ( -45,  20, 320, -0.38,  0.08, -0.04),
            ( -90, -55, 440,  0.28,  0.25, -0.05),
            (  15,  15, 430, -0.28, -0.25,  0.05),
            ( -50, -30, 310,  0.05,  0.32,  0.06),
            ( -35, -25, 460, -0.30,  0.20, -0.03),
        };

        CalibrationProgress? last = null;
        for (int i = 0; i < poses.Length; i++)
        {
            var p = poses[i];
            var frame = RenderProjectedBoard(width, height, board, fx, fy, cx, cy, p.Tx, p.Ty, p.Tz, p.Rx, p.Ry, p.Rz, i + 1);
            last = session.Add(frame);
            if (last.Result is not null) break;
        }

        Assert.NotNull(last?.Result);
        Assert.InRange(last!.Result!.CameraMatrix[0], fx * 0.92, fx * 1.08);
        Assert.InRange(last.Result.CameraMatrix[4], fy * 0.92, fy * 1.08);
        Assert.InRange(last.Result.RmsPx, 0.0, 1.5);
    }

    private static GrayFrame RenderProjectedBoard(
        int width, int height, CircleBoard board,
        double fx, double fy, double cx, double cy,
        double tx, double ty, double tz, double rx, double ry, double rz, long seq)
    {
        byte[] pixels = new byte[width * height];
        Array.Fill(pixels, (byte)238);
        double cxr = Math.Cos(rx), sxr = Math.Sin(rx);
        double cyr = Math.Cos(ry), syr = Math.Sin(ry);
        double czr = Math.Cos(rz), szr = Math.Sin(rz);

        for (int r = 0; r < board.Rows; r++)
        for (int c = 0; c < board.Columns; c++)
        {
            double ox = c * board.SpacingMm;
            double oy = r * board.SpacingMm;
            // Rz * Ry * Rx applied to (ox, oy, 0)
            double y1 = ox * 0 + oy * cxr;
            double z1 = oy * sxr;
            double x2 = ox * cyr + z1 * syr;
            double z2 = -ox * syr + z1 * cyr;
            double x3 = x2 * czr - y1 * szr + tx;
            double y3 = x2 * szr + y1 * czr + ty;
            double z3 = z2 + tz;
            double u = fx * x3 / z3 + cx;
            double v = fy * y3 / z3 + cy;
            double rad = fx * 5.5 / z3;
            int minX = Math.Max(0, (int)Math.Floor(u - rad - 1));
            int maxX = Math.Min(width - 1, (int)Math.Ceiling(u + rad + 1));
            int minY = Math.Max(0, (int)Math.Floor(v - rad - 1));
            int maxY = Math.Min(height - 1, (int)Math.Ceiling(v + rad + 1));
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                double d = Math.Sqrt((x - u) * (x - u) + (y - v) * (y - v));
                if (d <= rad - 0.5) pixels[y * width + x] = 16;
                else if (d < rad + 0.5) pixels[y * width + x] = (byte)(16 + (d - (rad - 0.5)) * 222);
            }
        }
        return new(pixels, width, height, width, seq);
    }
}
