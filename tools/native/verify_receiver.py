"""Build and launch the standalone Godot receiver against the staged client addon."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile


RECEIVER = Path(__file__).resolve().parents[2] / 'src/RmClient.Native/tests/godot_receiver'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('godot', help='Godot .NET console executable')
    args = parser.parse_args()
    subprocess.run(['dotnet', 'build', 'RmUdpStreamer.sln'], cwd=RECEIVER, check=True)
    godot = [args.godot, '--headless', '--path', str(RECEIVER)]
    subprocess.run([*godot, '--import'], check=True, timeout=120)
    with tempfile.TemporaryDirectory() as directory:
        metrics = Path(directory) / 'receiver.ndjson'
        subprocess.run([*godot, '--', '--duration', '1', '--metrics', str(metrics)], check=True, timeout=30)
        final = json.loads(metrics.read_text(encoding='utf-8-sig').splitlines()[-1])
        if final['event'] != 'stopped' or final['exit_code'] != 0:
            raise SystemExit(f'Receiver did not stop cleanly: {final}')


if __name__ == '__main__':
    main()
