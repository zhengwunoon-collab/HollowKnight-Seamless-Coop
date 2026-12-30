"""Allowlist code, never caches, symbols or game-derived data. Build input stays private."""
from pathlib import Path
from hashlib import sha256
from zipfile import ZipFile

VERSION = '0.8.0'
ASSET = 'HornetInHallownest-1.5.12620.zip'
URL = f'https://github.com/jakobhellermann/hkmod-HornetInHallownest/releases/download/v{VERSION}/{ASSET}'
DIGEST = '04111f6ce65d9a55e4c52ea1b1c653e20b13a54f22f66bee3741d87ae635e850'


def payload(root, mac=False):
    source = root/'.local'/'upstream'/ASSET
    if not source.is_file() or sha256(source.read_bytes()).hexdigest() != DIGEST:
        raise ValueError(f'Place the unmodified {URL} at {source} (SHA256 {DIGEST})')
    native = 'libunityscenerepacker.dylib' if mac else 'unityscenerepacker.dll'
    with ZipFile(source) as archive:
        return {name: archive.read(name) for name in
                ['HornetInHallownest.dll', 'UnitySceneRepacker.Bindings.dll', native]}
