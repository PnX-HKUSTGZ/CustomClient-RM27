#!/usr/bin/env bash
set -euo pipefail

VERSION="0.1.1"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR=""

usage() {
    cat <<'EOF'
Usage: package-ubuntu-build-kit.sh [--version <ver>] [--output-dir <dir>]

Builds a native Ubuntu 22.04 / 24.04 x86_64 one-click compile & install bundle
containing the self-contained client app and rm_video native C++ source code.
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --version)
            VERSION="${2:?Missing value for --version}"
            shift 2
            ;;
        --output-dir)
            OUTPUT_DIR="${2:?Missing value for --output-dir}"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

if [[ -z "$OUTPUT_DIR" ]]; then
    OUTPUT_DIR="$REPO_ROOT/artifacts/release-v$VERSION"
fi

CACHE_ROOT="$HOME/.cache/rm27-release-build"
APP_STAGE="$CACHE_ROOT/stage-v$VERSION/app"
echo "=== [1/4] Exporting the client from this checkout ==="
bash "$SCRIPT_DIR/package-ubuntu.sh" --version "$VERSION" --output-dir "$OUTPUT_DIR"

mkdir -p "$CACHE_ROOT" "$OUTPUT_DIR"

NATIVE_DIR="$REPO_ROOT/src/RmClient.Native"
git -C "$REPO_ROOT" submodule update --init -- src/RmClient.Native/third_party/godot-cpp

KIT_NAME="CustomClient-RM27-v${VERSION}-ubuntu-build-kit"
KIT_STAGE="$CACHE_ROOT/build-kit-stage-v${VERSION}/$KIT_NAME"
rm -rf "$KIT_STAGE"
mkdir -p "$KIT_STAGE/app" "$KIT_STAGE/assets" "$KIT_STAGE/rm_video_src"

echo "=== [2/4] Assembling build kit stage ==="
cp -a "$APP_STAGE/." "$KIT_STAGE/app/"
rm -f "$KIT_STAGE/app/librm_video.so"
# Keep the original kit identified as the prebuilt reference, alongside its manifest.
mkdir -p "$KIT_STAGE/assets/prebuilt"
mv "$KIT_STAGE/app/prebuilt.json" "$KIT_STAGE/app/redistribution" "$KIT_STAGE/assets/prebuilt/"
cp "$REPO_ROOT/src/RmClient.App/assets/icon.svg" "$KIT_STAGE/assets/customclient-rm27.svg"
cp "$SCRIPT_DIR/ubuntu/install-common.sh" "$KIT_STAGE/assets/install-common.sh"

cp "$REPO_ROOT/CMakeLists.txt" "$KIT_STAGE/rm_video_src/"
mkdir -p "$KIT_STAGE/rm_video_src/src/RmClient.Native"
NATIVE_STAGE="$KIT_STAGE/rm_video_src/src/RmClient.Native"
cp -a "$NATIVE_DIR/CMakeLists.txt" "$NATIVE_DIR/rm_video" "$NATIVE_STAGE/"
mkdir -p "$NATIVE_STAGE/third_party/godot-cpp"
rsync -a --exclude='.git' --exclude='__pycache__' "$NATIVE_DIR/third_party/godot-cpp/" "$NATIVE_STAGE/third_party/godot-cpp/"
cp "$REPO_ROOT/tools/native/dependencies.linux.lock.json" "$KIT_STAGE/assets/"
echo "=== [3/4] Collecting pinned dependency sources ==="
# The distribution kit contains the matching FFmpeg and nv-codec-headers source tarballs.
ADDON="$REPO_ROOT/src/RmClient.App/addons/rm_video"
python3 - "$ADDON" "$KIT_STAGE/assets" <<'PY'
import hashlib, json, pathlib, shutil, sys, zipfile
addon, assets = map(pathlib.Path, sys.argv[1:])
artifacts = json.loads((addon / 'prebuilt.json').read_bytes())['artifacts']
entry, = (item for item in artifacts.values() if item['platform'] == 'linux')
kit = addon / entry['redistribution']
lock_bytes = (assets / 'dependencies.linux.lock.json').read_bytes()
if (hashlib.sha256(kit.read_bytes()).hexdigest() != entry['kit_archive_sha256'] or
        hashlib.sha256(lock_bytes).hexdigest() != entry['dependency_lock_sha256']):
    sys.exit('Ubuntu dependency lock or redistribution kit differs from prebuilt.json')
lock = json.loads(lock_bytes)
with zipfile.ZipFile(kit) as archive:
    for name, dependency in [('ffmpeg', 'ffmpeg'), ('nv-codec-headers', 'nv_codec_headers')]:
        member = f"relink/sources/{name}-{lock[dependency]['commit']}.tar.gz"
        with archive.open(member) as source, (assets / (name + '.tar.gz')).open('wb') as output:
            shutil.copyfileobj(source, output)
PY

cat > "$KIT_STAGE/build-and-install.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$HERE/assets/install-common.sh"
ONLY_SO=0
BUILD_ONLY=0
USER_MODE=0
NO_APT=0
JOBS="$(nproc 2>/dev/null || echo 4)"

usage() {
    cat <<'USAGE'
RoboMaster Custom Client RM27 - Ubuntu 22.04/24.04 One-Click Native Build & Installer

Usage:
  sudo ./build-and-install.sh              Build native librm_video.so + install full client (/opt/customclient-rm27)
  sudo ./build-and-install.sh --only-so    Build native librm_video.so + replace existing /opt/customclient-rm27/librm_video.so
  ./build-and-install.sh --build-only      Build ./out/librm_video.so only (no system install)
  ./build-and-install.sh --user            Install to ~/.local instead of /opt (combine with sudo or --no-apt)
  ./build-and-install.sh --no-apt          Skip apt-get dependency installation
  ./build-and-install.sh --jobs <N>        Parallel compile jobs (default: nproc)
USAGE
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --only-so)
            ONLY_SO=1
            shift
            ;;
        --build-only)
            BUILD_ONLY=1
            shift
            ;;
        --user)
            USER_MODE=1
            shift
            ;;
        --no-apt)
            NO_APT=1
            shift
            ;;
        --jobs)
            JOBS="${2:?Missing value for --jobs}"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

if [[ $BUILD_ONLY -eq 0 && $USER_MODE -eq 0 && $EUID -ne 0 ]]; then
    echo "System-wide install requires sudo: sudo ./build-and-install.sh" >&2
    echo "Or use --build-only / --user." >&2
    exit 1
fi

if [[ $NO_APT -eq 0 ]]; then
    echo "=== [1/5] Installing build & runtime dependencies via apt ==="
    install_apt_deps build-essential cmake pkg-config nasm yasm python3 libva-dev libdrm-dev
else
    echo "=== [1/5] Skipping apt dependency installation (--no-apt) ==="
fi

for cmd in tar cmake make gcc g++ pkg-config nasm; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        echo "Error: Required build tool '$cmd' not found. Run without --no-apt or install it via apt." >&2
        exit 1
    fi
done

CACHE_DIR="$HERE/.build-cache"
SRC_DIR="$CACHE_DIR/src"
BUILD_DIR="$CACHE_DIR/build"
NVCODEC_PREFIX="$CACHE_DIR/nvcodec-install"
FFMPEG_PREFIX="$CACHE_DIR/ffmpeg-install"
OUT_DIR="$HERE/out"

mkdir -p "$SRC_DIR" "$BUILD_DIR" "$OUT_DIR"

echo "=== [2/5] Preparing bundled FFmpeg and nv-codec-headers sources ==="
NVCODEC_SRC="$SRC_DIR/nv-codec-headers"
FFMPEG_SRC="$SRC_DIR/ffmpeg"
mkdir -p "$NVCODEC_SRC" "$FFMPEG_SRC"
tar -xzf "$HERE/assets/nv-codec-headers.tar.gz" --strip-components=1 -C "$NVCODEC_SRC"
tar -xzf "$HERE/assets/ffmpeg.tar.gz" --strip-components=1 -C "$FFMPEG_SRC"

echo "=== [3/5] Building static LGPL FFmpeg (with VA-API / DRM / NVDEC) ==="
if [[ ! -f "$FFMPEG_PREFIX/lib/libavcodec.a" || ! -f "$FFMPEG_PREFIX/lib/pkgconfig/libavutil.pc" ]]; then
    make -C "$NVCODEC_SRC" install PREFIX="$NVCODEC_PREFIX"

    rm -rf "$BUILD_DIR/ffmpeg"
    mkdir -p "$BUILD_DIR/ffmpeg"
    (
        cd "$BUILD_DIR/ffmpeg"
        export PKG_CONFIG_PATH="$NVCODEC_PREFIX/lib/pkgconfig${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
        "$FFMPEG_SRC/configure" \
            --prefix="$FFMPEG_PREFIX" \
            --disable-autodetect \
            --disable-shared \
            --enable-static \
            --enable-pic \
            --disable-programs \
            --disable-doc \
            --disable-debug \
            --disable-everything \
            --disable-avformat \
            --disable-avdevice \
            --disable-avfilter \
            --disable-swresample \
            --enable-avcodec \
            --enable-avutil \
            --enable-swscale \
            --enable-decoder=hevc \
            --enable-parser=hevc \
            --enable-ffnvcodec \
            --enable-cuda \
            --enable-nvdec \
            --disable-vulkan \
            --disable-gpl \
            --disable-nonfree \
            --enable-optimizations \
            --enable-pthreads \
            --enable-vaapi \
            --enable-libdrm \
            --disable-xlib \
            --enable-hwaccel=hevc_nvdec,hevc_vaapi
        make -j"$JOBS"
        make install
    )
else
    echo "[ok] Reusing existing static FFmpeg build in $FFMPEG_PREFIX"
fi

echo "=== [4/5] Building native librm_video.so against local glibc ==="
rm -rf "$BUILD_DIR/rm_video"
cmake -S "$HERE/rm_video_src" -B "$BUILD_DIR/rm_video" \
    -DCMAKE_BUILD_TYPE=Release \
    -DFFMPEG_ROOT="$FFMPEG_PREFIX"
cmake --build "$BUILD_DIR/rm_video" -j"$JOBS"

BUILT_SO="$BUILD_DIR/rm_video/bin/librm_video.so"
if [[ ! -f "$BUILT_SO" ]]; then
    echo "Error: Expected compiled library not found at $BUILT_SO" >&2
    exit 1
fi

cp "$BUILT_SO" "$OUT_DIR/librm_video.so"
echo "Built $OUT_DIR/librm_video.so:"
ldd "$OUT_DIR/librm_video.so"
if ldd "$OUT_DIR/librm_video.so" 2>&1 | grep -q "not found"; then
    echo "Error: Unresolved shared library dependencies in $OUT_DIR/librm_video.so" >&2
    exit 1
fi

if [[ $BUILD_ONLY -eq 1 ]]; then
    echo "=== Build complete (--build-only) ==="
    echo "Output: $OUT_DIR/librm_video.so"
    exit 0
fi

set_install_paths "$USER_MODE"

echo "=== [5/5] Installing & verifying ==="
if [[ $ONLY_SO -eq 1 ]]; then
    if [[ ! -d "$INSTALL_APP_DIR" ]]; then
        echo "Error: $INSTALL_APP_DIR does not exist. Run without --only-so for a full install." >&2
        exit 1
    fi
    cp "$OUT_DIR/librm_video.so" "$INSTALL_APP_DIR/librm_video.so"
    chmod 0644 "$INSTALL_APP_DIR/librm_video.so"
    TARGET_BIN="$(command -v rm-client || echo "$INSTALL_APP_DIR/RmClient.x86_64")"
else
    install_client "$HERE"
    cp "$OUT_DIR/librm_video.so" "$INSTALL_APP_DIR/librm_video.so"
    TARGET_BIN="$BIN_DIR/rm-client"
fi

verify_install "$TARGET_BIN"

echo ""
echo "Success! Native librm_video.so compiled and verified for this Ubuntu system."
echo "Run 'rm-client' (or open 'RoboMaster Custom Client RM27' from the app menu)."
EOF
chmod +x "$KIT_STAGE/build-and-install.sh"

cat > "$KIT_STAGE/README-BUILD.md" <<EOF
# CustomClient RM27 - Ubuntu 22.04 / 24.04 一键本机编译包 (v${VERSION})

本压缩包用于在 **Ubuntu 22.04（glibc 2.35）** 或 **Ubuntu 24.04（glibc 2.39）** 上本机原生编译图传库 \`librm_video.so\`（匹配本机 glibc 与 AMD/Intel/NVIDIA GPU 驱动），同时内置自包含的 Godot 4.7.2 + .NET 8 客户端本体。

## 场景一：如果你已经安装过 v0.1.0 的 .deb，只需重编替换图传库

\`\`\`bash
tar -xzf ${KIT_NAME}.tar.gz
cd ${KIT_NAME}
sudo ./build-and-install.sh --only-so
\`\`\`

## 场景二：全新安装（一条命令完成编译依赖安装 + 编译 + 客户端安装）

\`\`\`bash
tar -xzf ${KIT_NAME}.tar.gz
cd ${KIT_NAME}
sudo ./build-and-install.sh
\`\`\`

## 常用选项

* \`--build-only\`：仅编译输出 \`./out/librm_video.so\`，不安装到系统
* \`--user\`：安装到当前用户目录（\`~/.local/share/customclient-rm27\`）
* \`--no-apt\`：跳过 \`apt-get\` 安装依赖（若已自行安装构建依赖）
* \`--jobs N\`：指定并行编译线程数
EOF

echo "=== [4/4] Creating tar.gz archive and SHA256SUMS.txt ==="
KIT_OUT="$OUTPUT_DIR/${KIT_NAME}.tar.gz"
tar -C "$(dirname "$KIT_STAGE")" -czf "$KIT_OUT" "$KIT_NAME"

(
    cd "$OUTPUT_DIR"
    sha256sum "${KIT_NAME}.tar.gz" >> SHA256SUMS.txt
)

echo "=== Build kit packaging complete ==="
ls -lh "$OUTPUT_DIR"
cat "$OUTPUT_DIR/SHA256SUMS.txt"
