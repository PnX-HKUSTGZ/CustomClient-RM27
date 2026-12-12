#!/usr/bin/env bash
set -euo pipefail

VERSION="0.1.1"
RM_UDP_STREAMER_COMMIT="1bbcfaa9e503d32b7279c2d7a409e987eda12236"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR=""
SKIP_NATIVE=0
JOBS="$(nproc 2>/dev/null || echo 4)"

usage() {
    cat <<'EOF'
Usage: package-ubuntu.sh [--version <ver>] [--output-dir <dir>] [--skip-native] [--jobs <N>]

Two-stage native Ubuntu 24.04 x86_64 packager for RoboMaster Custom Client RM27:
  Stage 1: Build rm_video native library (librm_video.so) from native/rm_video
           (if present) or auto-fetched rm_udp_streamer source.
  Stage 2: Integrate librm_video.so into the staged Godot project, export
           self-contained Linux x86_64 binaries, run headless self-test, and
           package .tar.gz and .deb installers.

Options:
  --version <ver>     Release version string (default: 0.1.1)
  --output-dir <dir>  Output directory (default: artifacts/release-v<ver>)
  --skip-native       Skip Stage 1 and reuse existing addons/rm_video/bin/librm_video.so
  --jobs <N>          Parallel compile jobs for Stage 1 (default: nproc)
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
        --skip-native)
            SKIP_NATIVE=1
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

if [[ -z "$OUTPUT_DIR" ]]; then
    OUTPUT_DIR="$REPO_ROOT/artifacts/release-v$VERSION"
fi

if [[ -f "$HOME/.local/rm27/env.sh" ]]; then
    # shellcheck source=/dev/null
    source "$HOME/.local/rm27/env.sh"
fi

resolve_dotnet() {
    if [[ -n "${DOTNET_ROOT:-}" && -x "$DOTNET_ROOT/dotnet" ]]; then
        echo "$DOTNET_ROOT/dotnet"
        return 0
    fi
    if command -v dotnet >/dev/null 2>&1; then
        command -v dotnet
        return 0
    fi
    return 1
}

resolve_godot() {
    if [[ -n "${GODOT_LINUX_BIN:-}" && -x "$GODOT_LINUX_BIN" ]]; then
        echo "$GODOT_LINUX_BIN"
        return 0
    fi
    if [[ -x "$HOME/.local/rm27/bin/godot-rm27" ]]; then
        readlink -f "$HOME/.local/rm27/bin/godot-rm27"
        return 0
    fi
    if command -v godot >/dev/null 2>&1; then
        command -v godot
        return 0
    fi
    return 1
}

DOTNET_BIN="$(resolve_dotnet || true)"
GODOT_BIN="$(resolve_godot || true)"
if [[ -z "$DOTNET_BIN" || -z "$GODOT_BIN" ]]; then
    echo "Error: Linux dotnet 8 SDK or Godot 4.7.2 Mono binary not found." >&2
    exit 1
fi

for cmd in rsync unzip dpkg-deb sha256sum; do
    if ! command -v "$cmd" >/dev/null 2>&1; then
        echo "Error: Required build tool '$cmd' is missing. Install it via apt first." >&2
        exit 1
    fi
done

CACHE_ROOT="$HOME/.cache/rm27-release-build"
BUILD_REPO="$CACHE_ROOT/repo"
STAGE_ROOT="$CACHE_ROOT/stage-v$VERSION"
APP_STAGE="$STAGE_ROOT/app"
TEMPLATES_DIR="$HOME/.local/share/godot/export_templates/4.7.2.stable.mono"
TPZ_PATH="$CACHE_ROOT/Godot_v4.7.2-stable_mono_export_templates.tpz"
TPZ_URL="https://github.com/godotengine/godot/releases/download/4.7.2-stable/Godot_v4.7.2-stable_mono_export_templates.tpz"

mkdir -p "$CACHE_ROOT" "$TEMPLATES_DIR" "$OUTPUT_DIR"

# ---------------------------------------------------------------------------
# Stage 1: Native rm_video (librm_video.so)
# ---------------------------------------------------------------------------
PREBUILT_SO="$REPO_ROOT/src/RmClient.App/addons/rm_video/bin/librm_video.so"
NATIVE_SO_PATH=""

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

resolve_native_source() {
    if [[ -f "$REPO_ROOT/native/rm_video/CMakeLists.txt" ]]; then
        echo "$REPO_ROOT/native/rm_video"
        return 0
    fi
    if [[ -f "$REPO_ROOT/native/rm_video/native/CMakeLists.txt" ]]; then
        echo "$REPO_ROOT/native/rm_video/native"
        return 0
    fi

    local upstream_dir="$CACHE_ROOT/rm_udp_streamer"
    local upstream_url="https://github.com/PnX-HKUSTGZ/rm_udp_streamer.git"
    echo "Local native/rm_video not found; fetching rm_udp_streamer from $upstream_url..." >&2
    if [[ -d "$upstream_dir/.git" ]]; then
        git -C "$upstream_dir" fetch --depth 1 origin "$RM_UDP_STREAMER_COMMIT" >&2 || git -C "$upstream_dir" fetch origin >&2
        git -C "$upstream_dir" checkout --force "$RM_UDP_STREAMER_COMMIT" >&2
    else
        rm -rf "$upstream_dir"
        git clone "$upstream_url" "$upstream_dir" >&2
        git -C "$upstream_dir" checkout --force "$RM_UDP_STREAMER_COMMIT" >&2
    fi

    if [[ ! -f "$upstream_dir/native/CMakeLists.txt" ]]; then
        echo "Error: Missing native/CMakeLists.txt in $upstream_dir" >&2
        return 1
    fi
    echo "$upstream_dir/native"
}

build_native_rm_video() {
    for cmd in git cmake make gcc g++ pkg-config nasm; do
        if ! command -v "$cmd" >/dev/null 2>&1; then
            echo "Error: Stage 1 build tool '$cmd' is missing. Install build dependencies or pass --skip-native." >&2
            exit 1
        fi
    done

    local native_src_dir
    native_src_dir="$(resolve_native_source)"
    echo "Using native rm_video source: $native_src_dir"

    local native_cache="$CACHE_ROOT/native-build"
    local deps_src="$native_cache/src"
    local deps_build="$native_cache/build"
    local nvcodec_prefix="$native_cache/nvcodec-install"
    local ffmpeg_prefix="$native_cache/ffmpeg-install"
    local rm_video_stage="$native_cache/rm_video_src"
    local out_dir="$native_cache/out"

    mkdir -p "$deps_src" "$deps_build" "$rm_video_stage/native" "$out_dir"

    local nvcodec_url="https://github.com/FFmpeg/nv-codec-headers.git"
    local nvcodec_commit="f2053071ea93137255b6dcf42e9b4c9e0965a44e"
    local ffmpeg_url="https://github.com/FFmpeg/FFmpeg.git"
    local ffmpeg_commit="1041abdc962f4cc4f394aa8de9dc5236c0c3b9e7"
    local godot_cpp_url="https://github.com/godotengine/godot-cpp.git"
    local godot_cpp_commit="e83fd0904c13356ed1d4c3d09f8bb9132bdc6b77"

    local nvcodec_src="$deps_src/nv-codec-headers"
    local ffmpeg_src="$deps_src/ffmpeg"
    local godot_cpp_src="$deps_src/godot-cpp"

    fetch_git_commit "$nvcodec_url" "$nvcodec_commit" "$nvcodec_src" "nv-codec-headers"
    fetch_git_commit "$ffmpeg_url" "$ffmpeg_commit" "$ffmpeg_src" "FFmpeg"
    fetch_git_commit "$godot_cpp_url" "$godot_cpp_commit" "$godot_cpp_src" "godot-cpp"

    if [[ ! -f "$ffmpeg_prefix/lib/libavcodec.a" || ! -f "$ffmpeg_prefix/lib/pkgconfig/libavutil.pc" ]]; then
        echo "Building static LGPL FFmpeg (with VA-API / DRM / NVDEC)..."
        make -C "$nvcodec_src" install PREFIX="$nvcodec_prefix"

        rm -rf "$deps_build/ffmpeg"
        mkdir -p "$deps_build/ffmpeg"
        (
            cd "$deps_build/ffmpeg"
            export PKG_CONFIG_PATH="$nvcodec_prefix/lib/pkgconfig${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
            "$ffmpeg_src/configure" \
                --prefix="$ffmpeg_prefix" \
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
        echo "[ok] Reusing existing static FFmpeg build in $ffmpeg_prefix"
    fi

    rsync -a --delete \
        --exclude ".git" \
        --exclude "build" \
        --exclude ".gdignore" \
        "$native_src_dir/" "$rm_video_stage/native/"

    rm -rf "$deps_build/rm_video" "$rm_video_stage/addons"
    cmake -S "$rm_video_stage/native" -B "$deps_build/rm_video" \
        -DCMAKE_BUILD_TYPE=Release \
        -DFFMPEG_ROOT="$ffmpeg_prefix" \
        -DGODOT_CPP_DIR="$godot_cpp_src"
    cmake --build "$deps_build/rm_video" -j"$JOBS"

    local built_so="$rm_video_stage/addons/rm_video/bin/librm_video.so"
    if [[ ! -f "$built_so" ]]; then
        built_so="$(find "$rm_video_stage" "$deps_build/rm_video" -name "librm_video.so" -type f | head -n 1 || true)"
    fi
    if [[ -z "$built_so" || ! -f "$built_so" ]]; then
        echo "Error: Compiled librm_video.so not found after Stage 1 build." >&2
        exit 1
    fi

    cp -f "$built_so" "$out_dir/librm_video.so"
    chmod 0644 "$out_dir/librm_video.so"
    echo "Stage 1 built $out_dir/librm_video.so:"
    ldd "$out_dir/librm_video.so"
    if ldd "$out_dir/librm_video.so" 2>&1 | grep -q "not found"; then
        echo "Error: Unresolved shared library dependencies in $out_dir/librm_video.so" >&2
        exit 1
    fi

    NATIVE_SO_PATH="$out_dir/librm_video.so"
}

if [[ $SKIP_NATIVE -eq 1 ]]; then
    echo "=== Stage 1: Skipping native librm_video.so build (--skip-native) ==="
    if [[ ! -f "$PREBUILT_SO" ]]; then
        echo "Error: --skip-native specified, but $PREBUILT_SO was not found." >&2
        exit 1
    fi
    NATIVE_SO_PATH="$PREBUILT_SO"
    echo "Reusing existing native library: $NATIVE_SO_PATH"
else
    echo "=== Stage 1: Building native rm_video (librm_video.so) ==="
    build_native_rm_video
fi

echo "=== Stage 2: Integrating librm_video.so and exporting Linux x86_64 packages ==="

if [[ ! -x "$TEMPLATES_DIR/linux_release.x86_64" ]]; then
    echo "=== [1/6] Preparing Godot 4.7.2 Mono Linux export templates ==="
    if [[ ! -s "$TPZ_PATH" ]]; then
        if command -v curl >/dev/null 2>&1; then
            curl -fL --retry 3 -o "$TPZ_PATH.part" "$TPZ_URL"
            mv "$TPZ_PATH.part" "$TPZ_PATH"
        elif command -v wget >/dev/null 2>&1; then
            wget -O "$TPZ_PATH.part" "$TPZ_URL"
            mv "$TPZ_PATH.part" "$TPZ_PATH"
        else
            echo "Error: Neither curl nor wget is available to download Godot export templates." >&2
            exit 1
        fi
    fi
    unzip -oq -j "$TPZ_PATH" \
        "templates/linux_release.x86_64" \
        "templates/linux_debug.x86_64" \
        "templates/version.txt" \
        -d "$TEMPLATES_DIR"
    chmod +x "$TEMPLATES_DIR/linux_release.x86_64" "$TEMPLATES_DIR/linux_debug.x86_64"
else
    echo "=== [1/6] Godot 4.7.2 Mono Linux export templates already present ==="
fi

echo "=== [2/6] Syncing repository to Linux build workspace ==="
mkdir -p "$BUILD_REPO"
rsync -a --delete \
    --include 'src/RmClient.App/addons/rm_video/bin/' \
    --include 'src/RmClient.App/addons/rm_video/bin/**' \
    --exclude '/.git/' \
    --exclude '/artifacts/' \
    --exclude '/vendor/' \
    --exclude '/references/' \
    --exclude '/archive/' \
    --exclude '/config/' \
    --exclude '/TestResults/' \
    --exclude '**/bin/' \
    --exclude '**/obj/' \
    --exclude '**/.godot/' \
    "$REPO_ROOT/" "$BUILD_REPO/"

mkdir -p "$BUILD_REPO/src/RmClient.App/addons/rm_video/bin"
cp -f "$NATIVE_SO_PATH" "$BUILD_REPO/src/RmClient.App/addons/rm_video/bin/librm_video.so"
chmod 0644 "$BUILD_REPO/src/RmClient.App/addons/rm_video/bin/librm_video.so"

if ! grep -q '^project/solution_directory=' "$BUILD_REPO/src/RmClient.App/project.godot"; then
    sed -i 's|^project/assembly_name="RmClient.App"|project/assembly_name="RmClient.App"\nproject/solution_directory="../.."|' \
        "$BUILD_REPO/src/RmClient.App/project.godot"
fi

cat > "$BUILD_REPO/src/RmClient.App/export_presets.cfg" <<'EOF'
[preset.0]

name="Linux"
platform="Linux"
runnable=true
advanced_options=false
dedicated_server=false
custom_features=""
export_filter="all_resources"
include_filter=""
exclude_filter=""
export_path=""
patches=PackedStringArray()
encryption_include_filters=""
encryption_exclude_filters=""
seed=0
encrypt_pck=false
encrypt_directory=false
script_export_mode=2

[preset.0.options]

custom_template/debug=""
custom_template/release=""
debug/export_console_wrapper=0
binary_format/embed_pck=false
texture_format/s3tc_bptc=true
texture_format/etc2_astc=false
binary_format/architecture="x86_64"
dotnet/embed_build_outputs=false
EOF

echo "=== [3/6] Restoring .NET packages, importing assets, and exporting Linux x86_64 release ==="
rm -rf "$STAGE_ROOT"
mkdir -p "$APP_STAGE"

"$DOTNET_BIN" build "$BUILD_REPO/src/RmClient.App/RmClient.App.csproj" --verbosity minimal
"$GODOT_BIN" --headless --path "$BUILD_REPO/src/RmClient.App" --import
"$GODOT_BIN" --headless --path "$BUILD_REPO/src/RmClient.App" --export-release "Linux" "$APP_STAGE/RmClient.x86_64"

cp -f "$BUILD_REPO/src/RmClient.App/addons/rm_video/bin/librm_video.so" "$APP_STAGE/librm_video.so"
if [[ -d "$BUILD_REPO/src/RmClient.App/addons/rm_video/redistribution" ]]; then
    mkdir -p "$APP_STAGE/redistribution"
    cp -a "$BUILD_REPO/src/RmClient.App/addons/rm_video/redistribution/." "$APP_STAGE/redistribution/"
    if [[ ! -f "$APP_STAGE/redistribution/native-ubuntu2404-intel-x86_64.zip" ]]; then
        echo "Warning: Native redistribution archive 'native-ubuntu2404-intel-x86_64.zip' is missing from addons/rm_video/redistribution/." >&2
    fi
fi

for required in \
    "$APP_STAGE/RmClient.x86_64" \
    "$APP_STAGE/RmClient.pck" \
    "$APP_STAGE/librm_video.so" \
    "$APP_STAGE/data_RmClient.App_linuxbsd_x86_64/RmClient.App.dll" \
    "$APP_STAGE/data_RmClient.App_linuxbsd_x86_64/libcoreclr.so"; do
    if [[ ! -e "$required" ]]; then
        echo "Error: Missing expected exported file: $required" >&2
        exit 1
    fi
done

chmod +x "$APP_STAGE/RmClient.x86_64"

# shellcheck source=ubuntu-build-fingerprint.sh
source "$SCRIPT_DIR/ubuntu-build-fingerprint.sh"

echo "=== [4/6] Running isolated self-contained headless self-test ==="
TMP_HOME="$(mktemp -d)"
trap 'rm -rf "$TMP_HOME"' EXIT
run_stage_selftest() {
    env -i \
        HOME="$TMP_HOME" \
        PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin" \
        "$APP_STAGE/RmClient.x86_64" --headless -- --static-demo --self-test
}
if command -v timeout >/dev/null 2>&1; then
    if timeout --kill-after=10s 60s bash -c '
        env -i HOME="$1" PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin" \
            "$2" --headless -- --static-demo --self-test
    ' _ "$TMP_HOME" "$APP_STAGE/RmClient.x86_64"; then
        :
    else
        rc=$?
        if [[ $rc -eq 124 || $rc -eq 137 ]]; then
            echo "Error: Headless self-test timed out after 60s." >&2
        fi
        exit "$rc"
    fi
else
    run_stage_selftest
fi

compute_build_fingerprint > "$APP_STAGE/.build-fingerprint"

echo "=== [5/6] Building native Ubuntu .tar.gz one-click bundle ==="
TAR_DIR_NAME="CustomClient-RM27-v${VERSION}-ubuntu24.04-x86_64"
TAR_STAGE="$STAGE_ROOT/$TAR_DIR_NAME"
mkdir -p "$TAR_STAGE/assets"
cp -a "$APP_STAGE" "$TAR_STAGE/app"
cp "$BUILD_REPO/src/RmClient.App/assets/icon.svg" "$TAR_STAGE/assets/customclient-rm27.svg"

cat > "$TAR_STAGE/run.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec "$HERE/app/RmClient.x86_64" "$@"
EOF
chmod +x "$TAR_STAGE/run.sh"

cat > "$TAR_STAGE/install.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
USER_MODE=0
NO_APT=0

usage() {
    cat <<'USAGE'
RoboMaster Custom Client RM27 - Native Ubuntu 24.04 x86_64 One-Click Installer

Usage:
  sudo ./install.sh          System-wide install (/opt/customclient-rm27 + /usr/local/bin/rm-client)
  ./install.sh --user        User-local install (~/.local/share/customclient-rm27 + ~/.local/bin/rm-client)
  ./install.sh --no-apt      Skip apt dependency installation
USAGE
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --user)
            USER_MODE=1
            shift
            ;;
        --no-apt)
            NO_APT=1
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

if [[ $USER_MODE -eq 0 && $EUID -ne 0 ]]; then
    echo "Please run system-wide install with sudo: sudo ./install.sh" >&2
    echo "Or install for current user only: ./install.sh --user" >&2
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

    echo "=== [1/3] Installing Ubuntu runtime dependencies via apt ==="
    "${apt_prefix[@]}" apt-get update

    local pkgs=(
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
        intel-media-va-driver mesa-va-drivers vainfo || true
}

if [[ $NO_APT -eq 0 ]]; then
    install_apt_deps
else
    echo "=== [1/3] Skipping apt dependency installation (--no-apt) ==="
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

echo "=== [2/3] Installing application files to $INSTALL_APP_DIR ==="
rm -rf "$INSTALL_APP_DIR"
mkdir -p "$INSTALL_APP_DIR" "$BIN_DIR" "$DESKTOP_DIR" "$ICON_DIR"
cp -a "$HERE/app/." "$INSTALL_APP_DIR/"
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

echo "=== [3/3] Verifying installed binary with headless self-test ==="
SELFTEST_HOME="$(mktemp -d)"
if command -v timeout >/dev/null 2>&1; then
    if HOME="$SELFTEST_HOME" timeout --kill-after=10s 60s "$BIN_DIR/rm-client" --headless -- --static-demo --self-test; then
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
    HOME="$SELFTEST_HOME" "$BIN_DIR/rm-client" --headless -- --static-demo --self-test
fi
rm -rf "$SELFTEST_HOME"

echo ""
echo "Installation complete!"
echo "  Launch via terminal: rm-client"
echo "  Demo mode:           rm-client -- --static-demo"
echo "  Or open 'RoboMaster Custom Client RM27' from your desktop app launcher."
if [[ $USER_MODE -eq 1 && ":$PATH:" != *":$BIN_DIR:"* ]]; then
    echo "  Note: Add '$BIN_DIR' to your PATH to run 'rm-client' directly."
fi
EOF
chmod +x "$TAR_STAGE/install.sh"

cat > "$TAR_STAGE/uninstall.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail

if [[ "${1:-}" == "--user" ]]; then
    rm -rf "$HOME/.local/share/customclient-rm27"
    rm -f "$HOME/.local/bin/rm-client"
    rm -f "$HOME/.local/share/applications/customclient-rm27.desktop"
    rm -f "$HOME/.local/share/icons/hicolor/scalable/apps/customclient-rm27.svg"
    echo "Removed user-local CustomClient RM27 installation."
else
    if [[ $EUID -ne 0 ]]; then
        echo "Please run system-wide uninstall with sudo: sudo ./uninstall.sh" >&2
        exit 1
    fi
    rm -rf /opt/customclient-rm27
    rm -f /usr/local/bin/rm-client
    rm -f /usr/share/applications/customclient-rm27.desktop
    rm -f /usr/share/icons/hicolor/scalable/apps/customclient-rm27.svg
    echo "Removed system-wide CustomClient RM27 installation."
fi
EOF
chmod +x "$TAR_STAGE/uninstall.sh"

cat > "$TAR_STAGE/README-UBUNTU.md" <<EOF
# RoboMaster Custom Client RM27 - 原生 Ubuntu 24.04 x86_64 安装包 (v${VERSION})

本压缩包已内置自包含的 Godot 4.7.2 Mono 与 .NET 8 运行时及 \`librm_video.so\`，目标 Ubuntu 机器**无需提前安装 Godot 或 .NET SDK**。

## 一键安装

\`\`\`bash
sudo ./install.sh
\`\`\`

如果仅安装到当前用户目录（不写入 \`/opt\`）：

\`\`\`bash
./install.sh --user
\`\`\`

安装脚本会自动通过 \`apt-get\` 安装所需的图形、窗口、音频、.NET 运行库以及 VA-API 硬件解码依赖（\`libva2\`、\`libva-drm2\`、\`libdrm2\`、\`intel-media-va-driver\`、\`mesa-va-drivers\` 等）。

## 启动方式

* 终端命令：\`rm-client\`
* 静态演示模式：\`rm-client -- --static-demo\`
* 指定图传端口：\`rm-client -- --video-port=3334\`
* 桌面应用菜单：搜索 **RoboMaster Custom Client RM27**

## 硬件解码说明

* 内置 \`librm_video.so\` 已在 **Intel N250 + Ubuntu 24.04 x86_64** 环境实测通过。
* 若在 AMD 等其他 GPU 平台遇到硬解问题，可通过 \`--no-video\` 或设置面板切换解码策略。
EOF

TAR_OUT="$OUTPUT_DIR/${TAR_DIR_NAME}.tar.gz"
tar -C "$STAGE_ROOT" -czf "$TAR_OUT" "$TAR_DIR_NAME"

echo "=== [6/6] Building native Ubuntu .deb package ==="
DEB_NAME="customclient-rm27_${VERSION}_amd64.deb"
DEB_STAGE="$STAGE_ROOT/deb-pkg"
mkdir -p \
    "$DEB_STAGE/DEBIAN" \
    "$DEB_STAGE/opt/customclient-rm27" \
    "$DEB_STAGE/usr/bin" \
    "$DEB_STAGE/usr/share/applications" \
    "$DEB_STAGE/usr/share/icons/hicolor/scalable/apps"

cp -a "$APP_STAGE/." "$DEB_STAGE/opt/customclient-rm27/"
chmod +x "$DEB_STAGE/opt/customclient-rm27/RmClient.x86_64"

cat > "$DEB_STAGE/usr/bin/rm-client" <<'EOF'
#!/usr/bin/env bash
exec /opt/customclient-rm27/RmClient.x86_64 "$@"
EOF
chmod +x "$DEB_STAGE/usr/bin/rm-client"

cp "$BUILD_REPO/src/RmClient.App/assets/icon.svg" \
    "$DEB_STAGE/usr/share/icons/hicolor/scalable/apps/customclient-rm27.svg"

cat > "$DEB_STAGE/usr/share/applications/customclient-rm27.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=RoboMaster Custom Client RM27
Comment=RoboMaster RM27 Custom Client (Godot 4.7.2 .NET 8)
Exec=/usr/bin/rm-client %U
Icon=customclient-rm27
Terminal=false
Categories=Utility;Game;
StartupNotify=true
EOF

INSTALLED_SIZE_KB="$(du -sk "$DEB_STAGE/opt" "$DEB_STAGE/usr" | awk '{s+=$1} END {print s}')"

cat > "$DEB_STAGE/DEBIAN/control" <<EOF
Package: customclient-rm27
Version: ${VERSION}
Section: utils
Priority: optional
Architecture: amd64
Installed-Size: ${INSTALLED_SIZE_KB}
Maintainer: PnX-HKUSTGZ <noreply@github.com>
Homepage: https://github.com/PnX-HKUSTGZ/CustomClient-RM27
Depends: libc6, libstdc++6, zlib1g, ca-certificates, libva2, libva-drm2, libdrm2, libgl1, libegl1, libglu1-mesa, libx11-6, libxcursor1, libxinerama1, libxi6, libxrandr2, libxext6, libxrender1, libwayland-client0, libxkbcommon0, libpulse0, libfontconfig1, libdbus-1-3, libasound2t64 | libasound2, libicu74 | libicu72 | libicu70, libssl3t64 | libssl3
Recommends: intel-media-va-driver, mesa-va-drivers, vainfo
Description: RoboMaster RM27 Custom Client for Ubuntu 24.04 x86_64
 Self-contained Godot 4.7.2 .NET 8 RoboMaster RM27 custom client with native
 HEVC UDP video receiver (librm_video.so). No pre-installed Godot or .NET SDK required.
EOF

cat > "$DEB_STAGE/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -f -t /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi
EOF
chmod 0755 "$DEB_STAGE/DEBIAN/postinst"

cat > "$DEB_STAGE/DEBIAN/postrm" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -f -t /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi
EOF
chmod 0755 "$DEB_STAGE/DEBIAN/postrm"

DEB_OUT="$OUTPUT_DIR/$DEB_NAME"
dpkg-deb --build --root-owner-group "$DEB_STAGE" "$DEB_OUT"

(
    cd "$OUTPUT_DIR"
    sha256sum "$DEB_NAME" "${TAR_DIR_NAME}.tar.gz" > SHA256SUMS.txt
)

echo "=== Package build complete ==="
ls -lh "$OUTPUT_DIR"
cat "$OUTPUT_DIR/SHA256SUMS.txt"
