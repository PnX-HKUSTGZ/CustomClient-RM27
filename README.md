# CustomClient RM27

基于 Godot 4.7.2 .NET 与 .NET 8 的 RM2027 赛季自定义客户端，用于替代官方选手端，支持多端协同、按兵种定制 HUD 与外设扩展。

## 功能概览

- **RM2027 协议通信**：实现通信协议 V1.0.0 全部 32 条 MQTT 消息（上行 9 条、下行 23 条）的编解码与约束校验，按附录二区分 `1/101` 重装机器人并拦截 `2/102` 保留位。
- **低延迟 HEVC 图传**：通过原生扩展 `rm_video` 接收 UDP 3334 端口的 HEVC 视频流，支持硬件解码、CUDA→OpenGL 纹理桥接及软件解码回退。
- **主副端与跨车协同**：同车号由主端直连裁判系统并开启本地 TCP 中继，副端连接中继同步状态、经主端仲裁发送上行指令；跨车号支持地图标点宏与局域网状态同步。
- **可定制 HUD 与自定义协议**：按当前兵种切换左上、右上遥测插槽，支持鼠标拖拽与缩放界面布局，兼容官方 `0x0310` / `0x0311` 自定义图形、`PnxBin` 二进制消息及自定义外设接入。
- **相机标定**：基于圆阵标定板支持图传在线采样标定与视频文件离线标定，输出相机内参矩阵、畸变系数及重投影误差（JSON 格式）。

## 运行环境

- **目标平台**：Windows 11 x64、Ubuntu 24.04 x86_64（另提供兼容 Ubuntu 22.04 / 24.04 的目标机源码构建包）
- **核心框架**：.NET 8 SDK（推荐 `8.0.428+`）、Godot 4.7.2 .NET（`4.7.2.stable.mono`，`GL Compatibility` 渲染器）
- **配置文件**：源码运行默认读写 `config/client_settings.json`（副端默认 `config/client_settings.secondary.json`），导出发行版使用 `user://config/`

## 快速开始

```powershell
# 全量验证：编译、单元测试、Godot 资源导入、无头场景树自检与独立接收器检查
.\tools\verify.ps1

# 使用随仓预编译原生库构建工程（Linux：bash tools/build.sh）
.\tools\build.ps1

# 仅运行纯 C# 单元测试
dotnet test RmClient.sln

# 启动客户端（默认演示模式；GODOT_PATH 指向 Godot 4.7.2 .NET 可执行文件）
& $env:GODOT_PATH --path "src\RmClient.App"

# 实时连接示例：红方 3 号主端（直连 MQTT 并开放 13333 中继） + 副端（连接中继并监听 3335 图传）
& $env:GODOT_PATH --path "src\RmClient.App" -- --mqtt --mqtt-client-id=3 --role=primary --relay-port=13333
& $env:GODOT_PATH --path "src\RmClient.App" -- --role=secondary --relay-host=127.0.0.1 --relay-port=13333 --video-port=3335
```

启动参数写在 `--` 之后，用于临时覆盖本地配置（完整解析见 [StartupOptionsResolver.cs](src/RmClient.App/scripts/Bootstrap/StartupOptionsResolver.cs)）：

- **模式与配置**：`--mqtt`（启用实时连接）、`--demo`（本地 1 Hz 模拟数据）、`--static-demo`（固定演示时间）、`--self-test`（执行自检后退出）、`--config=<路径>`、`--no-ui-motion`
- **MQTT 身份**：`--mqtt-host=<地址>`、`--mqtt-port=<端口>`、`--mqtt-client-id=<编号>`（十进制机器人编号：红方 `1, 3..9`，蓝方 `101, 103..109`；保留位或非法编号会自动禁用 MQTT）、`--mqtt-radar-format=<nested|flat>`
- **多端角色**：`--role=<standalone|primary|secondary>`、`--relay-host=<地址>`、`--relay-port=<端口>`
- **图传参数**：`--no-video`、`--video-port=<端口>`、`--video-bind=<本机IP>`、`--video-source=<发送端IP>`、`--video-decoder=<auto|cuda|vaapi|d3d11va|software>`、`--video-transfer=<auto|yuv|rgba|gpu>`

## 打包与配套工具

| 用途 | 命令 | 说明与文档入口 |
| --- | --- | --- |
| Ubuntu 24.04 自包含安装包 | `bash tools/package-ubuntu.sh --version 0.1.0` | 在 `artifacts/release-v0.1.0/` 生成 `.deb` 与 `.tar.gz`；无需预装 Godot 或 .NET，安装后通过 `rm-client` 启动 |
| Ubuntu 22.04 / 24.04 目标机构建包 | `bash tools/package-ubuntu-build-kit.sh --version 0.1.1` | 打包客户端与 `rm_video` 源码，在目标机执行 `sudo ./build-and-install.sh` 本地编译图传扩展并安装 |
| 圆阵相机标定 | 执行 `.\tools\build-native.ps1` 后构建并打开标定示例 | [标定示例工程](src/RmClient.Utilities/CameraCalibration/Example/project.godot) · [相机标定说明](src/RmClient.Utilities/CameraCalibration/Readme.md) |
| WSL2 / Ubuntu 端到端验证 | `bash tools/wsl-verify/verify-all.sh` | 执行 C#↔C++ 32 条协议比对、HEVC 图传回环与主副端断线重连 → [WSL 验证说明](tools/wsl-verify/README.md) |

## 原生图传开发

日常开发可直接使用随仓提交的预编译库（`rm_video.dll` / `librm_video.so`），无需配置 C++ 工具链。修改 [src/RmClient.Native/rm_video](src/RmClient.Native/rm_video) 源码后，按以下方式重新构建：

- **构建并部署到客户端与接收器**：Windows 执行 `.\tools\build.ps1 -BuildNative`，Linux 执行 `bash tools/build.sh --build-native`（仅编译原生库使用 `build-native.ps1` / `build-native.sh`，产物位于 `build/native/<windows|linux>/bin/`）。
- **C++ 构建依赖**：脚本自动初始化固定提交的 `godot-cpp` 并从重链接包恢复 FFmpeg。Windows 需 x64 MinGW-w64 GCC、`mingw32-make`、Python 3、CMake 3.22+；Ubuntu 需 `g++`、`make`、Python 3、CMake、`pkg-config`、`libva-dev`、`libdrm-dev`。
- **更新预编译库**：提交新库时需同步更新 `prebuilt.json`、依赖锁与 `redistribution/` 重链接包（Windows 导出后执行 `python tools/native/stage_redistribution.py windows <导出目录>`，Ubuntu 打包脚本自动处理）。
- **独立调试**：使用 Godot 打开 [独立接收器工程](src/RmClient.Native/tests/godot_receiver/project.godot)，配合 `python tools/send_hevc.py` 进行本机发流测试。协议包头与排障说明见 [图传架构指南](src/RmClient.Native/rm_video/README.md) 与 [LGPL 来源说明](src/RmClient.App/addons/rm_video/SOURCE.md)。

## 代码目录

C# 工程保持单向依赖：`RmClient.App` → `RmClient.Transport` → `RmClient.Core`。`Core` 与 `Transport` 不依赖 Godot，界面层不直接调用 MQTT、Protobuf 或原生图传接口。

| 目录 | 职责 |
| --- | --- |
| [src/RmClient.Core/](src/RmClient.Core) | 全局状态 `TerminalStore`、事件总线 `EventBus`、命令前置校验、兵种插槽定义、自定义图层存储、设置模型 |
| [src/RmClient.Transport/](src/RmClient.Transport) | RM2027 MQTT 通信与 Protobuf 校验、主副端本地中继与跨车协同、自定义字节块/`PnxBin`、本地模拟源、外设中心 |
| [src/RmClient.App/](src/RmClient.App) | Godot 前端工程：主 HUD、10 个功能面板（含 6 分页系统设置）、兵种专属组件、`VideoLink` 图传封装 |
| [src/RmClient.Native/](src/RmClient.Native) | `rm_video` C++ 图传扩展源码、`godot-cpp` 子模块、独立接收器测试工程 |
| [src/RmClient.Utilities/CameraCalibration/](src/RmClient.Utilities/CameraCalibration) | 圆阵相机标定核心算法、离线视频读取、Godot 标定示例工程与虚拟场景重投影验证 |
| [proto/](proto) | 与通信后端同步的 4 份 RM2027 V1.0.0 `.proto` 协议文件 |
| [tests/](tests) | `Core`、`Transport`、`CameraCalibration` 单元测试及 [Godot 场景树自检说明](tests/GodotIntegration/README.md) |
| [tools/](tools) | 跨平台构建、一键自检、Ubuntu 打包、HEVC 测试发包与 WSL2 联调脚本 |

## 默认快捷键

面板快捷键与自定义宏（补弹、远程兑换、战术标点）可在 `P` →「快捷键与宏」中重绑定，单键绑定自动避开 `WASD` 等基础控制键位。详细交互见 [操作指南](docs/operator-guide.md)。

| 按键 | 功能 |
| --- | --- |
| `Tab`（按住） | 双方机器人实时计分板，松开恢复先前面板 |
| `` ` `` / `~`（按住） | 模块在线状态与伤害统计面板 |
| `F12`（按住） | 快捷键与自定义宏列表 |
| `P` | 系统设置面板（比赛与机器人、控制与界面、图传、网络与多端、HUD 布局、快捷键与宏） |
| `M` | 全屏战术地图（地图内 `A` 进攻 / `B` 防守 / `I` 警戒，左键标点，右键撤回，支持哨兵指令） |
| `O` / `I` | 17 mm / 42 mm 补弹面板（确认弹窗支持 `Y` / `Enter` 确认，`N` / `Esc` 取消） |
| `H` / `U` | 远程兑换与重装科技核心装配 / 能量机关激活与飞镖目标控制 |
| `F7` / `F8` / `F11` | 一键集火宏 / 赛后结算面板 / 切换全屏 |
| `Esc` | 取消确认弹窗、保存并退出 HUD 布局编辑，或关闭当前面板 |
| `F5` / `F6` | 演示模式专用：重置状态 / 暂停或恢复计时 |

## 文档导航

- **架构与协议**：[项目架构说明](docs/architecture.md) · [前端界面布局设计](docs/frontend-layout-design.md) · [自定义图形与二进制协议规范](docs/custom-protocol-spec.md) · [多客户端中继与协同说明](src/RmClient.Transport/MultiClient/README.md)
- **使用与子模块**：[客户端操作指南](docs/operator-guide.md) · [rm_video 图传接入与排障](src/RmClient.Native/rm_video/README.md) · [图传预编译库与 LGPL 说明](src/RmClient.App/addons/rm_video/SOURCE.md) · [圆阵相机标定指南](src/RmClient.Utilities/CameraCalibration/Readme.md)
- **测试与验证**：[Godot 场景树自检说明](tests/GodotIntegration/README.md) · [WSL2 / Ubuntu 24.04 验证说明](tools/wsl-verify/README.md)

## 开发约定

- 除面向用户的界面文案与项目文档外，目录名、文件名、代码、注释与标识符统一使用英文。
- 严格遵循 RM2027 编号规范：`1/101` 为重装机器人，`2/102` 为保留位（不可作为有效机器人或 MQTT `clientID`）。
- 状态变更统一通过 `IEventBus` 发布单一职责事件；后台线程回调须经 `IMainThreadDispatcher` 切回主线程。
