# Ubuntu 24.04 / WSL2 全链路仿真与验证项目

本目录用于在 **WSL2 (`Ubuntu-24.04`)** 与 **实体 Ubuntu 24.04 主机** 上对 `CustomClient-RM27` 和 `rm2027-comm-backend` 进行全链路编译、单测、C# ↔ C++ MQTT 32 条协议联调、Godot 无头自检及 WSLg 实时画面 + HEVC 图传端到端验证。

## 1. F 盘可复用离线套件 (`F:\RM27-Ubuntu-Kit`)

所有可复用的 Linux 工具链归档、NuGet 包缓存和测试码流均存放在 `F:\RM27-Ubuntu-Kit\`（不提交进 Git 仓库）：

- `F:\RM27-Ubuntu-Kit\downloads\`：`dotnet-sdk-8.0.427-linux-x64.tar.gz`、`Godot_v4.7.2-stable_mono_linux_x86_64.zip`、`manifest.sha256`
- `F:\RM27-Ubuntu-Kit\nuget-cache\`：Linux 端恢复后的可复用 NuGet 包缓存
- `F:\RM27-Ubuntu-Kit\install-ubuntu-env.sh`：无需 `sudo` 的幂等安装脚本（默认安装到 `~/.local/rm27`）

若未来需要迁移到一台实体 Ubuntu 24.04 机器，只需把 `F:\RM27-Ubuntu-Kit\` 与本仓库一并拷入，运行一次 `bash install-ubuntu-env.sh` 即可离线复用全部工具链和 NuGet 包。

## 2. 快速开始（Windows PowerShell）

```powershell
# 1) 初始化 Ubuntu 侧工具链、后端检查、ext4 镜像同步与 NuGet 缓存回写
.\tools\wsl-verify\run-from-windows.ps1 -Mode setup

# 2) 运行全套 6 阶段验证（含 WSLg 图传及主副端重连）
.\tools\wsl-verify\run-from-windows.ps1 -Mode verify

# 3) 快速迭代回归（跳过后端 C++ 10 秒集成测试，保留全部 C#/MQTT/Godot/图传校验）
.\tools\wsl-verify\run-from-windows.ps1 -Mode verify -Quick

# 4) 仅运行无界面阶段（CI / 无显示服务环境）
.\tools\wsl-verify\run-from-windows.ps1 -Mode verify -SkipGui
```

## 3. 交互式联调模式（WSLg 或 Ubuntu 桌面）

```powershell
# 状态机仿真裁判服务器 + HEVC 图传推流 + Linux 版 Godot 客户端
.\tools\wsl-verify\run-from-windows.ps1 -Mode sim

# PyQt5 裁判控制面板（可手动编辑/发送任意 23 条下行指令）+ 图传 + Godot 客户端
.\tools\wsl-verify\run-from-windows.ps1 -Mode sim-gui

# 主端连接模拟裁判服务并显示图传；同一机器人 ID 的副端只连接本地中继
.\tools\wsl-verify\run-from-windows.ps1 -Mode sim-multi
```

`sim-multi` 默认使用 `127.0.0.1:13333` 中继端口，可向 `launch-sim.sh` 传 `--relay-port=<port>`。两端使用独立的临时配置，不覆盖日常设置。两个不同 MQTT Client ID 的直连并发仍由 C#↔C++ 测试覆盖。

完整验证的第 6 阶段启动两份真实 Godot 客户端，不依赖 WSLg 窗口或键鼠注入。副端发出第一个地图标记并等主端发布回执；随后脚本停止、重启主端，同一个副端观测到断开并重新接收遥测，再发第二个标记。模拟裁判服务必须按顺序记录来自主端 ClientID 3 的两个不同坐标。`-SkipGui` 不会跳过此阶段。逐次日志保存在 `~/.cache/rm27-wsl-verify/out/relay-*`。

## 4. 直接在 Ubuntu 终端内运行

```bash
cd /path/to/CustomClient-RM27
bash tools/wsl-verify/setup.sh
bash tools/wsl-verify/verify-all.sh
bash tools/wsl-verify/launch-sim.sh --mode=sim
```

> 所有 Linux 构建与 Godot 导入缓存均在 `~/.cache/rm27-wsl-verify/repo`（原生 ext4）中进行，不会污染 Windows 侧的 `bin/`、`obj/` 和 `.godot/`。
