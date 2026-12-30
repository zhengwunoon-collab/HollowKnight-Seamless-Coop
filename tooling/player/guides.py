"""Render UTF-8 player guides using the exact labels embedded in Setup and the mod."""
import json
from pathlib import Path
import re

HERE = Path(__file__).resolve().parent
VERSION = re.search(r'<Version>([^<]+)</Version>', (HERE.parents[1]/'SeamlessCoop/SeamlessCoop.csproj').read_text())[1]
LANGUAGES = 'EN ZH ES DE FR IT JA KO PT RU ZH_TW'.split()
STEPS = ('T30/T34 T30 T31 T30/T31 T31/T33 T30/T34 T32 T33 T30/T33 '
         'T33 T30/T33 T30/T33/T34 T32').split()


def render():
    def load(path):
        return json.loads(path.read_text(encoding='utf-8-sig'))

    labels = load(HERE.parents[1]/'SeamlessCoop/Resource/campaign-menu.json')
    labels.update(load(HERE/'setup.json'))
    guide = load(HERE/'guides.json')
    for index, code in enumerate(LANGUAGES):
        # Retain the detailed local recovery notes and route log examples in
        # the two original manuals. Keep new guides in one aligned table.
        def text(key):
            return re.sub(r'@([a-zA-Z0-9]+)', lambda m: labels[m[1]][index], guide[key][index])

        if code in ('EN', 'ZH'):
            manual, checklist = ((HERE/f'{stem}-{code}.txt').read_bytes().replace(b'@VERSION', VERSION.encode())
                                 for stem in ('Readme', 'Steam'))
            yield code, manual + ('\r\n' + text('heroOption') + '\r\n').encode('utf-8'), checklist
            continue

        def heading(key):
            title = text(key)
            return title + '\n' + '─' * len(title)

        def document(blocks):
            return ('\r\n\r\n'.join(block.replace('\n', '\r\n') for block in blocks) + '\r\n').encode('utf-8-sig')

        title = labels['title'][index] + f' · {VERSION} · Windows · Steam 1.5.12620'
        manual = document([
            title, heading('install'), text('close'), text('setup'), text('offlineUpdate'), text('githubUpdate'),
            text('manual'), text('conflict'), text('heroOption'),
            text('saves') + '\n' + r'%LOCALAPPDATA%\SeamlessCoopSteam\Profile', text('privacy'), text('help'),
            heading('play'), text('host'), text('join'), text('party'), text('options'),
            text('map'), labels['signals'][index] + '\n' + '  ·  '.join(
                f'{slot} {arrow} {labels[key][index]}' for slot, (arrow, key) in enumerate(zip(
                    '↑←→↓', ('signalRally', 'signalHeal', 'signalAttack', 'signalQuestion')), 1)
            ) + '\n' + text('pad'),
            text('combat'), text('skin') + '\n' + r'hollow_knight_Data\Managed\Mods\SeamlessCoop\CustomKnight',
            text('skinShare'), 'LICENSE · THIRD_PARTY.md · Source.zip (GitHub) · Source/ (Nexus)'
        ])
        checklist = document([title, text('test'), text('collect')] + [
            f'□ {i:02}  {scenario}    ' + text(f't{i:02}') for i, scenario in enumerate(STEPS, 1)
        ])
        yield code, manual, checklist
