"""Run against a built Godot .NET example. Requires numpy, Pillow and ffmpeg with libx265."""

import argparse
import json
import math
import re
import socket
import subprocess
import sys
import time
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
EXAMPLE = HERE.parent / "Example"
REPO = HERE.parents[3]
SIZE = (960, 640)
K = np.array([[765.0, 0.0, 475.0], [0.0, 748.0, 313.0], [0.0, 0.0, 1.0]])
DIST = [-0.12, 0.035, 0.001, -0.0008, 0.0]
CENTERS = np.array([(x * 20.0, y * 20.0) for y in range(-2, 3) for x in range(-3, 4)])
TRAIN = [
    (0.50, 0.50, 5, 18),
    (0.29, 0.31, 26, -20),
    (0.68, 0.64, -25, 22),
    (0.31, 0.66, 18, 33),
    (0.69, 0.32, 30, 16),
    (0.47, 0.29, -32, -18),
    (0.72, 0.49, 14, -34),
    (0.48, 0.70, 24, -25),
    (0.27, 0.49, -20, 30),
    (0.59, 0.57, 31, 24),
    (0.39, 0.42, -33, 12),
    (0.61, 0.40, -24, -22),
    (0.34, 0.56, 31, -12),
    (0.55, 0.63, -16, 34),
    (0.43, 0.32, 22, 29),
    (0.66, 0.55, -29, -32),
]
HOLDOUT = [
    (0.25, 0.35, -12, 26),
    (0.58, 0.72, 27, 10),
    (0.72, 0.33, -18, -29),
    (0.45, 0.55, 35, -8),
]


def project(points, pose, i, camera, distortion):
    u, v, pitch, yaw = pose
    a, b, g = np.radians([pitch, yaw, (i % 5 - 2) * 5])
    ca, cb, cg = np.cos([a, b, g])
    sa, sb, sg = np.sin([a, b, g])
    rotation = (
        np.array([[cg, -sg, 0], [sg, cg, 0], [0, 0, 1]])
        @ np.array([[cb, 0, sb], [0, 1, 0], [-sb, 0, cb]])
        @ np.array([[1, 0, 0], [0, ca, -sa], [0, sa, ca]])
    )
    z = 355.0 + (i % 4) * 24.0
    t = [
        (u * SIZE[0] - K[0, 2]) * z / K[0, 0],
        (v * SIZE[1] - K[1, 2]) * z / K[1, 1],
        z,
    ]
    xyz = points @ rotation[:, :2].T + t
    x, y = (xyz[:, :2] / xyz[:, 2:]).T
    r2 = x * x + y * y
    k1, k2, p1, p2, k3 = distortion
    radial = 1 + r2 * (k1 + r2 * (k2 + r2 * k3))
    xd = x * radial + 2 * p1 * x * y + p2 * (r2 + 2 * x * x)
    yd = y * radial + p1 * (r2 + 2 * y * y) + 2 * p2 * x * y
    return np.column_stack(
        (camera[0, 0] * xd + camera[0, 2], camera[1, 1] * yd + camera[1, 2])
    )


def render(pose, i):
    scale = 4
    image = Image.new("L", tuple(n * scale for n in SIZE), 155)
    draw = ImageDraw.Draw(image)

    def polygon(xy, color):
        pixels = (project(xy, pose, i, K, DIST) + 0.5) * scale - 0.5
        draw.polygon([tuple(row) for row in pixels], fill=color)

    polygon(np.array([[-74, -54], [74, -54], [74, 54], [-74, 54]]), 245)
    angles = np.linspace(0, 2 * math.pi, 72, endpoint=False)
    circle = np.column_stack((np.cos(angles), np.sin(angles))) * 4.5
    for center in CENTERS:
        polygon(circle + center, 12)
    return image.resize(SIZE, Image.Resampling.LANCZOS)


def encode(folder, poses, basename):
    path = folder / (basename + ".mp4")
    cmd = [
        "ffmpeg",
        "-hide_banner",
        "-loglevel",
        "error",
        "-y",
        "-f",
        "rawvideo",
        "-pixel_format",
        "gray",
        "-video_size",
        "960x640",
        "-framerate",
        "15",
        "-i",
        "-",
        "-c:v",
        "libx265",
        "-preset",
        "fast",
        "-x265-params",
        "log-level=error:keyint=12:bframes=0:pools=2",
        "-crf",
        "17",
        "-pix_fmt",
        "yuv420p",
        "-tag:v",
        "hvc1",
        str(path),
    ]
    with subprocess.Popen(cmd, stdin=subprocess.PIPE) as encoder:
        for i, pose in enumerate(poses):
            pixels = render(pose, i).tobytes()
            for _ in range(6):
                encoder.stdin.write(pixels)
        encoder.stdin.close()
        if encoder.wait():
            raise RuntimeError("ffmpeg encode failed")
    return path


def verify_result(path):
    result = json.loads(path.read_text(encoding="utf-8"))
    assert [result["width"], result["height"]] == list(SIZE)
    assert result["board"] == {"columns": 7, "rows": 5, "spacingMm": 20}
    assert result["version"] == 1 and result["model"] == "pinhole-brown-k1-k2-p1-p2-k3"
    assert len(result["views"]) >= 12
    matrix = np.array(result["cameraMatrix"]).reshape(3, 3)
    focal_error = max(abs(matrix[i, i] / K[i, i] - 1) for i in (0, 1))
    center_error = max(abs(matrix[i, 2] - K[i, 2]) for i in (0, 1))
    residuals = [
        project(CENTERS, p, i, matrix, result["distortion"])
        - project(CENTERS, p, i, K, DIST)
        for i, p in enumerate(HOLDOUT)
    ]
    heldout_rms = float(np.sqrt(np.mean(np.sum(np.square(residuals), axis=-1))))
    metrics = {
        "views": len(result["views"]),
        "trainingRmsPx": result["rmsPx"],
        "heldoutRmsPx": heldout_rms,
        "focalMaxRelativeError": float(focal_error),
        "principalMaxErrorPx": float(center_error),
    }
    print(path.name, json.dumps(metrics), flush=True)
    assert (
        result["rmsPx"] < 0.5
        and heldout_rms < 1.5
        and focal_error < 0.01
        and center_error < 2
    ), metrics
    return metrics


def check_log(text):
    if re.search(r"^(SCRIPT ERROR|ERROR):", text, re.MULTILINE):
        raise RuntimeError(text)


def run(godot, folder):
    folder.mkdir(parents=True, exist_ok=True)
    movie = encode(folder, TRAIN, "circle-board")
    static = encode(folder, TRAIN[:1], "stationary")
    hevc = folder / "circle-board.hevc"
    subprocess.run(
        [
            "ffmpeg",
            "-loglevel",
            "error",
            "-y",
            "-i",
            str(movie),
            "-c",
            "copy",
            "-bsf:v",
            "hevc_mp4toannexb",
            "-f",
            "hevc",
            str(hevc),
        ],
        check=True,
    )
    # Give the live receiver eight poses at a different resolution before the original bitstream.
    prefix = subprocess.check_output(
        [
            "ffmpeg",
            "-loglevel",
            "error",
            "-i",
            str(movie),
            "-frames:v",
            "48",
            "-vf",
            "scale=720:480",
            "-c:v",
            "libx265",
            "-x265-params",
            "log-level=error:keyint=12:bframes=0:pools=2",
            "-f",
            "hevc",
            "-",
        ]
    )
    replay = folder / "resolution-switch.hevc"
    replay.write_bytes(prefix + hevc.read_bytes())
    base = [godot, "--path", str(EXAMPLE), "--audio-driver", "Dummy"]
    subprocess.run([*base, "--headless", "--import"], check=True, timeout=90)
    base.append("res://Verification/Run.tscn")
    for name, video in [("offline", movie), ("repeat", movie), ("stationary", static)]:
        output = folder / (name + ".json")
        output.unlink(missing_ok=True)
        proc = subprocess.run(
            [
                *base,
                "--headless",
                "--",
                "--video=" + str(video),
                "--output=" + str(output),
            ],
            check=False,
            capture_output=True,
            timeout=90,
        )
        log = (proc.stdout + proc.stderr).decode("utf8", errors="replace")
        (folder / (name + ".log")).write_text(log, encoding="utf8")
        check_log(log)
        if name == "stationary":
            assert proc.returncode == 1 and not output.exists() and "1 个姿态" in log, (
                log
            )
        elif proc.returncode:
            raise RuntimeError(log)
    assert (folder / "offline.json").read_bytes() == (
        folder / "repeat.json"
    ).read_bytes()
    metrics = {"offline": verify_result(folder / "offline.json")}
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    output = folder / "online.json"
    output.unlink(missing_ok=True)
    # Real GL surface in a smaller window: shown_total verifies concurrent preview, and K stays at source resolution.
    with (
        (folder / "online.log").open("wb") as journal,
        subprocess.Popen(
            [
                *base,
                "--resolution",
                "640x480",
                "--",
                "--port=" + str(port),
                "--output=" + str(output),
            ],
            stdout=journal,
            stderr=subprocess.STDOUT,
        ) as receiver,
    ):
        deadline = time.monotonic() + 15
        while b"Receiver ready" not in (folder / "online.log").read_bytes():
            if receiver.poll() is not None or time.monotonic() >= deadline:
                receiver.kill()
                raise RuntimeError(
                    (folder / "online.log").read_text(encoding="utf8", errors="replace")
                )
            time.sleep(0.05)
        with subprocess.Popen(
            [
                sys.executable,
                str(REPO / "tools/send_hevc.py"),
                str(replay),
                "127.0.0.1",
                str(port),
                "15",
                "55",
            ],
            stdout=subprocess.DEVNULL,
        ) as sender:
            try:
                code = receiver.wait(timeout=55)
            finally:
                sender.terminate()
                if receiver.poll() is None:
                    receiver.kill()
    log = (folder / "online.log").read_text(encoding="utf8", errors="replace")
    check_log(log)
    shown = re.search(r"shown=(\d+)", log)
    assert (
        code == 0
        and shown
        and int(shown[1]) > 1
        and "Preview continued after cancellation" in log
    ), log
    metrics["online"] = verify_result(output)
    metrics["online"]["previewFrames"] = int(shown[1])
    metrics["checks"] = {
        "heldoutViews": len(HOLDOUT),
        "identicalOfflineRepeat": True,
        "stationaryRejected": True,
        "previewAfterCancelAndWindowResize": True,
        "sourceResolutionReset": True,
        "jsonRoundTrip": True,
    }
    (folder / "verification.json").write_text(
        json.dumps(metrics, indent=2) + "\n", encoding="utf8"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--godot",
        required=True,
        help="Godot .NET executable (console variant on Windows)",
    )
    parser.add_argument(
        "--out", type=Path, default=REPO / "build/verification/camera-calibration"
    )
    args = parser.parse_args()
    run(args.godot, args.out.resolve())
