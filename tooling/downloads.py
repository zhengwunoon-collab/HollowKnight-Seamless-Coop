"""Build the public download links and counters from GitHub's published metadata."""
import argparse
import base64
import datetime
import hashlib
import html
import json
import os
from pathlib import Path
import re
import time
import urllib.request

REPO = 'zhengwunoon-collab/HollowKnight-Seamless-Coop'
WEB = 'https://github.com/' + REPO
API = 'https://api.github.com/repos/' + REPO
SITE = 'https://zhengwunoon-collab.github.io/HollowKnight-Seamless-Coop/'
INDEX = 'Update-release.signed'
UPDATE_FILES = {INDEX, 'Update-HKMP.bin', 'Update-BouncyCastle.Cryptography.bin'}
INDEX_LIMIT = 65536 + 88
# Public release grammar and ordering from ReleaseVersion.Compare and Update.Newest.
NUMBER = r'(0|[1-9][0-9]*)'
TAG = re.compile(rf'v{NUMBER}\.{NUMBER}\.{NUMBER}(?:-rc\.{NUMBER})?')


def request(path):
    headers = {'Accept': 'application/vnd.github+json', 'User-Agent': 'SeamlessCoop-Pages'}
    if os.getenv('GITHUB_TOKEN'):
        headers['Authorization'] = 'Bearer ' + os.environ['GITHUB_TOKEN']
    with urllib.request.urlopen(urllib.request.Request(API + path, headers=headers), timeout=25) as res:
        return json.load(res)


def releases(get=request):
    page = 1
    seen = set()
    while True:
        rows = get(f'/releases?per_page=100&page={page}')
        for row in rows:
            if row['id'] not in seen:
                seen.add(row['id'])
                yield row
        if len(rows) < 100:
            break
        page += 1


def files(version):
    return {'setup': f'SeamlessCoop-Setup-{version}.zip',
            'manual': f'SeamlessCoop-Manual-{version}.zip',
            'checksums': f'SHA256SUMS-{version}.txt'}


def snapshot(rows, stars):
    versions = {}
    for row in rows:
        tag = row['tag_name']
        match = TAG.fullmatch(tag)
        if not match or len(tag) > 97 or row['draft'] or not row['published_at']:
            continue
        major, minor, patch, rc = match.groups()
        if row['prerelease'] != (rc is not None):
            continue
        key = (int(major), int(minor), int(patch), rc is None, int(rc or 0))
        names = files(tag[1:])
        available = {a['name']: int(a['download_count']) for a in row['assets']
                     if a['state'] == 'uploaded' and a['size'] > 0}
        versions[key] = dict(version=tag[1:], **{kind: available.get(names[kind], 0)
                                               for kind in ('setup', 'manual')},
                             complete=all(n in available for n in names.values()),
                             signed=UPDATE_FILES <= available.keys())
    ordered = [versions[k] for k in sorted(versions, reverse=True)]
    current = next((r for r in ordered if r['complete']), None)
    if current is None:
        raise ValueError('No complete public release. Keep the previous deployment.')
    return {'version': current['version'], 'stars': int(stars), 'releases': ordered,
            'downloads': sum(r['setup'] + r['manual'] for r in ordered)}


def signed_index(version):
    # Public bytes only. Never forward an API token to a release asset.
    url = f'{WEB}/releases/download/v{version}/{INDEX}'
    with urllib.request.urlopen(url, timeout=15) as response:
        return response.read(INDEX_LIMIT + 1)


def notices(data, rows, fetch=signed_index):
    """Copy the original signed metadata, never binaries, URLs or a re-signed index."""
    result = {}
    for item in data['releases']:
        if not item['complete']:
            continue
        version = item['version']
        track = 'preview' if '-rc.' in version else 'stable'
        if track in result:
            continue
        row = next(r for r in rows if r['tag_name'] == 'v' + version and not r['draft'] and r['published_at'])
        assets = {a['name']: a for a in row['assets'] if a['state'] == 'uploaded' and a['size'] > 0}
        if item['signed']:
            payload = fetch(version)
            index = assets[INDEX]
            digest = index.get('digest')
            lines = payload[88:].split(b'\n')
            if (not 88 < len(payload) <= INDEX_LIMIT or len(payload) != index['size'] or
                    len(base64.b64decode(payload[:88], validate=True)) != 64 or
                    digest and digest != 'sha256:' + hashlib.sha256(payload).hexdigest() or
                    len(lines) != 19 or lines[2:4] != [track.encode(), version.encode()]):
                raise ValueError('Unexpected public signed update metadata')
            result[track] = payload
        else:
            # Do not point clients at a superseded version if the newest is Setup-only.
            result[track] = None
        if track == 'stable':
            result.setdefault('preview', result[track])
            break
    return {k: v for k, v in result.items() if v}


def badge(label, value, color):
    # No third-party requests, scripts or embedded fonts.
    left = 18 + sum(13 if ord(c) > 127 else 8 for c in label)
    right = 20 + 8 * len(value)
    width = left + right
    return f'''<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="24" role="img" aria-label="{label} {value}">
  <title>{label} {value}</title>
  <clipPath id="shape"><rect width="{width}" height="24" rx="5"/></clipPath>
  <g clip-path="url(#shape)">
    <rect width="{width}" height="24" fill="#334155"/>
    <rect x="{left}" width="{right}" height="24" fill="{color}"/>
  </g>
  <g fill="white" text-anchor="middle" font-family="Segoe UI,Arial,sans-serif" font-size="12">
    <text x="{left/2}" y="16">{label}</text>
    <text x="{left+right/2}" y="16" font-weight="bold">{value}</text>
  </g>
</svg>
'''


def page(title, content, destination=None):
    refresh = f'<meta http-equiv="refresh" content="0;url={html.escape(destination)}">' if destination else ''
    return f'''<!doctype html>
<html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="robots" content="noindex"><meta name="referrer" content="no-referrer">
<title>{title} · 空洞骑士无缝联机</title>{refresh}
<style>
:root{{color-scheme:dark}}body{{background:#101927;color:#eef5ff;font:16px/1.55 system-ui,sans-serif;margin:0}}
main{{max-width:42rem;margin:8vh auto;padding:0 5%}}a{{color:#82e6cb}}p{{color:#b6c5d7}}
h1{{font-size:clamp(1.3rem,4vw,1.8rem);line-height:1.25}}.button{{display:inline-block;font-weight:bold;
color:#062d28;background:#80ebca;padding:.7rem 1rem;border-radius:.5rem;text-decoration:none}}
table{{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}}
th,td{{padding:.6em .2em;text-align:right;border-bottom:1px solid #34445a}}:is(th,td):first-child{{text-align:left}}
</style><main><p>空洞骑士无缝联机 · Hollow Knight Seamless Co-op</p>
<h1>{title}</h1>{content}<p><a href="{WEB}/releases">所有版本 · All releases</a></p></main></html>
'''


def render(data, out):
    out.mkdir(parents=True, exist_ok=True)
    version = data['version']
    for label, name, value, color in [
        ('Downloads', 'downloads', f"{data['downloads']:,}", '#086854'),
        ('累计下载', 'downloads-zh', f"{data['downloads']:,}", '#086854'),
        ('Latest', 'version', version, '#195b99'),
        ('最新版本', 'version-zh', version, '#195b99'),
        ('Stars', 'stars', f"{data['stars']:,}", '#91540a')
    ]:
        (out / (name + '.svg')).write_text(badge(label, value, color), encoding='utf-8')

    # Assemble destinations only from our repository, strict numeric tag and known names.
    for kind, filename in files(version).items():
        url = f'{WEB}/releases/download/v{version}/{filename}'
        dest = out if kind == 'setup' else out / kind
        dest.mkdir(exist_ok=True)
        label = {'setup': '下载完整安装包 · Download Setup', 'manual': '手动包 · Manual ZIP',
                 'checksums': '校验清单 · SHA-256'}[kind]
        body = f'''<p>如果没有自动下载，请点击下方按钮。<br>If the download doesn’t start, use the button below.</p>
<a class="button" href="{url}">{label}</a><p>{filename}</p>'''
        (dest / 'index.html').write_text(page('Windows x64 · ' + version, body, url), encoding='utf-8')

    now = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%d %H:%M UTC')
    rows = ''.join(f"""<tr><td><a href="{WEB}/releases/tag/v{r['version']}">{r['version']}</a></td>
<td>{r['setup']:,}</td><td>{r['manual']:,}</td><td>{r['setup']+r['manual']:,}</td></tr>"""
                   for r in data['releases'])
    stats = f'''<p>{version} · {data['stars']:,} Stars · {now}</p>
<table><thead><tr><th>版本<br>Version</th><th>安装包<br>Setup</th><th>手动包<br>Manual</th>
<th>合计<br>Total</th></tr></thead><tbody>{rows}</tbody></table>
<p>统计 GitHub 两种安装包的下载次数，包含重复下载，不含游戏内增量更新。<br>
Counts Setup and Manual downloads including repeats. In-game updates are excluded.</p>
<a class="button" href="../">下载完整安装包 · Download Setup</a>'''
    (out / 'stats').mkdir(exist_ok=True)
    (out / 'stats/index.html').write_text(page(f"{data['downloads']:,} 次下载 · Downloads", stats), encoding='utf-8')
    (out / 'counts.json').write_text(json.dumps(data, indent=2) + '\n', encoding='utf-8')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    opts = parser.parse_args()
    stars = request('')['stargazers_count']
    event = {}
    if os.getenv('GITHUB_EVENT_NAME') == 'release':
        event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_bytes())
    for attempt in range(4):
        rows = list(releases())
        data = snapshot(rows, stars)
        if event.get('action') != 'published':
            break
        # A new release can briefly be missing from a cached listing.
        tag = event['release']['tag_name']
        if not TAG.fullmatch(tag) or any('v' + r['version'] == tag and r['complete'] for r in data['releases']):
            break
        if attempt == 3:
            raise ValueError('Published release missing required files or not yet listed')
        time.sleep(10)
    print('Latest', data['version'], 'ZIP downloads', data['downloads'], 'Stars', data['stars'])
    if os.getenv('GITHUB_EVENT_NAME') == 'schedule':
        try:
            with urllib.request.urlopen(SITE + 'counts.json', timeout=10) as response:
                if json.load(response) == data:
                    print('No changes since last deployment')
                    return
        except (OSError, ValueError):
            pass  # An unavailable previous snapshot should not prevent a fresh deployment.
    # A transient asset failure must not hold the Setup links on an old release.
    # Mark this snapshot incomplete so even unchanged counts retry on the next run.
    try:
        indexes = notices(data, rows)
    except (OSError, ValueError):
        print('::warning::Signed notice unavailable. Retry on the next site refresh.')
        data['notice_retry'] = True
        indexes = {}
    render(data, opts.directory)
    for channel, payload in indexes.items():
        target = opts.directory / 'updates' / channel
        target.mkdir(parents=True, exist_ok=True)
        (target / 'release.signed').write_bytes(payload)


if __name__ == '__main__':
    main()
