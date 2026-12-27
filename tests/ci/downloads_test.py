"""Exercise the public Pages generator without contacting GitHub or downloading a kit."""
import base64
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tooling'))
import downloads


def release(version, **fields):
    assets = [dict(name=name, size=64, download_count=index + 1, state='uploaded',
                   browser_download_url='https://example.invalid/ignore')
              for index, name in enumerate(downloads.files(version).values())]
    row = dict(id=version, tag_name='v' + version, draft=False, prerelease='-rc.' in version,
               published_at='2026-12-20', assets=assets)
    return row | fields


class DownloadChecks(unittest.TestCase):
    def test_notice_tracks(self):
        payloads = {}

        def signed(version):
            row = release(version)
            channel = 'preview' if row['prerelease'] else 'stable'
            body = (f'platform\nlayout\n{channel}\n{version}\n' + '\n' * 14).encode()
            payload = payloads[version] = base64.b64encode(bytes(64)) + body
            row['assets'].extend(dict(state='uploaded', name=name, size=len(payload), download_count=1,
                                      digest='sha256:' + hashlib.sha256(payload).hexdigest())
                                 for name in downloads.UPDATE_FILES)
            return row

        def build(*rows):
            return downloads.notices(downloads.snapshot(rows, 0), rows, payloads.__getitem__)

        stable, beta = signed('0.5.0'), signed('0.5.1-rc.35')
        self.assertEqual(build(beta), {'preview': payloads['0.5.1-rc.35']})
        self.assertEqual(build(stable, beta), {'stable': payloads['0.5.0'], 'preview': payloads['0.5.1-rc.35']})
        self.assertEqual(build(stable, beta, release('0.5.1-rc.36')), {'stable': payloads['0.5.0']})
        final = signed('0.5.1')
        self.assertEqual(build(beta, final), dict.fromkeys(('stable', 'preview'), payloads['0.5.1']))
        self.assertEqual(build(beta | {'draft': True}, stable), build(stable))
        payloads['0.5.1'] = payloads['0.5.1'][:-1] + b'!'
        with self.assertRaises(ValueError):
            build(final)

    def test_notice_uses_only_fixed_public_asset(self):
        with patch.object(downloads.urllib.request, 'urlopen') as get:
            downloads.signed_index('0.5.1')
            get.assert_called_once_with(downloads.WEB + '/releases/download/v0.5.1/Update-release.signed', timeout=15)
            get.return_value.__enter__.return_value.read.assert_called_once_with(downloads.INDEX_LIMIT + 1)

    def test_site_generation_and_network_failure(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, GITHUB_EVENT_NAME='push'), \
                patch('builtins.print'), \
                patch.object(sys, 'argv', ['downloads.py', tmp]), \
                patch.object(downloads, 'request', return_value={'stargazers_count': 1}), \
                patch.object(downloads, 'releases', return_value=[release('0.5.0')]), \
                patch.object(downloads, 'notices', side_effect=[OSError(), {'preview': b'unchanged'}]):
            downloads.main()
            root = Path(tmp)
            self.assertTrue((root / 'index.html').exists())
            self.assertTrue(json.loads((root / 'counts.json').read_bytes())['notice_retry'])
            downloads.main()
            self.assertEqual((root / 'updates/preview/release.signed').read_bytes(), b'unchanged')
            self.assertFalse((root / 'updates/stable').exists())
            self.assertNotIn('notice_retry', json.loads((root / 'counts.json').read_bytes()))

    def test_versions(self):
        rows = []
        for v in ('0.5.0-rc.9', '0.5.0-rc.10', '0.5.0-rc.25', '0.5.0-rc.26', '0.5.0', '0.5.1-rc.1'):
            rows.insert(0, release(v))
            for seq in (rows, reversed(rows)):
                self.assertEqual(downloads.snapshot(seq, 8)['version'], v)

    def test_ignore_invalid_or_unpublished(self):
        bad = [release('0.5.0-rc.026'), release('1.0.0', draft=True), release('1.0.1', published_at=None),
               release('1.1.0', prerelease=True), release('0.6.0-rc.2', prerelease=False),
               release('2.0.0+meta'), release('9.0.0/../x'), release('0.9.0-rc.' + '9'*90)]
        with self.assertRaises(ValueError):
            downloads.snapshot(bad, 0)
        self.assertEqual(downloads.snapshot(bad + [release('0.5.0-rc.25')], 8)['downloads'], 3)

    def test_incomplete_upload(self):
        old = release('0.5.0-rc.25')
        for i in range(3):
            for patch in (dict(state='new'), dict(size=0), dict(name='other.zip')):
                new = release('0.5.0-rc.26')
                new['assets'][i].update(patch)
                self.assertEqual(downloads.snapshot([new, old], 8)['version'], '0.5.0-rc.25')

    def test_pagination_and_count(self):
        rows = [release('0.1.' + str(i)) for i in range(101)]
        for name in ('Update-HKMP.bin', 'Update-release.signed', 'Source.zip', 'SeamlessCoop-Setup-9.9.9.zip'):
            rows[-1]['assets'].append(dict(name=name, size=20, state='uploaded', download_count=200))
        pages = {'/releases?per_page=100&page=1': rows[:100], '/releases?per_page=100&page=2': rows[99:]}
        data = downloads.snapshot(downloads.releases(pages.__getitem__), 9)
        self.assertEqual((data['version'], data['downloads'], data['stars']), ('0.1.100', 303, 9))

    def test_public_output(self):
        data = downloads.snapshot([release('0.5.0-rc.25'), release('0.5.0-rc.26')], 12)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            downloads.render(data, root)
            for kind, filename in downloads.files('0.5.0-rc.26').items():
                folder = root if kind == 'setup' else root / kind
                page = (folder / 'index.html').read_text(encoding='utf-8')
                target = downloads.WEB + '/releases/download/v0.5.0-rc.26/' + filename
                self.assertIn(f'content="0;url={target}"', page)
                self.assertIn(f'href="{target}"', page)
                self.assertNotIn('example.invalid', page)
            for name, value in [('version', data['version']), ('downloads', '6'), ('stars', '12')]:
                for lang in ([''] if name == 'stars' else ['', '-zh']):
                    svg = ET.parse(root / (name + lang + '.svg')).getroot()
                    self.assertTrue(svg.attrib['aria-label'].endswith(' ' + value))
            self.assertEqual(json.loads((root / 'counts.json').read_bytes()), data)
            self.assertIn('0.5.0-rc.25', (root / 'stats/index.html').read_text(encoding='utf-8'))


if __name__ == '__main__':
    unittest.main()
