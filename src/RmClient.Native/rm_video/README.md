# rm_video 图传架构与接入指南

`rm_video` 是 RM27 客户端的 Godot 原生图传扩展。它通过 IPv4 UDP 接收分片的 Annex-B HEVC 码流，用 FFmpeg 解码，再将画面等比绘制到 Godot 的 `Control` 上。`RmVideoSession` 负责一条流的接收与解码，`RmVideoSurface` 负责取帧与显示。图传有独立的监听地址和端口，可以脱离 MQTT 单独调试。

## 在 Godot 中接入

**现有客户端**通过 `VideoLink` 接入。`AppRoot` 创建 `VideoLink` 节点，将 `CreateSurface()` 返回的控件挂到视频区域，并通过 `Start(VideoStreamConfig)` 和 `Stop()` 控制接收。需要在 HUD 展示状态时可读取 `CurrentStatus` 或订阅 `StatusChanged`。`VideoLink` 每 250 ms 轮询原生状态，并负责 HEVC 参数缓存和异步停止。见 [VideoLink.cs](../../RmClient.App/scripts/Video/VideoLink.cs) 和 [AppRoot.cs](../../RmClient.App/scripts/Bootstrap/AppRoot.cs)。

**独立 Godot 工程**可以直接使用预编译库。把仓库的 addon 复制到目标工程的 `res://addons/rm_video/`，保留 `rm_video.gdextension` 和 `bin/` 的相对位置，然后用编辑器导入工程。仓库使用 Godot 4.7.2 .NET，提供 Windows x86_64 的 `rm_video.dll` 和 Ubuntu 24.04 x86_64 的 `librm_video.so`。Linux 运行依赖包括 `libva2`、`libva-drm2` 和 `libdrm2`。见 [扩展清单](../../RmClient.App/addons/rm_video/rm_video.gdextension) 和 [预编译库运行环境](../../RmClient.App/addons/rm_video/prebuilt.json)。

下面的 C# 片段放在已引入 `using Godot;`、挂在可见 `Control` 节点上的脚本中。示例监听本机回环地址，使用软件解码，适合先验证收包到显示的完整路径。接收外部设备时，将 `bind_address` 改为接收机网卡的 IPv4 或 `0.0.0.0`。

```csharp
private GodotObject _session = null!;
private Control _surface = null!;

public override void _Ready()
{
    if (!ClassDB.ClassExists("RmVideoSession") || !ClassDB.ClassExists("RmVideoSurface"))
    {
        GD.PushError("rm_video 加载失败，请检查 Godot 启动日志和 addon 中的平台库。");
        return;
    }

    _session = ClassDB.Instantiate("RmVideoSession").AsGodotObject();
    _surface = (Control)ClassDB.Instantiate("RmVideoSurface").AsGodotObject();
    AddChild(_surface);
    _surface.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    _surface.Call("set_session", _session);

    using var config = new Godot.Collections.Dictionary
    {
        ["bind_address"] = "127.0.0.1", ["port"] = 3334,
        ["decoder"] = "software", ["transfer"] = "yuv",
    };
    if (!_session.Call("start", config).AsBool())
        GD.PushError(_session.Call("snapshot", false).AsGodotDictionary()["error"].AsString());
}
```

`start()` 返回 `true` 表示 UDP 监听和工作线程已启动。首个可解码画面还需要匹配的参数集和随机访问帧。主线程可用 `snapshot(false)` 查看 `state` 和 `decoded`，用 `_surface.Call("get_metrics", false)` 返回的 `shown_sequence` 确认控件已经接收画面。

**停止与重启。** 在主线程对绑定的控件调用 `clear()`，然后对会话调用 `request_stop()`。`clear()` 会清除当前画面并安排渲染资源回收，控件仍绑定原会话。后续在 `_Process()` 中调用 `poll_stop()`，让引擎继续处理渲染回调。当 `snapshot(false)` 同时报告 `stop_terminal=true` 和 `render_retired=true` 时，可以复用会话调用 `start()`。若 `render_retirement_failed=true`，读取 `render_retirement_error`，重新启动进程后再使用 GPU 桥接。同步方法 `stop()` 会等待接收和媒体工作线程退出，GPU 资源仍由渲染线程回收。

## 接入发送端

发送端将 Annex-B 字节流按组发送。仓库回放器每个访问单元发一组。每个 UDP 数据报由 **8 字节大端包头**和最多 **1392 字节**载荷组成。

| 字节偏移 | 类型 | 字段 | 发送规则 |
| --- | --- | --- | --- |
| 0–1 | `uint16` | `frame_id` | 每组递增，同一组的所有分片使用同一个值，65535 后回到 0 |
| 2–3 | `uint16` | `fragment_index` | 从 0 开始，分片在组内的字节偏移为 `fragment_index × 1392` |
| 4–7 | `uint32` | `frame_bytes` | 本组全部载荷的总字节数，不含包头，每片重复填写 |
| 8 起 | 字节 | HEVC 分片 | 非末片恰好 1392 字节，末片发送剩余字节 |

首次接入或丢包恢复时，解码器等待 HEVC 随机访问帧（如 IDR）和该帧引用的 PPS → SPS → VPS 参数链。发送端周期性发送参数集和随机访问帧，接收端即可在中途加入并恢复出图。若设备只在启动时发送参数集，可在成功解码后调用 `hevc_parameters()` 保存 `parameters`、`source_address` 和 `revision`。下次启动前先用 `validate_hevc_parameters(bytes)` 校验，返回空字符串表示通过。

传入的 `hevc_parameters` 应为仅含规范 Annex-B VPS/SPS/PPS 的 `PackedByteArray`，最大 256 KiB。使用非零 `source_address` 可将接收限定到该发送端。若希望继续接收其他来源，设置 `hevc_parameters_source` 即可仅对匹配 IPv4 的流应用缓存。应用端实现见 [VideoLink.cs](../../RmClient.App/scripts/Video/VideoLink.cs)。

## 启动配置

`start(config)` 接受 Godot `Dictionary`，各键可省略。下表列出原生接口默认值，客户端设置中的 `transfer` 默认为 `auto`。

| 键 | 原生默认值 | 含义 |
| --- | --- | --- |
| `version` | `1` | 配置版本，当前只接受整数 `1` |
| `bind_address`、`port` | `"0.0.0.0"`、`3334` | 本地监听地址和端口。原生接口允许端口 `0`，从 `bound_port` 读取系统分配的端口 |
| `source_address`、`source_port` | `""`、`0` | 可分别限定发送方 IPv4 和端口。会话锁定首个符合过滤条件的有效端点，空闲重启后可重新锁定 |
| `decoder` | `"auto"` | `software`、`cuda`、`d3d11va`（Windows）、`vaapi`（Linux）或 `auto`。自动模式在后端失败时可继续尝试其他候选，最终尝试软件解码 |
| `device` | `"0"` | 后端内的设备序号字符串，或 `capabilities()` 返回的 `devices[].selector`。设备能否解码当前码流在运行时验证 |
| `transfer` | `"yuv"` | `yuv` 在 CPU 准备 YUV420P/NV12 平面，其他支持的布局转 RGBA8。`rgba` 强制 CPU 转换。`gpu` 强制 CUDA/OpenGL。`auto` 在 CUDA 帧上尝试 GPU 桥接，不可用时回退 CPU |
| `max_pixels`、`allow_10bit_to_8bit` | `1920 × 1088`、`false` | 前者限制编码图像的像素数。接收 Main10 SDR 需要显式允许降至 8 位。呈现层支持 SDR，遇到 PQ/HLG 会报错 |
| `diagnostics` | `false` | 开启阶段耗时采样。常规计数器在关闭时仍可读取 |

硬件解码也可以通过 CPU 上传纹理。只有 `transfer=gpu` 必须显式设置 `decoder=cuda`，使用 Godot 的 `gl_compatibility` 渲染器。桥接要求 OpenGL 上下文与 CUDA 解码使用同一块 GPU、支持 `GL_ARB_copy_image`，且实际解码帧为 8 位 NV12、裁剪起点为偶数。自动回退时，`snapshot(false)` 的 `decoder` 给出实际解码器，`mode` 给出呈现路径，`fallback` 记录原因。

## 架构与线程边界

```text
UDP 数据报 → UdpReceiver → ProtocolCore → 有界 EncodedGroup 队列
                                              ↓
                                    MediaSession / Decoder
                                              ↓ FrameLease
              ┌───────────────────────────────┴─────────────────────────┐
              ↓ CPU 准备线程                                            ↓ CUDA 帧
       CpuPreparer 回读或打包平面                              保留 AVFrame 引用
              └───────────────────────────────┬─────────────────────────┘
                                              ↓ PreparedFrame
                           RmVideoSurface 在主线程取帧，派发上传
                                              ↓ 渲染线程
                            更新 ImageTexture 或经 RmCudaGlBridge 拷贝
                                              ↓
                               主线程接受纹理，按宽高比绘制
```

| 维护入口 | 职责与约束 |
| --- | --- |
| [UdpReceiver](src/transport/udp_receiver.cpp) 与 [ProtocolCore](src/transport/protocol.cpp) | 接收线程读 UDP，协议核心按来源、分片长度和序号校验、重组、排序。重组区和压缩队列分别限制组数和字节数。跳过缺失组或丢弃队列时，为后续组设置 `discontinuity_before` |
| [Decoder](src/media/decoder.cpp) 与 [HevcConfiguration](src/media/hevc_config.cpp) | 解码线程启用 `PARSER_FLAG_COMPLETE_FRAMES` 将每个 `EncodedGroup` 作为完整访问单元送入解码（低延迟出图，仅缓存非 VCL 参数集不计入帧包）；码流不连续时重置 parser、刷新解码器，等待下一随机访问帧 |
| [MediaSession](src/media/session.cpp) 与 [CpuPreparer](src/media/cpu_preparer.cpp) | `FrameLease` 持有 `AVFrame` 引用。CPU 路径保留最新待准备帧，在独立线程中回读或转换。GPU 路径保留硬件帧供渲染线程使用。`take_frame()` 取走最新准备帧，同一会话的多个控件会竞争该帧 |
| [RmVideoSession](src/godot/video_session.cpp) 与 [RmVideoSurface](src/godot/video_surface.cpp) | 会话绑定负责字典校验和快照导出。控件在 `_process()` 中取帧，通过 `call_on_render_thread` 上传，再于主线程接受纹理。YUV 着色器按帧的色彩矩阵和范围转 RGB |
| [CUDA/OpenGL 桥接](src/godot/cuda_gl_bridge.cpp) | 三个槽位保存互操作资源。CUDA 事件标记生产端拷贝完成，OpenGL fence 保护仍在显示的纹理，槽位占满时丢弃本次提交。`clear()` 先断开画布引用，再安排渲染线程回收 |

**丢包和过期帧。** 默认单组上限 8 MiB，重组区上限 8 组 / 32 MiB，压缩队列上限 4 组 / 16 MiB。`deadline_ms` 默认 50 ms，从该组首包到达起计，包括重组和队列等待。`startup_reorder_ms` 默认 5 ms，须小于 `deadline_ms`。`restart_idle_ms` 默认 1000 ms，至少为 `deadline_ms` 的两倍。字段和范围见 [TransportConfig](src/transport/protocol.hpp) 与 [校验实现](src/transport/protocol.cpp)。

**异步上传期间发生变化。** `stream_generation` 区分接收流重启，`resource_generation` 区分解码重置或输出格式变化，`presentation_generation` 区分 GPU 到 CPU 的呈现切换。准备完成、上传提交以及主线程接受纹理时均需核对当前会话，防止恢复前的帧覆盖新画面。

## 构建与本机验证

从**仓库根目录**运行与目标对应的命令。客户端和独立接收器可直接使用随仓库提交的预编译库。

| 目标 | Windows PowerShell | Linux shell |
| --- | --- | --- |
| 使用预编译库构建客户端和接收器 | `.\tools\build.ps1` | `bash tools/build.sh` |
| 修改 C++ 后重新构建并部署到两个工程 | `.\tools\build.ps1 -BuildNative` | `bash tools/build.sh --build-native` |
| 只构建原生库 | `.\tools\build-native.ps1` | `bash tools/build-native.sh` |

原生脚本初始化固定提交的 `godot-cpp`，从重链接包校验并恢复 FFmpeg。CMake 将传输层编为 `rm_transport`，媒体层编为链接 `avcodec`、`avutil`、`swscale` 的 `rm_media`，最终将 `rm_media` 和 `godot-cpp` 链入共享库。产物位于 `build/native/windows/bin/` 或 `build/native/linux/bin/`。首次构建 C# 工程时，共用的 MSBuild 目标会将扩展清单登记到 `.godot/extension_list.cfg`。见 [扩展发现配置](../../../tools/native/GodotExtensionDiscovery.targets)。工具链要求见 [仓库构建说明](../../../README.md#原生图传开发)。发布新预编译库时同步更新对应平台的依赖锁、哈希及[重链接材料](../../RmClient.App/addons/rm_video/redistribution/README.md)。

**回环验证。** 构建后用 Godot 4.7.2 .NET 打开[独立接收器](../tests/godot_receiver/project.godot)，运行主场景，选择 `127.0.0.1`、端口 `3334`、软件解码和 CPU YUV，再点击“开始接收”。在另一个终端从仓库根目录运行下列命令，把 `sample.hevc` 换成包含参数集和关键帧的 Annex-B 文件。脚本以每秒 60 个访问单元回放 20 秒。见 [send_hevc.py](../../../tools/send_hevc.py)。

```sh
python tools/send_hevc.py sample.hevc 127.0.0.1 3334 60 20
```

出图后，`decoded`、`submitted_total` 和 `shown_total` 应持续增长。最后一个计数表示 Godot 主线程已接受纹理。回放中断或启动后一直黑屏时，观察相邻两次 `snapshot(false)` 的计数变化即可缩小范围。

| 观察结果 | 下一步 |
| --- | --- |
| `packets` 一直为零 | 核对发送目标和 `bound_port`。若 `packets` 增长但 `foreign` 同步增长，检查来源过滤和当前锁定的 `source` |
| `packets` 增长，`complete` 不增长 | `invalid` 或 `oversized` 增长时核对包头、分片长度。`timeouts` 增长时检查丢片及组装期限 |
| `complete` 增长，`decoded` 为零 | 若 `skipped_until_key` 增长，检查随机访问帧和参数链。若 `state=Faulted`，读取 `error` 和 `fallback` 查看输入或设备错误 |
| `decoded` 增长，画面没有更新 | 依次查看 `prepared`、`submitted_total`、`shown_total`，核对控件是否在场景树中并绑定了该会话，再查看 `get_metrics(false)` 的 `error`、`path` 和 `shown_sequence` |

需要定位耗时，可用 `diagnostics=true` 启动并读取 `snapshot(true)["timings"]`。`ingress_to_submit` 仅统计能与输入组准确关联的帧，起点是接收端首包到达，终点是纹理提交。发送端采集时间和显示器实际刷新时间均在这段测量之外。
