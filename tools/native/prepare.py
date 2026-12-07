"""Restore this platform's locked FFmpeg prefix from the checked-in relink kit."""
import json
from pathlib import Path
import shutil
import sys
import tempfile
import zipfile

from dependency_inputs import digest, validate_input_manifest, verify_ffmpeg_inputs


TOOLS = Path(__file__).resolve().parent
ROOT = TOOLS.parents[1]
ADDON = ROOT / 'src/RmClient.App/addons/rm_video'


def prepare(platform):
    manifest = json.loads((ADDON / 'prebuilt.json').read_bytes())
    artifact, = (item for item in manifest['artifacts'].values() if item['platform'] == platform)
    lock_path = TOOLS / f'dependencies.{platform}.lock.json'
    if digest(lock_path) != artifact['dependency_lock_sha256']:
        raise ValueError(f'{lock_path.name} differs from prebuilt.json')
    expected = json.loads(lock_path.read_bytes())['ffmpeg_inputs'][platform]
    validate_input_manifest(expected)
    dest = ROOT / 'build/native' / platform / 'deps' / artifact['dependency_lock_sha256'] / 'ffmpeg'
    kit = ADDON / artifact['redistribution']
    if digest(kit) != artifact['kit_archive_sha256']:
        raise ValueError(f'{kit.name} differs from prebuilt.json')
    if dest.exists():
        verify_ffmpeg_inputs(dest, expected)
        return dest
    dest.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=dest.parent) as temporary:
        stage = Path(temporary) / 'ffmpeg'
        with zipfile.ZipFile(kit) as archive:
            for name in expected['files']:
                target = stage / name
                target.parent.mkdir(parents=True, exist_ok=True)
                with archive.open('relink/ffmpeg/' + name) as source, target.open('wb') as output:
                    shutil.copyfileobj(source, output)
        verify_ffmpeg_inputs(stage, expected)
        try:
            stage.rename(dest)
        except OSError:
            if not dest.is_dir():
                raise
            verify_ffmpeg_inputs(dest, expected)
    return dest


if __name__ == '__main__':
    print(prepare('windows' if sys.platform == 'win32' else 'linux').as_posix())
