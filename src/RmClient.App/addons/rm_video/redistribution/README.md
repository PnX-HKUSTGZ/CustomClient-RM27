# rm_video 的许可证与重链接材料

Windows DLL 对应 `native-windows-x86_64.zip`，Ubuntu 24.04 SO 对应 `native-ubuntu2404-x86_64.zip`。发行包应附带相应平台的材料。库、归档和依赖锁的 SHA-256 记录在 [prebuilt.json](../prebuilt.json)。

归档中的 `build-manifest.json` 记录编译器、CMake 和产物身份，`source-manifest.json` 记录仓库提交以及所附原生源码的摘要。`licenses/` 保留第三方许可和声明。`relink/` 包含这次构建生成的应用对象及静态库、FFmpeg 和 nv-codec-headers 的对应源码、FFmpeg 编译输入及重链接脚本。

在对应平台解压归档，按照 `relink/README.txt` 准备编译器。在归档根目录运行以下命令，将输出写到新路径。可以通过 `--ffmpeg-root` 指定修改后的 FFmpeg 前缀。

```powershell
python relink/relink_native.py --output rebuilt/rm_video.dll
```

```sh
python3 relink/relink_native.py --output rebuilt/librm_video.so
```

FFmpeg n8.1.3 使用 LGPL-2.1-or-later。此构建使用静态链接，保留为调试 LGPL 库修改而进行修改或逆向工程的权利。Ubuntu 使用系统的 libva、libva-drm、libdrm 和显卡驱动。
