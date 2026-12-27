"""Build the private Windows pair kit from the reproducible release. No game deployment."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LOCAL = ROOT / '.local'
OUT = LOCAL / 'reports/phase5-user/release'
API = LOCAL / 'api-pr164'
BIN = API / 'Assembly-CSharp/bin/Release/net472'
PACKAGES = API / 'Assembly-CSharp/packages'
KIT = OUT / 'Kit'
MOD = 'HKMP/bin/Release/netstandard2.1/HKMP.dll'
BC = 'HKMPServer/bin/Release/net8.0/BouncyCastle.Cryptography.dll'


def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()


def add(archive, name, data):
    info = zipfile.ZipInfo(name, date_time=(2026, 12, 13, 0, 0, 0))
    archive.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)


def prepare_payload(destination):
    builds = json.loads((LOCAL / 'reports/build.json').read_text())
    first, second = builds['rounds']
    if builds['status'] != 'PASS' or not builds['reproducibleVerified'] or first != second:
        raise ValueError('Verified Release required')
    files = {}

    def copy(src, dest):
        path = destination / dest
        path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(src, path)
        files[dest] = digest(path)

    for file in [MOD, BC]:
        if digest(ROOT/file) != first[file]:
            raise ValueError('Binary drift')
        copy(ROOT/file, 'Mod/' + Path(file).name)
    native = LOCAL / 'reports/phase5-qual' / 'safe-native/release/unityscenerepacker.dll'
    if digest(native) != '507ddcf8399aced7200d71c02171049841ec0200256db97c93c106de732ebe19':
        raise ValueError('Missing scoped repacker')
    copy(native, 'Runtime/unityscenerepacker.dll')
    for stem in ['PrePatcher', 'PostPatcher', 'MonoMod.Patcher', 'MonoMod.RuntimeDetour.HookGen']:
        folder = BIN if stem.startswith('Mono') else API / stem / 'Output'
        for ext in ['.exe', '.exe.config']:
            copy(folder/(stem+ext), 'Build/'+stem+ext)
    # The two MIT mod inputs are built from source. Generate game-derived assemblies
    # and all MMHOOKs from each operator's own Steam files, on their PC only.
    for name in ['Assembly-CSharp.mm.dll', 'TeamCherry.Localization.mm.dll', 'Mono.Cecil.Mdb.dll']:
        copy(BIN/name, 'Build/'+name)
    pinned = {r['name']: r['sha256'] for r in json.loads(
        (ROOT/'docs/development/evidence/references-fingerprint.json').read_text())['files']}
    for path in (API / 'OutputFinal').glob('*.dll'):
        if path.name.startswith(('Mono.', 'MonoMod.', 'System.ValueTuple.')):
            if digest(path) != pinned[path.name]:
                raise ValueError('API drift')
            copy(path, 'Runtime/'+path.name)
    for name in ['LICENSE', 'THIRD_PARTY.md', 'tooling/repacker/2.4.0-scoped-export.patch']:
        copy(ROOT/name, name)
    for name in ['HKMultiplayerMOD.txt', 'unity-scene-repacker.txt', 'cecil.txt', 'monomod.txt']:
        copy(ROOT/'docs/licenses'/name, 'docs/licenses/'+name)
    for name, src in {
        'ModdingAPI': API / 'LICENSE',
        'Patcher': API / 'MonoMod.Patcher/LICENSE',
        'HookGen': API / 'MonoMod.RuntimeDetour.HookGen/LICENSE',
        'Iced': PACKAGES / 'monomod.core/1.3.6/LICENSE.txt',
        'ValueTuple': PACKAGES / 'system.valuetuple/4.5.0/LICENSE.TXT',
        'ValueTuple-ThirdParty': PACKAGES / 'system.valuetuple/4.5.0/THIRD-PARTY-NOTICES.TXT',
        'BouncyCastle': LOCAL / 'nuget/packages/bouncycastle.cryptography/2.5.1/LICENSE.md',
    }.items():
        copy(src, 'docs/licenses/'+name+'.txt')
    inputs = {f.name: digest(f) for f in (API/'Vanilla').glob('*.dll')}
    for f in (API/'Vanilla').glob('*.dll'):
        if f.name not in ('Assembly-CSharp.dll', 'TeamCherry.Localization.dll') and pinned[f.name] != inputs[f.name]:
            raise ValueError(f.name)
    platform = json.loads((ROOT/'docs/development/evidence/current-platform-metadata.json').read_text())
    game = {row['file']: row['sha256'] for row in platform['assemblies'] if not row.get('hasModdingApi')}
    if game['Assembly-CSharp.dll'] != inputs['Assembly-CSharp.dll']:
        raise ValueError('Wrong game')
    manifest = dict(files=files, vanilla=inputs, unity=game['UnityPlayer.dll'],
                    hooks=sorted(f.name[7:] for f in (API/'OutputFinal').glob('MMHOOK_*.dll')))
    return manifest


def main():
    manifest = prepare_payload(KIT)
    files = manifest['files']

    def copy(src, dest):
        shutil.copyfile(src, KIT / dest)
        files[dest] = digest(KIT / dest)

    for path in HERE.iterdir():
        if path.suffix in ('.ps1', '.cmd', '.txt'):
            copy(path, path.name)
    with zipfile.ZipFile(KIT/'Source.zip', 'w') as src:
        paths = subprocess.check_output(['git', '-c', 'core.quotePath=false', 'ls-files',
                                         '-co', '--exclude-standard', '--', 'HKMP'], cwd=ROOT).decode().splitlines()
        for name in sorted(paths + ['Directory.Build.props', 'global.json', 'LICENSE', 'THIRD_PARTY.md']):
            if Path(name).suffix not in ('', '.csproj', '.cs', '.props', '.json', '.png', '.dat', '.md'):
                raise ValueError(name)
            add(src, name, (ROOT/name).read_bytes())
    files['Source.zip'] = digest(KIT/'Source.zip')
    (KIT/'manifest.json').write_text(json.dumps(manifest, indent=2, sort_keys=True)+'\n', encoding='ascii')
    archive = OUT / 'SeamlessCoop-Steam-Player-RC.zip'
    with zipfile.ZipFile(archive, 'w') as z:
        for name in sorted([*files, 'manifest.json']):
            add(z, name, (KIT/name).read_bytes())
    with zipfile.ZipFile(archive) as z:
        for name in z.namelist():
            data = z.read(name)
            if any(str(Path.home()).lower().encode(enc) in data.lower() for enc in ['utf-8','utf-16-le']):
                raise ValueError('Private path in ' + name)
        if z.testzip() or any('Results/' in name for name in z.namelist()):
            raise ValueError('Corrupt archive or nonempty trial')
    print(archive, digest(archive))


if __name__ == '__main__':
    main()
