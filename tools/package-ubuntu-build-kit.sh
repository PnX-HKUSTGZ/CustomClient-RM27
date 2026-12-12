#!/usr/bin/env bash
set -euo pipefail

VERSION="0.1.1"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR=""
FORCE_EXPORT=0

usage() {
    cat <<'EOF'
Usage: package-ubuntu-build-kit.sh [--version <ver>] [--output-dir <dir>] [--force-export]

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
        --force-export)
            FORCE_EXPORT=1
            shift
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

# shellcheck source=ubuntu-build-fingerprint.sh
source "$SCRIPT_DIR/ubuntu-build-fingerprint.sh"

CACHE_ROOT="$HOME/.cache/rm27-release-build"
APP_STAGE="$CACHE_ROOT/stage-v${VERSION}/app"
EXPECTED_FP="$(compute_build_fingerprint)"
CACHED_FP=""
if [[ -f "$APP_STAGE/.build-fingerprint" ]]; then
    CACHED_FP="$(cat "$APP_STAGE/.build-fingerprint")"
fi

if [[ $FORCE_EXPORT -eq 1 || ! -x "$APP_STAGE/RmClient.x86_64" || "$CACHED_FP" != "$EXPECTED_FP" ]]; then
    echo "=== [1/4] Exported app stage missing, stale, or forced; running package-ubuntu.sh ==="
    if [[ -f "$REPO_ROOT/src/RmClient.App/addons/rm_video/bin/librm_video.so" ]]; then
        bash "$SCRIPT_DIR/package-ubuntu.sh" --version "$VERSION" --output-dir "$OUTPUT_DIR" --skip-native
    else
        bash "$SCRIPT_DIR/package-ubuntu.sh" --version "$VERSION" --output-dir "$OUTPUT_DIR"
    fi
else
    echo "=== [1/4] Reusing verified self-contained app stage from $APP_STAGE ==="
fi

mkdir -p "$CACHE_ROOT" "$OUTPUT_DIR"

NATIVE_SRC_DIR=""
if [[ -f "$REPO_ROOT/native/rm_video/CMakeLists.txt" ]]; then
    NATIVE_SRC_DIR="$REPO_ROOT/native/rm_video"
    echo "=== [2/4] Using local rm_video native source from $NATIVE_SRC_DIR ==="
elif [[ -f "$REPO_ROOT/native/rm_video/native/CMakeLists.txt" ]]; then
    NATIVE_SRC_DIR="$REPO_ROOT/native/rm_video/native"
    echo "=== [2/4] Using local rm_video native source from $NATIVE_SRC_DIR ==="
else
    UPSTREAM_DIR="$CACHE_ROOT/rm_udp_streamer"
    UPSTREAM_URL="https://github.com/PnX-HKUSTGZ/rm_udp_streamer.git"
    RM_UDP_STREAMER_COMMIT="1bbcfaa9e503d32b7279c2d7a409e987eda12236"
    echo "=== [2/4] Fetching rm_video native source from $UPSTREAM_URL ==="
    if [[ -d "$UPSTREAM_DIR/.git" ]]; then
        git -C "$UPSTREAM_DIR" fetch --depth 1 origin "$RM_UDP_STREAMER_COMMIT" || git -C "$UPSTREAM_DIR" fetch origin
        git -C "$UPSTREAM_DIR" checkout --force "$RM_UDP_STREAMER_COMMIT"
    else
        rm -rf "$UPSTREAM_DIR"
        git clone "$UPSTREAM_URL" "$UPSTREAM_DIR"
        git -C "$UPSTREAM_DIR" checkout --force "$RM_UDP_STREAMER_COMMIT"
    fi

    if [[ ! -f "$UPSTREAM_DIR/native/CMakeLists.txt" ]]; then
        echo "Error: Missing native/CMakeLists.txt in $UPSTREAM_DIR" >&2
        exit 1
    fi
    NATIVE_SRC_DIR="$UPSTREAM_DIR/native"
fi

KIT_NAME="CustomClient-RM27-v${VERSION}-ubuntu-build-kit"
KIT_STAGE="$CACHE_ROOT/build-kit-stage-v${VERSION}/$KIT_NAME"
rm -rf "$KIT_STAGE"
mkdir -p "$KIT_STAGE/app" "$KIT_STAGE/assets" "$KIT_STAGE/rm_video_src/native"

echo "=== [3/4] Assembling build kit stage ==="
cp -a "$APP_STAGE/." "$KIT_STAGE/app/"
rm -f "$KIT_STAGE/app/librm_video.so"
cp "$REPO_ROOT/src/RmClient.App/assets/icon.svg" "$KIT_STAGE/assets/customclient-rm27.svg"

rsync -a --delete \
    --exclude ".git" \
    --exclude "build" \
    --exclude ".gdignore" \
    "$NATIVE_SRC_DIR/" "$KIT_STAGE/rm_video_src/native/"

cat > "$KIT_STAGE/build-and-install.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ONLY_SO=0
BUILD_ONLY=0
USER_MODE=0
NO_APT=0
JOBS="$(nproc 2>/dev/null || echo 4)"

NVCODEC_URL="https://github.com/FFmpeg/nv-codec-headers.git"
NVCODEC_COMMIT="f2053071ea93137255b6dcf42e9b4c9e0965a44e"
FFMPEG_URL="https://github.com/FFmpeg/FFmpeg.git"
FFMPEG_COMMIT="1041abdc962f4cc4f394aa8de9dc5236c0c3b9e7"
GODOT_CPP_URL="https://github.com/godotengine/godot-cpp.git"
GODOT_CPP_COMMIT="e83fd0904c13356ed1d4c3d09f8bb9132bdc6b77"

usage() {
    cat <<'USAGE'
RoboMaster Custom Client RM27 - Ubuntu 22.04/24.04 One-Click Native Build & Installer

Usage:
  sudo ./build-and-install.sh              Build native librm_video.so + install full client (/opt/customclient-rm27)
  sudo ./build-and-install.sh --only-so    Build native librm_video.so + replace existing /opt/customclient-rm27/librm_video.so
  ./build-and-install.sh --build-only      Build ./out/librm_video.so only (no system install)
  ./build-and-install.sh --user            Install to ~/.local instead of /opt (do not run with sudo; use --no-apt if skipping apt)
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

install_apt_deps() {
    local apt_prefix=()
    if [[ $EUID -ne 0 ]]; then
        if command -v sudo >/dev/null 2>&1; then
            apt_prefix=(sudo)
        else
            echo "[warn] sudo not found; skipping apt dependency installation." >&2
            return 0
        fi
    fi

    if ! command -v apt-get >/dev/null 2>&1; then
        echo "[warn] apt-get not found; skipping system dependency installation." >&2
        return 0
    fi

    echo "=== [1/5] Installing build & runtime dependencies via apt ==="
    "${apt_prefix[@]}" apt-get update

    local pkgs=(
        build-essential
        cmake
        pkg-config
        nasm
        yasm
        git
        python3
        libva-dev
        libdrm-dev
        libva2
        libva-drm2
        libdrm2
        libgl1
        libegl1
        libglu1-mesa
        libx11-6
        libxcursor1
        libxinerama1
        libxi6
        libxrandr2
        libxext6
        libxrender1
        libwayland-client0
        libxkbcommon0
        libpulse0
        libfontconfig1
        libdbus-1-3
        desktop-file-utils
        hicolor-icon-theme
        libstdc++6
        zlib1g
        ca-certificates
    )

    pick_first_pkg() {
        for cand in "$@"; do
            if apt-cache show "$cand" >/dev/null 2>&1; then
                echo "$cand"
                return 0
            fi
        done
        return 1
    }

    local p
    p="$(pick_first_pkg libasound2t64 libasound2 || true)" && [[ -n "$p" ]] && pkgs+=("$p")
    p="$(pick_first_pkg libicu74 libicu72 libicu70 || true)" && [[ -n "$p" ]] && pkgs+=("$p")
    p="$(pick_first_pkg libssl3t64 libssl3 || true)" && [[ -n "$p" ]] && pkgs+=("$p")

    "${apt_prefix[@]}" env DEBIAN_FRONTEND=noninteractive apt-get install -y "${pkgs[@]}"

    echo "=== Installing optional VA-API hardware decode drivers (best-effort) ==="
    "${apt_prefix[@]}" env DEBIAN_FRONTEND=noninteractive apt-get install -y \
        mesa-va-drivers intel-media-va-driver vainfo || true
}

if [[ $NO_APT -eq 0 ]]; then
    install_apt_deps
else
    echo "=== [1/5] Skipping apt dependency installation (--no-apt) ==="
fi

for cmd in git cmake make gcc g++ pkg-config nasm; do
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

fetch_git_commit() {
    local url="$1"
    local commit="$2"
    local dest="$3"
    local name="$4"

    if [[ -d "$dest/.git" ]]; then
        local current
        current="$(git -C "$dest" rev-parse HEAD 2>/dev/null || true)"
        if [[ "$current" == "$commit" ]]; then
            echo "[ok] $name already checked out at $commit"
            return 0
        fi
    fi

    echo "Fetching $name ($commit)..."
    rm -rf "$dest"
    mkdir -p "$dest"
    git -C "$dest" init -q
    git -C "$dest" remote add origin "$url"
    if ! git -C "$dest" fetch --depth 1 origin "$commit"; then
        echo "[warn] Shallow fetch by commit failed for $name, falling back to full clone..."
        rm -rf "$dest"
        git clone "$url" "$dest"
        git -C "$dest" checkout --force "$commit"
        return 0
    fi
    git -C "$dest" checkout --force FETCH_HEAD
}

echo "=== [2/5] Fetching pinned open-source build dependencies ==="
NVCODEC_SRC="$SRC_DIR/nv-codec-headers"
FFMPEG_SRC="$SRC_DIR/ffmpeg"
GODOT_CPP_SRC="$SRC_DIR/godot-cpp"

fetch_git_commit "$NVCODEC_URL" "$NVCODEC_COMMIT" "$NVCODEC_SRC" "nv-codec-headers"
fetch_git_commit "$FFMPEG_URL" "$FFMPEG_COMMIT" "$FFMPEG_SRC" "FFmpeg"
fetch_git_commit "$GODOT_CPP_URL" "$GODOT_CPP_COMMIT" "$GODOT_CPP_SRC" "godot-cpp"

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
cmake -S "$HERE/rm_video_src/native" -B "$BUILD_DIR/rm_video" \
    -DCMAKE_BUILD_TYPE=Release \
    -DFFMPEG_ROOT="$FFMPEG_PREFIX" \
    -DGODOT_CPP_DIR="$GODOT_CPP_SRC"
cmake --build "$BUILD_DIR/rm_video" -j"$JOBS"

BUILT_SO="$HERE/rm_video_src/addons/rm_video/bin/librm_video.so"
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

if [[ $USER_MODE -eq 1 ]]; then
    INSTALL_APP_DIR="$HOME/.local/share/customclient-rm27"
    BIN_DIR="$HOME/.local/bin"
    DESKTOP_DIR="$HOME/.local/share/applications"
    ICON_DIR="$HOME/.local/share/icons/hicolor/scalable/apps"
else
    INSTALL_APP_DIR="/opt/customclient-rm27"
    BIN_DIR="/usr/local/bin"
    DESKTOP_DIR="/usr/share/applications"
    ICON_DIR="/usr/share/icons/hicolor/scalable/apps"
fi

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
    rm -rf "$INSTALL_APP_DIR"
    mkdir -p "$INSTALL_APP_DIR" "$BIN_DIR" "$DESKTOP_DIR" "$ICON_DIR"
    cp -a "$HERE/app/." "$INSTALL_APP_DIR/"
    cp "$OUT_DIR/librm_video.so" "$INSTALL_APP_DIR/librm_video.so"
    chmod +x "$INSTALL_APP_DIR/RmClient.x86_64"

    cat > "$BIN_DIR/rm-client" <<WRAPPER
#!/usr/bin/env bash
exec "$INSTALL_APP_DIR/RmClient.x86_64" "\$@"
WRAPPER
    chmod +x "$BIN_DIR/rm-client"

    cp "$HERE/assets/customclient-rm27.svg" "$ICON_DIR/customclient-rm27.svg"

    cat > "$DESKTOP_DIR/customclient-rm27.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=RoboMaster Custom Client RM27
Comment=RoboMaster RM27 Custom Client (Godot 4.7.2 .NET 8)
Exec=$BIN_DIR/rm-client %U
Icon=customclient-rm27
Terminal=false
Categories=Utility;Game;
StartupNotify=true
DESKTOP

    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$DESKTOP_DIR" >/dev/null 2>&1 || true
    fi
    if command -v gtk-update-icon-cache >/dev/null 2>&1; then
        gtk-update-icon-cache -f -t "$(dirname "$(dirname "$ICON_DIR")")" >/dev/null 2>&1 || true
    fi
    TARGET_BIN="$BIN_DIR/rm-client"
fi

SELFTEST_HOME="$(mktemp -d)"
if command -v timeout >/dev/null 2>&1; then
    if HOME="$SELFTEST_HOME" timeout --kill-after=10s 60s "$TARGET_BIN" --headless -- --static-demo --self-test; then
        :
    else
        rc=$?
        rm -rf "$SELFTEST_HOME"
        if [[ $rc -eq 124 || $rc -eq 137 ]]; then
            echo "Error: Installed self-test timed out after 60s." >&2
        fi
        exit "$rc"
    fi
else
    HOME="$SELFTEST_HOME" "$TARGET_BIN" --headless -- --static-demo --self-test
fi
rm -rf "$SELFTEST_HOME"

echo ""
echo "Success! Native librm_video.so compiled and verified for this Ubuntu system."
echo "Run 'rm-client' (or open 'RoboMaster Custom Client RM27' from the app menu)."
EOF
chmod +x "$KIT_STAGE/build-and-install.sh"

cat > "$KIT_STAGE/README-BUILD.md" <<EOF
# CustomClient RM27 - Ubuntu 22.04 / 24.04 一键本机编译包 (v${VERSION})

本压缩包用于在 **Ubuntu 22.04（glibc 2.35）** 或 **Ubuntu 24.04（glibc 2.39）** 上本机原生编译图传库 \`librm_video.so\`（匹配本机 glibc 与 AMD/Intel/NVIDIA GPU 驱动），同时内置自包含的 Godot 4.7.2 + .NET 8 客户端本体。

> 说明：若无需在目标机重编 \`librm_video.so\`，可直接使用 \`tools/package-ubuntu.sh\` 进行两阶段构建（Stage 1 编译 \`librm_video.so\` + Stage 2 导出打包），生成即装即用的 \`.deb\` 与 \`.tar.gz\`。

## 场景一：如果你已经安装过之前的 .deb（如 v${VERSION}），只需重编替换图传库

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
    shopt -s nullglob
    artifacts=( *.deb *.tar.gz )
    if [[ ${#artifacts[@]} -gt 0 ]]; then
        sha256sum "${artifacts[@]}" > SHA256SUMS.txt
    fi
)

echo "=== Build kit packaging complete ==="
ls -lh "$OUTPUT_DIR"
cat "$OUTPUT_DIR/SHA256SUMS.txt"
