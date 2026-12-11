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
}
