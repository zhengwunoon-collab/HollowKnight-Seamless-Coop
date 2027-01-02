"""Build offline Nexus and manual kits without deploying or changing legacy packages."""
import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

from guides import render, VERSION
from hornet import payload as hornet_payload

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LOCAL = ROOT / '.local'
OUT = LOCAL / 'reports/phase6-campaign'
FILES = OUT / 'player'
REFS = LOCAL / 'nuget/packages/microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
SDK = LOCAL / 'dotnet'
sys.path.insert(0, str(ROOT / 'tooling'))
from steam_qualification.package import prepare_payload


def digest(data):
    return hashlib.sha256(data).hexdigest()


def emit(archive, name, data):
    archive.writestr(zipfile.ZipInfo(name, (2026, 12, 13, 0, 0, 0)), data,
                     compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)


def compile_setup(test, manual=False):
    product = 'Check.exe' if test else 'Prepare.exe' if manual else 'Setup.exe'
    command = [SDK/'dotnet.exe', SDK/'sdk/8.0.428/Roslyn/bincore/csc.dll',
               '/nologo', '/deterministic', '/optimize+', '/platform:x64', '/utf8output', '/codepage:65001',
               '/nostdlib+', '/noconfig', '/target:' + ('exe' if test else 'winexe'), '/out:' + str(FILES/product),
               '/resource:' + str(OUT/'plan.json') + ',plan', '/resource:' + str(HERE/'setup.json') + ',labels']
    for lib in ['mscorlib', 'System', 'System.Drawing', 'System.Core', 'System.Web.Extensions', 'System.Windows.Forms']:
        command.append('/reference:' + str(REFS/(lib+'.dll')))
    command.append('/reference:' + str(FILES/'Mono.Cecil.dll'))
    def identity(description):
        path = OUT/(description + '.cs')
        path.write_text('using System.Reflection;\n' +
                        '[assembly: AssemblyCompany("NOON")]\n' +
                        '[assembly: AssemblyProduct("Hollow Knight Seamless Co-op")]\n' +
                        f'[assembly: AssemblyTitle("Hollow Knight Seamless Co-op {description}")]\n' +
                        f'[assembly: AssemblyInformationalVersion("{VERSION}")]\n' +
                        f'[assembly: AssemblyFileVersion("{VERSION.replace("-rc.", ".")}")]\n',
                        encoding='utf-8')
        return path

    if not manual and not test:
        diagnostic = [arg for arg in command if not str(arg).startswith(('/out:', '/resource:', '/reference:'))]
        diagnostic.extend('/reference:' + str(REFS/(name+'.dll')) for name in
                          ['mscorlib', 'System', 'System.Core', 'System.Windows.Forms', 'System.Web.Extensions',
                           'System.Drawing', 'System.IO.Compression'])
        diagnostic.extend(['/out:' + str(FILES/'Diagnostics.exe'), '/resource:' + str(HERE/'setup.json') + ',labels',
                           '/resource:' + str(ROOT/'SeamlessCoop/Resource/campaign-menu.json') + ',help',
                           ROOT/'tooling/steam_qualification/Collect.cs', HERE/'PlayerLanguage.cs', HERE/'GameFiles.cs',
                           *sorted((ROOT/'SeamlessCoop/Support').glob('*.cs'))])
        diagnostic.append(identity('Diagnostics'))
        subprocess.run(diagnostic, cwd=ROOT, check=True, env=dict(os.environ, DOTNET_ROOT=str(SDK)))
    for logo in ('douyin.png', 'xiaohongshu.png'):
        command.append('/resource:' + str(ROOT/'SeamlessCoop/Ui/Resources/Images'/logo) + ',' + logo)
    command.append(identity('Setup'))
    command.extend(['/define:INSTALL_TOOL', ROOT/'SeamlessCoop/Support/LastOperation.cs', ROOT/'SeamlessCoop/Support/ViewIndex.cs',
                    *sorted(HERE.glob('*.cs'))])
    if test:
        command.extend(['/main:SeamlessCoop.Setup.Check', ROOT/'tests/phase5/Check.cs'])
    subprocess.run(command, check=True, cwd=ROOT, env=dict(os.environ, DOTNET_ROOT=str(SDK)))


def view_reader():
    from reader import files
    generator = LOCAL / ('api-pr164/Assembly-CSharp/packages/unityscenerepacker/'
                         '2.4.0/runtimes/win-x64/native/TypeTreeGeneratorAPI.dll')
    return files(LOCAL/'asset-inspection', generator)


def check_offline(entries):
    # Nexus scans each file. Never include an opaque archive or the independent updater.
    import io
    for name, data in entries.items():
        if (name.lower().endswith(('.zip', '.7z', '.rar', '.tar', '.gz', '.xz', '.nupkg', '.scupdate',
                                  'seamlessupdate.exe', 'pin.txt', 'policy.json', 'prepareviews.exe'))
                or zipfile.is_zipfile(io.BytesIO(data))
                or data.startswith((b'7z\xbc\xaf\x27\x1c', b'Rar!\x1a\x07', b'\x1f\x8b\x08', b'\xfd7zXZ\x00'))
                or data[257:262] == b'ustar'):
            raise ValueError('Unexpected nested archive or online component: ' + name)


def strip_local_pdb_paths(plan):
    # Port of HKMultiplayerMOD tools/strip-pdb-paths.ps1, 09e8ae3, MIT, Yesid Robayo.
    # Only our six unsigned API build outputs. Preserve the RSDS ID, age, binary size
    # and all signed third-party libraries. Never edit the pinned API checkout.
    for name in ['Assembly-CSharp.mm.dll', 'TeamCherry.Localization.mm.dll', 'MonoMod.Patcher.exe',
                 'MonoMod.RuntimeDetour.HookGen.exe', 'PrePatcher.exe', 'PostPatcher.exe']:
        entry = 'Build/' + name
        path = FILES/entry
        raw = bytearray(path.read_bytes())
        offset = 0
        while True:
            offset = raw.find(b'RSDS', offset)
            if offset < 0:
                break
            offset += 24
            end = raw.find(b'\0', offset)
            if end == -1:
                break
            record = raw[offset:end]
            if not record.lower().endswith(b'.pdb'):
                continue
            pdb = Path(record.decode('utf-8'))
            if pdb.is_absolute():
                if not pdb.resolve().is_relative_to((LOCAL/'api-pr164').resolve()) or pdb.stem.lower() != path.stem.lower():
                    raise ValueError('Unexpected API build path in ' + name)
                raw[offset:end] = pdb.name.encode().ljust(len(record), b'\0')
        if digest(raw) != plan['files'][entry]:
            path.write_bytes(raw)
            plan['files'][entry] = digest(raw)


def build():
    nexus = '--nexus' in sys.argv
    builds = json.loads((LOCAL/'reports/build.json').read_bytes())
    if 'updatePin' in builds:
        if nexus or builds['developmentAgent'] or '--update-agent' not in sys.argv:
            raise ValueError('Rebuild without a development or independent channel pin')
        folder = Path(sys.argv[sys.argv.index('--update-agent') + 1])
        agent = folder/'SeamlessUpdate.exe'
        pin = digest(agent.read_bytes())
        if pin != builds['updatePin'].split()[0] or json.loads((folder/'policy.json').read_bytes())['Development']:
            raise ValueError('Invalid distribution policy')
    elif '--update-agent' in sys.argv:
        raise ValueError('Compile the matching companion pin first')
    plan = prepare_payload(FILES)
    strip_local_pdb_paths(plan)
    optional = hornet_payload(ROOT)
    plan['hornet'] = {n: digest(raw) for n, raw in optional.items()}
    plan['version'] = VERSION
    if 'updatePin' in builds:
        shutil.copyfile(agent, FILES/'Mod/SeamlessUpdate.exe')
        plan['files']['Mod/SeamlessUpdate.exe'] = pin
    common = {n: (FILES/n).read_bytes() for n in plan['files']
              if n.startswith(('docs/licenses/', 'tooling/repacker/'))}
    plan['files'] = {n: value for n, value in plan['files'].items()
                     if n.startswith(('Build/', 'Mod/', 'Runtime/'))}
    reader, notices = view_reader()
    common.update(notices)
    for n in ('docs/licenses/HornetInHallownest.txt', 'docs/licenses/unity-scene-repacker.txt'):
        common[n] = (ROOT/n).read_bytes()
    for path, content in sorted(reader.items()):
        name = 'Build/Reader/' + path
        (FILES/name).parent.mkdir(parents=True, exist_ok=True)
        (FILES/name).write_bytes(content)
        plan['files'][name] = digest(content)
    payload = {n: (FILES/n).read_bytes() for n in plan['files']}
    (OUT/'plan.json').write_text(json.dumps(plan, sort_keys=True), encoding='ascii')
    shutil.copyfile(FILES/'Runtime/Mono.Cecil.dll', FILES/'Mono.Cecil.dll')
    compile_setup(False)
    if '--manual' in sys.argv or '--test' in sys.argv:
        (OUT/'plan.json').write_text(json.dumps(dict(plan, manual=True), sort_keys=True), encoding='ascii')
        compile_setup(False, manual=True)
        (OUT/'plan.json').write_text(json.dumps(plan, sort_keys=True), encoding='ascii')
    if '--test' in sys.argv:
        compile_setup(True)
        (FILES/'Hornet').mkdir(exist_ok=True)
        for name, code in optional.items():
            (FILES/'Hornet'/name).write_bytes(code)
        return
    subprocess.run([sys.executable, ROOT/'tests/phase5/localization.py'], check=True, cwd=ROOT)
    for name in ['LICENSE', 'THIRD_PARTY.md']:
        common[name] = (ROOT/name).read_bytes()
    checks = {}
    channel = 'Nexus Mods' if nexus else 'Independent'
    common['Guides/Channel.txt'] = (channel + '\r\n' +
        ('Signed updates' if 'updatePin' in builds else 'Offline Setup') + '\r\n').encode()
    for language, guide, checklist in render():
        common[f'Guides/Readme-{language}.txt'] = guide
        checks[f'Qualification/Steam-{language}.txt'] = checklist
    sources = subprocess.check_output(['git', '-c', 'core.quotePath=false', 'ls-files', '-c',
                                       '--', 'HKMP', 'tooling/player', 'tooling/steam_qualification/Collect.cs',
                                       'tooling/steam_qualification/package.py'], cwd=ROOT).decode().splitlines()
    with zipfile.ZipFile(OUT/'Source.zip', 'w') as src:
        emit(src, 'BUILD.txt', (HERE/'BUILD.txt').read_bytes())
        for name in sorted(sources + ['Directory.Build.props', 'global.json', 'LICENSE', 'THIRD_PARTY.md']):
            if not (ROOT/name).exists():
                raise ValueError('Missing source '+name)
            if any(key in name.lower() for key in ('privatekey', 'private-key', 'secret', 'credentials', 'policy.json', 'pin.txt')):
                raise ValueError('Non-source material')
            if Path(name).suffix not in ('', '.csproj', '.cs', '.props', '.json', '.png', '.dat', '.md', '.py', '.txt'):
                if not re.fullmatch(r'SeamlessCoop/Ui/Resources/Images/signal_(rally|heal|attack|question|tip)\.svg', name):
                    raise ValueError(name)
            content = (ROOT/name).read_bytes()
            if (ROOT/name).is_symlink() or any(line.startswith(b'-----BEGIN ') and b'PRIVATE KEY' in line
                                               for line in content.splitlines()):
                raise ValueError('Unexpected link or key material')
            emit(src, name, content)
    if nexus:
        with zipfile.ZipFile(OUT/'Source.zip') as src:
            common.update(('Source/'+name, src.read(name)) for name in src.namelist())
    else:
        common['Source.zip'] = (OUT/'Source.zip').read_bytes()
    for mode in (['Setup', 'Manual'] if '--manual' in sys.argv else ['Setup']):
        entries = dict(common)
        prefix = 'Platform/' if mode == 'Manual' else ''
        entries.update({prefix + 'Hornet/' + n: value for n, value in optional.items()})
        entries['Diagnostics.exe'] = (FILES/'Diagnostics.exe').read_bytes()
        if mode == 'Setup':
            entries.update(payload)
            for name in ['Setup.exe', 'Mono.Cecil.dll']:
                entries[name] = (FILES/name).read_bytes()
            if not nexus:
                entries.update(checks)
        else:
            entries['Platform/Setup.exe'] = (FILES/'Prepare.exe').read_bytes()
            entries['Platform/Mono.Cecil.dll'] = (FILES/'Mono.Cecil.dll').read_bytes()
            for name, data in payload.items():
                if not name.startswith('Mod/'):
                    entries['Platform/' + name] = data
                else:
                    entries['SeamlessCoop/' + Path(name).name] = data
        if nexus:
            check_offline(entries)
        entries['SHA256SUMS.txt'] = ''.join(f'{digest(entries[k])}  {k}\r\n' for k in sorted(entries)).encode()
        channel = 'Nexus-' if nexus else ''
        path = OUT/f'SeamlessCoop-{channel}{mode}-{VERSION}.zip'
        with zipfile.ZipFile(path, 'w') as archive:
            for name in sorted(entries):
                emit(archive, name, entries[name])
        with zipfile.ZipFile(path) as archive:
            if archive.testzip() or any(str(prefix).lower().encode(enc) in data.lower()
                                        for data in entries.values() for prefix in (Path.home(), ROOT)
                                        for enc in ['utf-8', 'utf-16-le']):
                raise ValueError('Integrity or private path')
        print(path, digest(path.read_bytes()))


if __name__ == '__main__':
    build()
