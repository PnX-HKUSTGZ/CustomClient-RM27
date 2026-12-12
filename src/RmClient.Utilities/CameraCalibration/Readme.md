# RmClient.Utilities/CameraCalibration

使用 C# 实现的完成相机标定的包

功能为：

* 使用标准圆型标定板，完成标定，标定时输入标定板参数
  ![](./images/calibration-plate.png)
* 支持在线标定和离线标定
  * 在线标定指的是在图传开启过程中，启动标定程序，程序自己读取画面，选择标定帧，自动完成标定
  * 离线标定指的是输入一段视频完成标定。

首先需要使用 Godot 无关的C# 完成标定 Core 的实现。

然后调用 rm_video 写一个example 的Godot工程，展示如何实现在线和离线标定以及储存标定数据。

## 使用

从仓库根目录构建带灰度采样接口的原生扩展和示例。示例从本机原生构建目录复制扩展。

```powershell
.\tools\build-native.ps1
dotnet build src/RmClient.Utilities/CameraCalibration/Example/CameraCalibration.Example.csproj
```

用 Godot 4.7.2 .NET 打开 [Example/project.godot](Example/project.godot) 后运行主场景。在界面填写实物圆点列数、行数和相邻圆心距（毫米）。预填的 7 × 5、20 mm 对应下方虚拟场景。

- 在线时先启动图传预览，再点击“在线标定”。标定使用同一会话解码后的可见区域。取消后预览继续；码流或资源代际变化时重新采样。
- 离线时点击“打开标定视频”。两种模式都需要完整、清晰的圆阵，至少 12 个姿态，覆盖画面左、右、上、下区域，并分别绕两个轴倾斜。
- 完成后点击“保存结果”，也可以用“加载结果”检查已保存的 JSON。版本 1 记录源图像宽高、板规格、按行展开的 3 × 3 内参矩阵、畸变系数（k1、k2、p1、p2、k3）和整体及逐帧 RMS（像素）。当前针孔模型求解时固定 k3 为零。

## 在 C# 中接入

[CalibrationSession](Core/CalibrationSession.cs) 接受带帧编号、宽高和字节行跨度的 8 位灰度帧。一个采样会话由单一调用方顺序驱动。每次 `Add` 返回已接受的姿态数、下一步提示和可选结果。会话仅保留圆心坐标和姿态信息，调用返回后可以复用像素缓冲区。文件输入可直接调用 [OfflineVideo.Run](Video/OfflineVideo.cs)。

Godot 通过 `RmVideoSession.request_gray_sample()` 请求下一帧，在主线程轮询 `take_gray_sample()`。返回空字典表示尚无结果；成功时包含 `pixels`、`width`、`height`、`stride`、`sequence`、`stream_generation` 和 `resource_generation`，转换失败时返回 `error`。每次请求最多交付一个样本。`cancel_gray_sample()` 会丢弃待处理结果。

## 虚拟场景验证

`dotnet test RmClient.sln` 包含空画面、静止与正视平移、带行填充的灰度帧、尺寸切换和 JSON 格式检查。构建示例后，使用装有 NumPy 和 Pillow 的 Python 3.10+、带 libx265 的 FFmpeg 和本机图形显示运行端到端验证。

```powershell
python src/RmClient.Utilities/CameraCalibration/Verification/verify_virtual.py --godot $env:GODOT_PATH
```

`GODOT_PATH` 指向 Godot .NET 可执行文件，Windows 使用 `_console.exe`。脚本生成带已知针孔内参和畸变的 960 × 640 圆阵视频，检查两次离线结果一致、静止视频被拒绝、UDP 预览在取消和调整窗口后继续，以及源分辨率从 720 × 480 切换后重新采样。两份结果都在四个独立姿态上按已知外参直接重投影，不重新拟合姿态。该虚拟场景的通过条件为留出 RMS < 1.5 px、焦距最大相对误差 < 1%、主点各轴误差 < 2 px、训练 RMS < 0.5 px。视频、JSON、日志和误差报告写入 `build/verification/camera-calibration/`。
