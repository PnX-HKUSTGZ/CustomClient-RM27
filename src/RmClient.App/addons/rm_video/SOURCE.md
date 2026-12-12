# rm_video Native GDExtension Provenance

- Upstream repository: https://github.com/PnX-HKUSTGZ/rm_udp_streamer
- Upstream commit: `1bbcfaa9e503d32b7279c2d7a409e987eda12236` (2026-11-17, upstream repository snapshot); `prebuilt.json` `runtime_source_commit` (`136681794a862d9086ec196590fc886491d55c4d`) records the corresponding runtime build source commit, and `prebuilt.json` is the single authoritative manifest for binaries and provenance.
- Included files: `addons/rm_video/` verbatim (`bin/rm_video.dll`, `bin/librm_video.so`, `rm_video.gdextension`, LGPL compliance artifacts in `redistribution/`)
- Verified SHA256 (copied 2026-11-23): `bin/rm_video.dll` (`1a8788fe...b93e7`), `bin/librm_video.so` (`5e75ed63...797e`) matching `prebuilt.json`
- Registered native classes: `RmVideoSession` (UDP receive, reassembly, HEVC decode on native threads), `RmVideoSurface` (aspect-preserving presentation Control, CPU upload or CUDA/OpenGL bridge)
- Wrapped exclusively by `scripts/Video/VideoLink.cs`; do not modify native binaries directly.
- FFmpeg is statically linked under LGPL-2.1-or-later; keep `redistribution/` alongside distributed binaries.

## Two-Stage Linux Packaging Workflow

`tools/package-ubuntu.sh` implements a two-stage build so Linux packaging no longer depends on manually pre-building `librm_video.so`:

1. **Stage 1 — Native `librm_video.so` build**:
   - Checks for local C++ source at `native/rm_video/` (either `native/rm_video/CMakeLists.txt` or `native/rm_video/native/CMakeLists.txt`).
   - If `native/rm_video/` is not present, automatically clones `https://github.com/PnX-HKUSTGZ/rm_udp_streamer.git` into `$HOME/.cache/rm27-release-build/rm_udp_streamer`.
   - Builds pinned static LGPL FFmpeg (`nv-codec-headers` + `FFmpeg` with VA-API / DRM / NVDEC) and `godot-cpp`, compiles `librm_video.so` with CMake, and validates shared library links via `ldd`.
   - Pass `--skip-native` to `tools/package-ubuntu.sh` to skip Stage 1 and reuse the checked-in `src/RmClient.App/addons/rm_video/bin/librm_video.so`.
2. **Stage 2 — Godot export & installer packaging**:
   - Copies the Stage 1 `librm_video.so` into the staged Godot project (`addons/rm_video/bin/librm_video.so`).
   - Restores .NET packages, imports Godot assets, exports the Linux `x86_64` release, runs the isolated headless `--self-test`, and packages `.tar.gz` and `.deb` installers.

## Target-Machine Build Kit

For target machines with a different glibc version or GPU driver stack (e.g. Ubuntu 22.04 or AMD/NVIDIA hosts), `tools/package-ubuntu-build-kit.sh` packages the exported client alongside the `rm_video` C++ source (also preferring local `native/rm_video/` before fetching `rm_udp_streamer`) so `build-and-install.sh` can compile `librm_video.so` directly on the target machine.
