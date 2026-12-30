"""Compile an optional pinned companion or sign an existing payload offline.

No production key creation, publishing, credentials in arguments or repository key files.
Adapted from HKMultiplayerMOD tools/make-update.py at 09e8ae3, MIT, Yesid Robayo.
"""
import argparse
import base64
import datetime
import getpass
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
from urllib.parse import urlparse

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LOCAL = ROOT/'.local'
SDK = LOCAL/'dotnet'
PACKAGES = LOCAL/'nuget/packages'
REFS = PACKAGES/'microsoft.netframework.referenceassemblies.net472/1.0.3/build/.NETFramework/v4.7.2'
BC = PACKAGES/'bouncycastle.cryptography/2.5.1/lib/net461/BouncyCastle.Cryptography.dll'
NAMES = ['HKMP.dll', 'BouncyCastle.Cryptography.dll']
PLATFORM = 'HollowKnightSeamlessCoop/1 windows-x64 1.5.12620'
API = '468f579f25e63da2188f39fe5ece15c25d2854d7'


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def policy(plan, public, endpoints, development):
    if len(public) != 32 or not 1 <= len(endpoints) <= 2:
        raise ValueError('Ed25519 public key and one or two distribution roots required')
    for endpoint in endpoints:
        url = urlparse(endpoint)
        if (not url.hostname or url.username or url.password or url.query or url.fragment or
                url.scheme != 'https' and not (development and url.scheme == 'http') or
                development != (url.hostname == '127.0.0.1') or
                not development and (not re.fullmatch(r'[a-z0-9.-]+\.[a-z]{2,}', url.hostname) or
                                     url.hostname.endswith(('.localhost', '.local')) or url.port not in [None, 443]) or
                '..' in url.path or not re.fullmatch(r'[/A-Za-z0-9_.-]*', url.path)):
            raise ValueError('Use owner-controlled HTTPS roots or isolated development loopback only')
    ui = json.loads((ROOT/'SeamlessCoop/Resource/campaign-menu.json').read_text(encoding='utf-8-sig'))
    original = {k: plan['vanilla'][k] for k in ['Assembly-CSharp.dll', 'TeamCherry.Localization.dll']}
    runtime = {Path(k).name: v for k, v in plan['files'].items() if k.startswith('Runtime/')}
    names = [*runtime, *original, 'SeamlessViews.bin', *('MMHOOK_' + k for k in plan['hooks']),
             *('Mods\\SeamlessCoop\\' + k for k in NAMES)]
    abi = [API, runtime, sorted(names), plan['unity'], original]
    return dict(Key=base64.b64encode(public).decode(), Unity=plan['unity'], Development=development,
                Layout=sha256(json.dumps(abi, sort_keys=True).encode()), Names=sorted(names),
                Roots=[url.rstrip('/') for url in endpoints], Originals=original,
                Title=ui['productTitle'], Complete=ui['updateInstalled'], Failed=ui['updateRepair'])


def companion(out, config, harness=None):
    out.mkdir(exist_ok=True, parents=True)
    path = out/'policy.json'
    path.write_bytes(json.dumps(config, ensure_ascii=False, sort_keys=True).encode())
    binary = out/('TestUpdate.exe' if harness else 'SeamlessUpdate.exe')
    command = [SDK/'dotnet.exe', SDK/'sdk/8.0.428/Roslyn/bincore/csc.dll',
               '/nologo', '/deterministic', '/optimize+', '/platform:x64', '/utf8output', '/codepage:65001',
               '/nostdlib+', '/noconfig', '/target:' + ('exe' if harness else 'winexe'), '/out:' + str(binary),
               '/resource:' + str(path) + ',policy', '/resource:' + str(BC) + ',bc', '/reference:' + str(BC)]
    for name in ['mscorlib', 'System', 'System.Core', 'System.Web.Extensions', 'System.Windows.Forms', 'System.Drawing']:
        command.append('/reference:' + str(REFS/(name + '.dll')))
    command.extend(['/define:INSTALL_TOOL', ROOT/'SeamlessCoop/Support/LastOperation.cs', HERE/'GameFiles.cs', HERE/'Transaction.cs', HERE/'ReleaseVersion.cs',
                    *sorted((HERE/'update').glob('*.cs'))])
    if harness:
        command.extend([harness, '/main:SeamlessCoop.Setup.TestUpdate'])
    subprocess.run(command, cwd=ROOT, check=True, env=dict(os.environ, DOTNET_ROOT=str(SDK)))
    if not harness:
        pin = sha256(binary.read_bytes()) + ' ' + ('1' if len(config['Roots']) == 2 else '0')
        (out/'pin.txt').write_bytes(pin.encode())
    return binary


CHARACTER = ('HornetInHallownest.dll', 'UnitySceneRepacker.Bindings.dll', 'unityscenerepacker.dll')


def pack(source, out, key, config, version, notes, expires, component=None):
    from cryptography.hazmat.primitives import serialization
    public = key.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    if base64.b64encode(public).decode() != config['Key']:
        raise ValueError('Unexpected signing identity')
    if len(version) > 96 or not re.fullmatch(r'(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-rc\.(?:0|[1-9][0-9]*))?', version):
        raise ValueError('Use a stable or numeric rc release')
    if not isinstance(notes, list) or len(notes) != 11 or any(
            not isinstance(n, str) or not 2 <= len(n.encode('utf-16-le')) <= 220 or
            re.search(r'[<>{}\x00-\x1f\x7f-\x9f]', n) for n in notes):
        raise ValueError('Supply one short release note in each game language')
    if datetime.date.fromisoformat(expires) < datetime.datetime.now(datetime.timezone.utc).date():
        raise ValueError('Expired release')
    track = 'preview' if '-' in version else 'stable'
    if out.exists() and any(out.iterdir()):
        raise ValueError('Use a fresh release directory')
    folder = out/track
    folder.mkdir(parents=True, exist_ok=True)
    lines = [PLATFORM, config['Layout'], track, version, expires.replace('-', '')]
    entries = []
    for name in NAMES:
        data = (source/name).read_bytes()
        if not 1 <= len(data) <= 64 * 1024 * 1024:
            raise ValueError(name)
        digest = sha256(data)
        lines.append(f'{name} {len(data)} {digest}')
        (folder/(digest + '.bin')).write_bytes(data)
        entries.append(data)
    payload = ('\n'.join(lines + notes) + '\n').encode()
    signature = key.sign(payload)
    key.public_key().verify(signature, payload)
    index = base64.b64encode(signature) + payload
    (folder/'release.signed').write_bytes(index)
    offline = out/f'SeamlessCoop-{version}.scupdate'
    offline.write_bytes(struct.pack('<I', len(index)) + index + b''.join(entries))
    if component:
        if set(component) != set(CHARACTER):
            raise ValueError('Invalid component payload')
        manifest = ['SeamlessCoop/Hornet/1', sha256(payload)]
        for name in CHARACTER:
            data = component[name]
            if not 1 <= len(data) <= 64 * 1024 * 1024:
                raise ValueError(name)
            digest = sha256(data)
            manifest.append(f'{name} {len(data)} {digest}')
            (folder/(digest + '.bin')).write_bytes(data)
        body = ('\n'.join(manifest) + '\n').encode('ascii')
        hero = base64.b64encode(key.sign(body)) + body
        (folder/'hornet.signed').write_bytes(hero)
        extended = out/f'SeamlessCoop-Hornet-{version}.scupdate'
        extended.write_bytes(offline.read_bytes() + struct.pack('<I', len(hero)) + hero +
                             b''.join(component[n] for n in CHARACTER))
    checks = [*sorted(out.glob('*.scupdate')), *sorted(folder.iterdir())]
    (out/'SHA256SUMS.txt').write_bytes(''.join(
        f'{sha256(f.read_bytes())}  {f.relative_to(out).as_posix()}\n' for f in checks).encode())
    return offline


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    prepare = sub.add_parser('prepare')
    prepare.add_argument('--plan', type=Path, required=True)
    prepare.add_argument('--public', type=Path, required=True, help='32-byte Ed25519 public key')
    prepare.add_argument('--root', action='append', required=True)
    prepare.add_argument('--out', type=Path, required=True)
    sign = sub.add_parser('sign')
    for name in ('policy', 'source', 'notes', 'key', 'out'):
        sign.add_argument('--' + name, type=Path, required=True)
    sign.add_argument('--version', required=True)
    sign.add_argument('--build', type=Path, default=LOCAL/'reports/build.json')
    sign.add_argument('--plan', type=Path, default=LOCAL/'reports/phase6-campaign/plan.json')
    sign.add_argument('--expires', required=True)
    sign.add_argument('--windows-passphrase', type=Path, help='Local Windows CurrentUser DPAPI file outside the checkout')
    args = parser.parse_args()
    if args.command == 'prepare':
        plan = json.loads(args.plan.read_text())
        companion(args.out.resolve(), policy(plan, args.public.read_bytes(), args.root, False))
        return
    from cryptography.hazmat.primitives import serialization
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
    file = args.key.resolve(strict=True)
    if any(file.is_relative_to(root.resolve()) for root in [ROOT, args.out, args.source]):
        raise ValueError('Keep the encrypted key offline, outside the checkout and release folders')
    config = json.loads(args.policy.read_bytes())
    if config['Development']:
        raise ValueError('Use the disposable qualification harness')
    # The offline signer must see the approved build, not just user-selected DLLs.
    from guides import VERSION
    plan = json.loads(args.plan.read_bytes())
    report = json.loads(args.build.read_bytes())
    agent = args.policy.parent/'SeamlessUpdate.exe'
    pinned = sha256(agent.read_bytes())
    if (args.version != VERSION or plan['version'] != VERSION or report.get('developmentAgent') is not False or
            report['status'] != 'PASS' or not report['reproducibleVerified'] or
            report['rounds'][0] != report['rounds'][1] or
            report['rounds'][0]['HKMP/bin/Release/netstandard2.1/HKMP.dll'] != plan['files']['Mod/HKMP.dll'] or
            report['updatePin'].split()[0] != pinned or plan['files']['Mod/SeamlessUpdate.exe'] != pinned or
            args.policy.read_bytes() not in agent.read_bytes() or
            config != policy(plan, base64.b64decode(config['Key']), config['Roots'], False) or
            any(sha256((args.source/n).read_bytes()) != plan['files']['Mod/' + n] for n in NAMES)):
        raise ValueError('Review version, helper pin, release hashes and layout before signing')
    if args.windows_passphrase:
        secret = args.windows_passphrase.resolve(strict=True)
        if os.name != 'nt' or secret.parent != file.parent or secret.stat().st_size > 16384:
            raise ValueError('Supply the local Windows key and matching DPAPI file together')
        # No private material in command arguments, environment or terminal output.
        command = r'''
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
$encrypted = [IO.File]::ReadAllBytes([Console]::ReadLine())
$clear = [Security.Cryptography.ProtectedData]::Unprotect($encrypted, $null, 'CurrentUser')
[Console]::OpenStandardOutput().Write($clear, 0, $clear.Length)
'''
        process = subprocess.run([Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/powershell.exe',
                                  '-NoProfile', '-NonInteractive', '-Command', command],
                                 input=(str(secret)+'\n').encode('utf-8'), capture_output=True, timeout=20)
        if process.returncode or not process.stdout:
            raise ValueError('Cannot unlock the local signing key for this Windows account')
        password = process.stdout
    else:
        if not sys.stdin.isatty():
            raise ValueError('Use an interactive offline terminal')
        password = getpass.getpass('Key passphrase: ').encode()
    key = serialization.load_pem_private_key(file.read_bytes(), password)
    if not isinstance(key, Ed25519PrivateKey):
        raise ValueError('An Ed25519 key is required')
    from hornet import payload
    component = payload(ROOT)
    if {n: sha256(data) for n, data in component.items()} != plan.get('hornet'):
        raise ValueError('Component differs from the approved installer')
    pack(args.source, args.out, key, config, args.version, json.loads(args.notes.read_bytes()), args.expires, component)


if __name__ == '__main__':
    main()
