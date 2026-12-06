#!/usr/bin/env bash
set -euo pipefail

VERSION="0.1.0"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR=""

usage() {
    cat <<'EOF'
Usage: package-ubuntu.sh [--version <ver>] [--output-dir <dir>]

Builds self-contained native Ubuntu 24.04 x86_64 installers (.deb and .tar.gz)
for RoboMaster Custom Client RM27.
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

"$DOTNET_BIN" restore "$BUILD_REPO/RmClient.sln"
"$GODOT_BIN" --headless --path "$BUILD_REPO/src/RmClient.App" --import
"$GODOT_BIN" --headless --path "$BUILD_REPO/src/RmClient.App" --export-release "Linux" "$APP_STAGE/RmClient.x86_64"

if [[ ! -f "$APP_STAGE/librm_video.so" ]]; then
    cp "$BUILD_REPO/src/RmClient.App/addons/rm_video/bin/librm_video.so" "$APP_STAGE/librm_video.so"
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

echo "=== [4/6] Running isolated self-contained headless self-test ==="
TMP_HOME="$(mktemp -d)"
trap 'rm -rf "$TMP_HOME"' EXIT
env -i \
    HOME="$TMP_HOME" \
    PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin" \
    "$APP_STAGE/RmClient.x86_64" --headless -- --static-demo --self-test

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
if [[ $EUID -eq 0 && -n "${SUDO_USER:-}" ]]; then
    SUDO_HOME="$(getent passwd "$SUDO_USER" | cut -d: -f6)"
    HOME="$SUDO_HOME" "$BIN_DIR/rm-client" --headless -- --static-demo --self-test
else
    "$BIN_DIR/rm-client" --headless -- --static-demo --self-test
fi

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
