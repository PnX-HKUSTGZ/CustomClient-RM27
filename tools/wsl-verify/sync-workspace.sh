#!/usr/bin/env bash
# Incrementally mirrors the Windows/host repository into native Linux ext4 ($LINUX_REPO_DIR)
# while excluding build caches (bin/, obj/, .godot/) so Windows and Linux builds never collide.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=env.sh
source "$HERE/env.sh"

echo "=== Syncing workspace to native ext4: $REPO_ROOT -> $LINUX_REPO_DIR ==="

if command -v rsync >/dev/null 2>&1; then
    rsync -a --delete \
        --include 'src/RmClient.App/addons/rm_video/bin/' \
        --include 'src/RmClient.App/addons/rm_video/bin/**' \
        --exclude '/src/RmClient.Native/' \
        --exclude '/build/' \
        --exclude '/artifacts/' \
        --exclude '/.git/' \
        --exclude '/.zcode/' \
        --exclude '/archive/' \
        --exclude '/references/' \
        --exclude '/vendor/' \
        --exclude '/config/' \
        --exclude '/artifacts/' \
        --exclude '/TestResults/' \
        --exclude '**/bin/' \
        --exclude '**/obj/' \
        --exclude '**/.godot/' \
        "$REPO_ROOT/" "$LINUX_REPO_DIR/"
else
    python3 - "$REPO_ROOT" "$LINUX_REPO_DIR" <<'PY'
import os, shutil, sys

src_root = os.path.abspath(sys.argv[1])
dst_root = os.path.abspath(sys.argv[2])

top_excludes = {".git", "build", ".zcode", "archive", "references", "vendor", "config", "artifacts", "TestResults"}
dir_excludes = {"bin", "obj", ".godot"}

def should_exclude_dir(rel_path: str, name: str) -> bool:
    parts = rel_path.replace("\\", "/").split("/") if rel_path != "." else []
    if parts == ["src"] and name == "RmClient.Native":
        return True
    if not parts and name in top_excludes:
        return True
    if len(parts) == 1 and parts[0] in top_excludes:
        return True
    if name in dir_excludes:
        # Keep addons/rm_video/bin
        full_rel = f"{rel_path}/{name}".replace("\\", "/")
        if full_rel.startswith("./"):
            full_rel = full_rel[2:]
        if full_rel == "src/RmClient.App/addons/rm_video/bin":
            return False
        return True
    return False

expected_files = set()
expected_dirs = set()

for root, dirs, files in os.walk(src_root):
    rel = os.path.relpath(root, src_root)
    kept_dirs = []
    for d in dirs:
        if rel == "." and d in top_excludes:
            continue
        if should_exclude_dir(rel, d):
            continue
        kept_dirs.append(d)
        d_rel = d if rel == "." else os.path.join(rel, d)
        expected_dirs.add(d_rel)
        os.makedirs(os.path.join(dst_root, d_rel), exist_ok=True)
    dirs[:] = kept_dirs

    for f in files:
        f_rel = f if rel == "." else os.path.join(rel, f)
        expected_files.add(f_rel)
        sp = os.path.join(root, f)
        dp = os.path.join(dst_root, f_rel)
        need_copy = True
        if os.path.exists(dp):
            ss = os.stat(sp)
            ds = os.stat(dp)
            if ss.st_size == ds.st_size and int(ss.st_mtime) == int(ds.st_mtime):
                need_copy = False
        if need_copy:
            os.makedirs(os.path.dirname(dp), exist_ok=True)
            shutil.copy2(sp, dp)

removed = 0
for root, dirs, files in os.walk(dst_root, topdown=False):
    rel = os.path.relpath(root, dst_root)
    if rel != ".":
        norm = rel.replace("\\", "/")
        # Never wipe Linux-side build outputs (bin/obj/.godot) inside LINUX_REPO_DIR
        if any(seg in ("bin", "obj", ".godot") for seg in norm.split("/")):
            if norm != "src/RmClient.App/addons/rm_video/bin":
                continue
    for f in files:
        f_rel = f if rel == "." else os.path.join(rel, f)
        if f_rel not in expected_files:
            os.remove(os.path.join(root, f))
            removed += 1
    for d in dirs:
        d_rel = d if rel == "." else os.path.join(rel, d)
        norm_d = d_rel.replace("\\", "/")
        if any(seg in ("bin", "obj", ".godot") for seg in norm_d.split("/")):
            if norm_d != "src/RmClient.App/addons/rm_video/bin":
                continue
        if d_rel not in expected_dirs:
            shutil.rmtree(os.path.join(root, d), ignore_errors=True)

print(f"Synced {len(expected_files)} files (pruned {removed} stale files).")
PY
fi

SO_PATH="$LINUX_REPO_DIR/src/RmClient.App/addons/rm_video/bin/librm_video.so"
if [[ ! -f "$SO_PATH" ]]; then
    echo "Missing synced GDExtension library: $SO_PATH" >&2
    exit 1
fi
chmod +x "$SO_PATH"
if ldd "$SO_PATH" 2>&1 | grep -q "not found"; then
    echo "Unresolved shared library dependencies in $SO_PATH:" >&2
    ldd "$SO_PATH" >&2
    exit 1
fi
find "$LINUX_REPO_DIR/tools/wsl-verify" -maxdepth 2 -name '*.sh' -exec chmod +x {} + 2>/dev/null || true
