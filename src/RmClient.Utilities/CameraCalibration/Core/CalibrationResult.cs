using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RmClient.CameraCalibration;

public sealed record CircleBoard(int Columns, int Rows, double SpacingMm)
{
    internal void Validate()
    {
        if (Columns < 2 || Rows < 2 || (long)Columns * Rows > 4096 || !double.IsFinite(SpacingMm) || SpacingMm <= 0)
            throw new ArgumentException("圆阵至少需要 2 行 2 列，最多 4096 个圆点，圆心距须为正数（毫米）。");
    }
}

public sealed record ViewError(long Sequence, double RmsPx);

// Row-major K. Brown-Conrady coefficients are k1, k2, p1, p2, k3.
public sealed record CalibrationResult(int Version, CircleBoard Board, int Width, int Height,
    double[] CameraMatrix, string Model, double[] Distortion, double RmsPx, ViewError[] Views)
{
    internal const string ModelName = "pinhole-brown-k1-k2-p1-p2-k3";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Save(string path)
    {
        Validate();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static CalibrationResult Load(string path)
    {
        var result = JsonSerializer.Deserialize<CalibrationResult>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("标定文件为空。");
        result.Validate();
        return result;
    }

    internal void Validate()
    {
        if (Version != 1 || Model != ModelName || Board is null || Width <= 0 || Height <= 0 ||
            CameraMatrix is not { Length: 9 } || !CameraMatrix.All(double.IsFinite) || CameraMatrix[0] <= 0 || CameraMatrix[4] <= 0 ||
            CameraMatrix[1] != 0 || CameraMatrix[3] != 0 || CameraMatrix[6] != 0 || CameraMatrix[7] != 0 || CameraMatrix[8] != 1 ||
            Distortion is not { Length: 5 } || !Distortion.All(double.IsFinite) || !double.IsFinite(RmsPx) || RmsPx < 0 ||
            Views is not { Length: > 0 } || Views.Any(v => v is null || !double.IsFinite(v.RmsPx) || v.RmsPx < 0))
            throw new InvalidDataException("标定格式、相机内参或误差数据无效。");
        Board.Validate();
    }
}
