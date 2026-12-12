#!/usr/bin/env bash
# Both Ubuntu packages must invalidate their shared export on the same inputs.
compute_build_fingerprint() (
    cd "$REPO_ROOT" || exit 1
    local inputs=(src proto RmClient.sln Directory.Build.props tools/native/GodotExtensionDiscovery.targets
        tools/ubuntu-build-fingerprint.sh tools/package-ubuntu.sh tools/package-ubuntu-build-kit.sh)
    {
        printf 'version=%s\n' "$VERSION"
        if command -v git >/dev/null 2>&1 && git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
            git rev-parse HEAD
            git status --porcelain --untracked-files=all -- "${inputs[@]}"
            git diff --binary HEAD -- "${inputs[@]}"
            git ls-files --others --exclude-standard -z -- "${inputs[@]}" | xargs -0 -r sha256sum
        else
            find "${inputs[@]}" -type f ! -path '*/obj/*' ! -path '*/.godot/*' \
                \( ! -path '*/bin/*' -o -path '*/addons/rm_video/bin/*' \) -print0 \
                | LC_ALL=C sort -z | xargs -0 -r sha256sum
        fi
    } | sha256sum | awk '{print $1}'
)
