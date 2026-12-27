"""Assemble the offline reader from a clean python.org Windows x64 build and pinned wheels.

Keep Python and all importable modules in one private, inspectable directory.
No pip, PATH lookup, registry changes, one-file extractor or downloaded code.
"""
from pathlib import Path
import sys

WHEELS = {
    'unitypy-1.25.4': ['UnityPy'], 'pillow-13.0.0': ['PIL'],
    'attrs-26.1.0': ['attr', 'attrs'], 'fsspec-2026.9.0': ['fsspec'],
    'tpk_ar-0.2.4': ['tpk_ar'], 'lz4-4.4.5': ['lz4'],
    'brotli-1.2.1': ['brotli.py', '_brotli.cp312-win_amd64.pyd']
}
PACKAGES = 'asyncio collections concurrent ctypes email encodings http importlib json logging re urllib zipfile xml html multiprocessing'.split()
EXTENSIONS = '_asyncio _bz2 _ctypes _decimal _elementtree _hashlib _lzma _multiprocessing _overlapped _queue _socket _ssl _uuid _wmi pyexpat select unicodedata'.split()


def files(root, generator):
    base = Path(sys.base_prefix)
    if sys.version_info[:3] != (3, 12, 10) or sys.maxsize < 2**32 or sys.platform != 'win32':
        raise ValueError('Build the reader using pinned Windows x64 CPython 3.12.10')
    content = {'python312._pth': b'.\r\nLib\r\n',
               'TypeTreeGeneratorAPI.dll': generator.read_bytes(),
               'prepare_views.py': Path(__file__).with_name('prepare_views.py').read_bytes()}
    notices = {'Python/LICENSE.txt': (base/'LICENSE.txt').read_bytes()}

    def include(path, parent):
        name = path.relative_to(parent).as_posix()
        if path.is_symlink() or name in content or not path.resolve().is_relative_to(parent.resolve()):
            raise ValueError(name)
        content[name] = path.read_bytes()

    for name in ['python.exe', 'python3.dll', 'python312.dll', 'vcruntime140.dll', 'vcruntime140_1.dll']:
        include(base/name, base)
    for name in [x+'.pyd' for x in EXTENSIONS] + ['libffi-8.dll', 'libcrypto-3.dll', 'libssl-3.dll', 'zlib1.dll']:
        include(base/'DLLs'/name, base/'DLLs')
    for path in sorted((base/'Lib').glob('*.py')):
        if path.stem in sys.stdlib_module_names:
            include(path, base)
    for name in PACKAGES:
        for path in sorted((base/'Lib'/name).rglob('*.py')):
            if 'test' not in path.relative_to(base/'Lib').parts:
                include(path, base)

    for dist, names in WHEELS.items():
        info = root/(dist+'.dist-info')
        docs = [p for p in sorted(info.rglob('*')) if p.is_file() and
                p.name.upper().startswith(('LICENSE', 'NOTICE', 'COPYING'))]
        if not docs:
            raise ValueError('Missing distribution or notices for '+dist)
        for doc in docs:
            notices[dist+'/'+doc.name+'.txt'] = doc.read_bytes()
        for name in names:
            module = root/name
            for path in sorted(module.rglob('*')) if module.is_dir() else [module]:
                if path.suffix not in ('.py', '.pyd', '.tpk') or not path.is_file():
                    continue
                if name == 'PIL' and path.suffix == '.pyd' and not path.name.startswith('_imaging.'):
                    continue
                include(path, root)
    return content, {'docs/licenses/PrepareViews/'+name: data for name, data in notices.items()}
