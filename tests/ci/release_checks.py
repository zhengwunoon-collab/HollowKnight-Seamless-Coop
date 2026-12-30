"""Check the public checkout offline. Never sign, publish or run a game binary."""
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
PLAYER = ROOT / 'tooling/player'
sys.path.insert(0, str(PLAYER))
from guides import VERSION
from release import policy
sys.path.insert(0, str(ROOT / 'tooling'))
from downloads import SITE, WEB

REPO = 'https://github.com/zhengwunoon-collab/HollowKnight-Seamless-Coop'
DOWNLOAD = REPO + '/releases/download'
# Component-aware companion from rc.37 Setup. Core upgrades retain the rc.36 companion.
PUBLIC_KEY_SHA256 = 'd6fa75ca6c9d02ddf271241be02cdcd7a58b56661b223768e5b0591e0435be3c'
HELPER_SHA256 = '8ee8a699920911ec4136c0986ec231333688a22ffbb03b8903f1675fd28ad6e0'


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def check_files():
    files = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
    for name in filter(None, files):
        path = ROOT / name
        blocked = ('.pem', '.pfx', '.key', '.dpapi', '.dll', '.exe', '.zip', '.pdb', '.log', '.scupdate')
        require(not (path.is_symlink() or name.lower().endswith(blocked) or
                     any(p.lower() in {'.local', '.env', 'bin', 'obj'} for p in Path(name).parts) or
                     re.fullmatch(r'user(?:[0-9]+)?\.dat(?:\.bak[0-9]*)?', path.name, re.I)),
                'Remove local or binary file: ' + name)
        data = path.read_bytes()
        if name.endswith('.json'):
            json.loads(data.decode('utf-8-sig'))
        require(not re.search(rb'-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----', data),
                'Remove private material from ' + name)


def check_release():
    require(re.fullmatch(r'(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:-rc\.(?:0|[1-9][0-9]*))?', VERSION)
            and len(VERSION) <= 96, 'Use a numeric release or rc version')
    tag = 'v' + VERSION
    require(WEB == REPO and SITE == 'https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/',
            'Review the public download origin')
    for name, suffix in [('README.md', ''), ('README.zh-CN.md', '-zh')]:
        text = (ROOT / name).read_text(encoding='utf-8')
        for link in (f'href="{SITE}"><img src="docs/download.svg"', f'<strong><a href="{SITE}">',
                     f']({SITE}checksums/)', f']({SITE}manual/)', f'href="{REPO}/releases"',
                     f'href="{SITE}stats/"><img src="{SITE}downloads{suffix}.svg"',
                     f'href="{REPO}/releases"><img src="{SITE}version{suffix}.svg"',
                     f'href="{REPO}/stargazers"><img src="{SITE}stars.svg"'):
            require(link in text, f'Check {link} in {name}')
        require(DOWNLOAD + '/' not in text, f'Remove fixed download links from {name}')
    # Release notes remain reproducible even after the public download links move.
    notes = (ROOT / 'RELEASE.md').read_text(encoding='utf-8')
    for asset in (f'SeamlessCoop-Setup-{VERSION}.zip', f'SHA256SUMS-{VERSION}.txt'):
        require(f']({DOWNLOAD}/{tag}/{asset})' in notes, f'Check {asset} in RELEASE.md')
    histories = []
    for name in ('CHANGELOG.md', 'CHANGELOG.zh-CN.md'):
        text = (ROOT / name).read_text(encoding='utf-8')
        tags = re.findall(r'^## \[(v[^\]]+)\]\(([^)]+)\)', text, re.M)
        require(tags and tags[0][0] == tag, 'Check current release in ' + name)
        require(all(url == f'{REPO}/releases/tag/{t}' for t, url in tags), 'Check release links in ' + name)
        histories.append(tags)
    require(histories[0] == histories[1], 'Keep both release histories aligned')


def check_updater():
    folder = PLAYER / 'github-update'
    pin = (folder / 'pin.txt').read_text(encoding='ascii').strip()
    require(pin == HELPER_SHA256 + ' 0', 'Helper or mirror count changed')
    trust = json.loads((folder / 'policy.json').read_bytes())
    key = base64.b64decode(trust['Key'], validate=True)
    require(hashlib.sha256(key).hexdigest() == PUBLIC_KEY_SHA256, 'Review the installer trust root')
    plans = [json.loads(p.read_bytes()) for p in PLAYER.glob('*-plan.json')]
    plan, = [p for p in plans if p['version'] == VERSION]
    require(plan['files']['Mod/SeamlessUpdate.exe'] == HELPER_SHA256, 'Review the installer plan')
    expected = policy(plan, key, [DOWNLOAD], False)
    for field in ('Development', 'Roots', 'Layout', 'Unity', 'Names', 'Originals'):
        require(trust[field] == expected[field], 'Check updater policy field ' + field)


if __name__ == '__main__':
    check_files()
    check_release()
    check_updater()
    print('PASS public source, version, release links and updater compatibility', VERSION)
