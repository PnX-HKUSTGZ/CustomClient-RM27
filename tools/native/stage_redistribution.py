"""Copy the matching prebuilt license and relink materials into a Godot export."""
import argparse
import json
from pathlib import Path
import shutil

from dependency_inputs import digest


ADDON = Path(__file__).resolve().parents[2] / 'src/RmClient.App/addons/rm_video'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('platform', choices=['windows', 'linux'])
    parser.add_argument('export_dir', type=Path)
    args = parser.parse_args()
    manifest = ADDON / 'prebuilt.json'
    artifacts = json.loads(manifest.read_bytes())['artifacts']
    record, = (item for item in artifacts.values() if item['platform'] == args.platform)
    library = args.export_dir / Path(record['library']).name
    kit = ADDON / record['redistribution']
    for file, field in [(library, 'native_sha256'), (kit, 'kit_archive_sha256')]:
        if digest(file) != record[field]:
            raise SystemExit(f'{file.name} differs from prebuilt.json')
    materials = args.export_dir / record['redistribution']
    materials.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(kit, materials)
    shutil.copyfile(manifest, args.export_dir / manifest.name)


if __name__ == '__main__':
    main()
