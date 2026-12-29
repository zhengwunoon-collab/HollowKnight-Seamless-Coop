"""Public language checks. Font coverage needs a separate local game installation."""
import json
from pathlib import Path
import re
import sys
import unicodedata

ROOT = Path(__file__).resolve().parents[2]
GAME = ROOT / 'SeamlessCoop'
RESOURCE = GAME / 'Resource'
PLAYER = ROOT / 'tooling/player'
errors = []


def keys(items):
    values = {}
    for key, value in items:
        if key in values:
            errors.append(f'duplicate key {key}')
        values[key] = value
    return values


sys.path.insert(0, str(PLAYER))
from guides import LANGUAGES, STEPS, VERSION, render

# Exact accepted homographs and product/hardware names. No exemptions for
# paragraphs, individual languages or arbitrary text added to these keys.
SHARED = {
    'reportVersion': 'Mod {0} · API {1}', 'reportLink': '{0} · {1} ms',
    'slotBackup': 'Backup · {0}', 'partyHost': 'Host', 'partyLine': '{0}  ·  {1}  ·  {2} online  ·  {3}',
    'mixedSteam': 'Steam + IP', 'skinChoice': 'Skin  ·  {0}', 'cloak.original': 'Original',
    'cloak.orange': 'Orange', 'cloak.cyan': 'Cyan', 'cloak.magenta': 'Magenta',
    'watchLB': 'LB', 'watchRB': 'RB', 'watchLT': 'LT', 'watchRT': 'RT', 'watchMouseButton': 'Mouse {0}',
    'productTitle': 'Hollow Knight Seamless Co-op', 'title': 'Hollow Knight Seamless Co-op',
    'coopEntry': 'Seamless Co-op', 'portInput': 'Port', 'steam': 'Steam', 'backups': 'Backups',
    'host': 'Host', 'settings.TeamsEnabled': 'Teams', 'announcement': '<SERVER>: {0}', 'install': 'Installation',
}
ARGUMENT = re.compile(r'\{\d+(?::u)?\}|@[A-Za-z0-9]+')
COMMANDS = ('enable', 'disable', 'list', 'add', 'remove', 'on', 'off', 'prelist', 'clear',
            'None', 'Moss', 'Hive', 'Grimm', 'Lifeblood')


def catalog(path):
    labels = json.loads(path.read_text(encoding='utf-8-sig'), object_pairs_hook=keys)
    for key, row in labels.items():
        if not isinstance(row, list) or len(row) != len(LANGUAGES) or not all(isinstance(v, str) and v.strip() for v in row):
            errors.append(f'{path.name}: expected eleven translations for {key}')
            continue
        source = row[0]
        for language, text in zip(LANGUAGES, row):
            item = f'{path.name} {language} {key}'
            plain = ARGUMENT.sub('', text)
            if (sorted(ARGUMENT.findall(source)) != sorted(ARGUMENT.findall(text))
                    or any(c in plain for c in '{}@') or source.count('\n') != text.count('\n')):
                errors.append(f'{item}: invalid formatting or placeholder')
            if text != unicodedata.normalize('NFC', text) or re.search(r'[\x00-\x09\x0b-\x1f\ufffd\ud800-\udfff]', text):
                errors.append(f'{item}: invalid Unicode')
            if language != 'EN' and text == source and re.search('[A-Za-z]{2,}', plain) and SHARED.get(key) != source:
                errors.append(f'{item}: untranslated')
            if language not in ('ZH', 'ZH_TW', 'JA', 'KO') and re.search('[\u3040-\u30ff\u4e00-\u9fff\uac00-\ud7af]', text):
                errors.append(f'{item}: unexpected script')
            if key.endswith('Usage'):
                for command in COMMANDS:
                    token = r'(?<![\w-])' + command + r'(?![\w-])'
                    if re.search(token, source) and not re.search(token, text):
                        errors.append(f'{item}: changed command {command}')
            if key != 'byteValue' and (re.search(r'<(?![^<>\n]+>)|(?<![^<])>|<(?:/?(?:b|i|color|size|quad|material))\b', text, re.I)
                                      or text.count('<') != text.count('>')):
                errors.append(f'{item}: broken markup')
    return labels


ui = catalog(RESOURCE/'campaign-menu.json')
system = catalog(RESOURCE/'system-messages.json')
setup = catalog(PLAYER/'setup.json')
guide = catalog(PLAYER/'guides.json')
references = {GAME: [], PLAYER: []}
for path in (GAME/'Ui/CampaignMenu.cs', PLAYER/'PlayerLanguage.cs'):
    match = re.search(r'(?:Languages|Codes) = \{([^}]+)\}', path.read_text(encoding='utf-8-sig'))
    if not match or re.findall(r'"([A-Z_]+)"', match[1]) != LANGUAGES:
        errors.append(f'{path}: language index mismatch')
legacy = set()
for key in [*json.loads((RESOURCE/'admission.json').read_text(encoding='utf-8')),
            *(f.name[:-len('-message.json')] for f in RESOURCE.glob('*-message.json'))]:
    legacy.add('legacy.' + key)
    if 'legacy.' + key not in system:
        errors.append('missing network refusal ' + key)

# Only display calls. Stable GameObject names, protocol messages, log diagnostics,
# player input, native scene/FSM names and configuration identifiers are not UI.
sinks = re.compile(r'(?:\b(?:SetText|AddMessage|ShowMessage|SendMessage|SetFeedbackText|'
                   r'SetButtonText|AddChatMessage|WriteLine|ShowNotification|MessageBox\.Show)'
                   r'\(\s*(?:(?:id|Color\.\w+|_\w+|this),\s*)?|'
                   r'(?:\.text|\bLabel|\bText|\.Description|\bConnectionRejectedMessage|'
                   r'\bDescription|\bPlaceholder|\bValues)\s*=\s*\[?)\$?\"[^\"\n]*[a-zA-Z\u4e00-\u9fff]')
for base in [GAME, PLAYER]:
    paths = list(base.rglob('*.cs'))
    if base == PLAYER:
        paths.append(ROOT / 'tooling/steam_qualification/Collect.cs')
    for path in paths:
        if any(k in path.parts for k in ['bin', 'obj']):
            continue
        source = path.read_text(encoding='utf-8-sig')
        references[base].append(source)
        for number, line in enumerate(source.splitlines(), 1):
            if line.strip().startswith('//'):
                continue
            if sinks.search(line):
                errors.append(f'{path.relative_to(ROOT)}:{number} hardcoded display text')
        checks = [(r'\b(?:L|Failure)\("([^"]+)"', setup)] if base == PLAYER else [
            (r'\b(?:Label|NotifyEnd|SteamError|ReturnFromSteam)\("([^"]+)"(?!\s*\+)', ui),
            (r'ModMenuSetting\("([^"]+)",', ui), (r'ModMenuSetting\("[^"]+", "([^"]+)"', ui),
            (r'SystemText.Wire\("([^"]+)"', system)]
        for pattern, table in checks:
            for key in re.findall(pattern, source):
                # Helper failures are internal reason codes. The game maps them to localized labels.
                if path.parent == PLAYER/'update' and key in {
                        'invalid', 'platform', 'signature', 'hash', 'size', 'expired', 'current', 'network'}:
                    continue
                if key not in table:
                    errors.append(f'{path.name}: missing {key}')

for prop in re.findall(r'\[ModMenuSetting\([^\n]+\]\s+public (?:bool|byte) (\w+) \{', (GAME/'Game/Settings/ServerSettings.cs').read_text(encoding='utf-8-sig')):
    for suffix in ['', '.hint']:
        if 'settings.' + prop + suffix not in ui:
            errors.append('setting ' + prop + suffix)
for name in ['mapPlayers', 'mapAlways', 'mapCompass']:
    if name not in ui:
        errors.append('teammate map setting ' + name)
dynamic = {'cloak.' + name for name in
           'original red orange yellow lime green teal cyan blue purple magenta pink brown white gray black'.split()}
# These are embedded as a resource in the optional local helper.
dynamic.update(['updateInstalled', 'updateRepair', 'reportPreview'])
dynamic.update('matchStage' + str(n) for n in range(4))
dynamic.update('matchGain' + str(n) for n in range(12))
for key in dynamic - ui.keys():
    errors.append(f'missing dynamic key {key}')
for table, base, implicit in [(ui, GAME, dynamic), (system, GAME, legacy), (setup, PLAYER, set()),
                              (guide, PLAYER, {f't{i:02}' for i in range(1, 14)})]:
    source = (PLAYER/'guides.py').read_text(encoding='utf-8') if table is guide else '\n'.join(references[base])
    for key in table.keys() - implicit:
        if f'"{key}"' not in source and (table is not guide or f"'{key}'" not in source):
            errors.append(f'obsolete key {key}')

for language, manual, checklist in render():
    # Detailed EN/ZH guides are hand-written. Keep their instructions in sync
    # with the rendered menu labels as well as the generated introductions.
    index = LANGUAGES.index(language)
    instructions = ' '.join(manual.decode('utf-8-sig').split())
    actions = ['coopEntry', 'hostSteam', 'steamPrivate', 'partners', 'steamInvite']
    if language in ('EN', 'ZH'):
        actions.extend(['create', 'load'])
    for key in actions:
        if ' '.join(ui[key][index].split()) not in instructions:
            errors.append(f'{language}: manual missing current action {key}')
    for raw in [manual, checklist]:
        text = raw.decode('utf-8-sig')
        if len(text) < 300 or '@' in text or VERSION not in text:
            errors.append(f'{language}: incomplete or outdated player document')
    steps = re.findall(r'(?m)^□ (\d+) +(T[\dT/]+)', checklist.decode('utf-8-sig'))
    if steps != [(f'{i:02}', test) for i, test in enumerate(STEPS, 1)]:
        errors.append(f'{language}: operator checklist steps differ')

if errors:
    raise SystemExit('\n'.join(errors))
print(f'PASS {len(LANGUAGES)} languages: {len(ui)} UI, {len(system)} system, {len(setup)} Setup, '
      f'{len(guide)} guide rows and 11 player/checklist pairs')
