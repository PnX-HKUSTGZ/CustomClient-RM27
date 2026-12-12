using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using OpenCvSharp;

namespace RmClient.CameraCalibration;

public static class OfflineVideo
{
    public static CalibrationResult Run(string path, CircleBoard board, CancellationToken cancellation, Action<CalibrationProgress>? progress = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到标定视频。", path);
        using var video = new VideoCapture(path);
        if (!video.IsOpened()) throw new InvalidDataException("无法打开视频或加载对应解码器。");
        var session = new CalibrationSession(board);
        using var bgr = new Mat();
        using var gray = new Mat();
        byte[] pixels = Array.Empty<byte>();
        var last = new CalibrationProgress(0, "没有可解码的帧。");
        for (long sequence = 0; ; sequence++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!video.Read(bgr) || bgr.Empty()) break;
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            int length = checked(gray.Rows * gray.Cols);
            if (pixels.Length != length) pixels = new byte[length];
            Marshal.Copy(gray.Data, pixels, 0, length);
            last = session.Add(new(pixels, gray.Cols, gray.Rows, gray.Cols, sequence));
            progress?.Invoke(last);
            if (last.Result != null) return last.Result;
        }
        throw new InvalidDataException($"视频结束，已接受 {last.Accepted} 个姿态（至少 {CalibrationSession.MinimumViews} 个）。{session.NextPoseHint}");
    }
}
