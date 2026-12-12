#!/usr/bin/env bash
# Shared by the Ubuntu package builder and the installers shipped in each bundle.

runtime_packages=(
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
    libstdc++6
    zlib1g
    ca-certificates
)
runtime_alternatives=(
    'libasound2t64 | libasound2'
    'libicu74 | libicu72 | libicu70'
    'libssl3t64 | libssl3'
)
optional_video_packages=(intel-media-va-driver mesa-va-drivers vainfo)

deb_package_list() {
    local IFS=,
    printf '%s' "$*"
}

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

    "${apt_prefix[@]}" apt-get update
    local packages=("$@" "${runtime_packages[@]}" desktop-file-utils hicolor-icon-theme)
    local group candidate
    local -a candidates
    for group in "${runtime_alternatives[@]}"; do
        read -r -a candidates <<< "${group// | / }"
        for candidate in "${candidates[@]}"; do
            if apt-cache show "$candidate" >/dev/null 2>&1; then
                packages+=("$candidate")
                break
            fi
        done
    done
    "${apt_prefix[@]}" env DEBIAN_FRONTEND=noninteractive apt-get install -y "${packages[@]}"
    echo "=== Installing optional VA-API hardware decode drivers (best-effort) ==="
    "${apt_prefix[@]}" env DEBIAN_FRONTEND=noninteractive apt-get install -y "${optional_video_packages[@]}" || true
}

set_install_paths() {
    if [[ $1 -eq 1 ]]; then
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
}

write_launcher() {
    printf '#!/usr/bin/env bash\nexec %q "$@"\n' "$1"
}

write_desktop_entry() {
    cat <<DESKTOP
[Desktop Entry]
Type=Application
Name=RoboMaster Custom Client RM27
Comment=RoboMaster RM27 Custom Client (Godot 4.7.2 .NET 8)
Exec="$1" %U
Icon=customclient-rm27
Terminal=false
Categories=Utility;Game;
StartupNotify=true
DESKTOP
}

install_client() {
    local bundle_dir="$1"
    rm -rf "$INSTALL_APP_DIR"
    mkdir -p "$INSTALL_APP_DIR" "$BIN_DIR" "$DESKTOP_DIR" "$ICON_DIR"
    cp -a "$bundle_dir/app/." "$INSTALL_APP_DIR/"
    chmod +x "$INSTALL_APP_DIR/RmClient.x86_64"
    write_launcher "$INSTALL_APP_DIR/RmClient.x86_64" > "$BIN_DIR/rm-client"
    chmod +x "$BIN_DIR/rm-client"
    cp "$bundle_dir/assets/customclient-rm27.svg" "$ICON_DIR/customclient-rm27.svg"
    write_desktop_entry "$BIN_DIR/rm-client" > "$DESKTOP_DIR/customclient-rm27.desktop"
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$DESKTOP_DIR" >/dev/null 2>&1 || true
    fi
    if command -v gtk-update-icon-cache >/dev/null 2>&1; then
        gtk-update-icon-cache -f -t "$(dirname "$(dirname "$ICON_DIR")")" >/dev/null 2>&1 || true
    fi
}

verify_install() {
    if [[ $EUID -eq 0 && -n "${SUDO_USER:-}" ]]; then
        local user_home
        user_home="$(getent passwd "$SUDO_USER" | cut -d: -f6)"
        HOME="$user_home" "$1" --headless -- --static-demo --self-test
    else
        "$1" --headless -- --static-demo --self-test
    fi
}
