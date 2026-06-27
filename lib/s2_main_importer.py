import functools
import glob
import json
import os
import posixpath
import random
import re
import string
import traceback
from dataclasses import dataclass
from math import asin, pi, atan2, cos, sqrt
from time import time, strftime, gmtime
from typing import Any, Dict, List, Optional, Set, Tuple

# CS2MapToolV2 runs outside Unreal — substitute a no-op stub for `unreal` so
# Adenex's verbatim Script4 logic (decompile orchestration, worldnode/entity
# parsing, materials/textures pipeline) runs unmodified. UE-only side effects
# (dialogs, notifications, slow-task bars, widget logs) become stdout prints.
try:  # pragma: no cover - real Unreal import only inside UE5 editor
    import unreal  # type: ignore
    _HAS_UNREAL = True
except ImportError:
    import sys as _sys, os as _os
    _sys.path.insert(0, _os.path.dirname(_os.path.abspath(__file__)))
    import _unreal_stub as unreal  # type: ignore
    _HAS_UNREAL = False

try:
    import PIL
except Exception as e:
    caption = "Decompiler"
    text = ("The 'PIL' module is required to create ORM textures. "
            "Make sure it's installed and importable in the UE Python environment.")
    unreal.EditorDialog.show_message(unreal.Text(caption), unreal.Text(text), unreal.AppMsgType.OK, unreal.AppReturnType.OK)
    raise RuntimeError(text) from e

# adenexlib lives next to this file in lib/. The path was added above when
# running outside UE5; inside UE5, adenexlib is on the Python path via the
# DefaultEngine.ini AdditionalPaths setting.
try:
    import adenexlib as adl
except Exception as e:
    caption = "Decompiler"
    text = ("The 'adenexlib' module is required to run the script. "
            "Make sure it's installed and importable.")
    unreal.EditorDialog.show_message(unreal.Text(caption), unreal.Text(text), unreal.AppMsgType.OK, unreal.AppReturnType.OK)
    raise RuntimeError(text) from e

from PIL import Image
from adenexlib import log, timed, log_execution_times

# =============================================================================
# Configuration
# =============================================================================

WIDGET_CAPTION = "Decompiler"

if adl.version < 16:
    text = "Adenexlib version 16 or higher is required to run this script."
    unreal.EditorDialog.show_message(unreal.Text(WIDGET_CAPTION), unreal.Text(text), unreal.AppMsgType.OK, unreal.AppReturnType.OK)
    raise RuntimeError(text)


@dataclass
class ScriptConfig:
    """All user-facing settings. Edit defaults here or inject from Blueprint."""
    game: str = 'CS2'  # 'CS2' | 'HL:Alyx' | 'Dota2'
    map_name: str = ''
    decompiler_path: str = ''
    game_folder: str = ''
    game_decompiled_folder: str = ''
    map_vpk_file: str = ''
    extended_log: bool = True
    widget_version: float = 0.0
    force_redecompile_textures: bool = False  # Force re-decompile ALL textures from VPK, overwriting files on disk (use after game update)


# =============================================================================
# BP globals (written by run(), consumed by Blueprint)
# =============================================================================

bp_success: bool = False
bp_models_filepath: str = ""
bp_skybox_vpk_file: str = ""
bp_map_dir: str = ""


def normalize_resource_reference(value: Any) -> Any:
    """Unwrap Source 2 resource_name:"path" strings into plain resource paths."""
    if not isinstance(value, str):
        return value
    text = value.strip().strip('"')
    if text.lower().startswith('resource_name:'):
        text = text.split(':', 1)[1].strip().strip('"')
        return posixpath.normpath(text)
    return text


# =============================================================================
# UE subsystem initialisation (runs once at import time)
# =============================================================================

start_time = time()

unreal.PyToolkitBPLibrary.register_widget_message_log()
unreal.PyToolkitBPLibrary.reset_widget_message_log(f"{WIDGET_CAPTION}Log")

adl.reset_execution_stats()
adl.reset_assets_cache()
adl.reset_errors()
adl.reset_logs()
adl.enable_timed_logging(False)

if hasattr(unreal, "log"):
    unreal.log(f"[Init] {WIDGET_CAPTION} module imported.")


# =============================================================================
# Helpers
# =============================================================================

def log_part(message: str) -> None:
    log(f'================= {message} =================')


def abort(message: str, *, log_prefix: str = "[Main]") -> None:
    """Log an error, show a modal Unreal dialog, and raise SystemExit."""
    log(f"{log_prefix} {message}", error=True)
    notification_time = time() - start_time + 10
    unreal.PyToolkitBPLibrary.show_notification(
        f"{WIDGET_CAPTION} finished with errors!\\n"
        "Check Output Log for details.",
        expire_duration=notification_time,
        completion_state=unreal.State.FAIL,
    )
    adl.show_unreal_message(WIDGET_CAPTION, message, should_break=True)


@functools.lru_cache(maxsize=512)
def _srgb_to_linear_tuple(srgb_tuple: tuple) -> tuple:
    # Historical name, but Source rendercolor / m_vTintColor bytes are already
    # authored as tint multipliers. Gamma-decoding them makes 106 become 0.144
    # instead of 0.416 and crushes prop colors. Normalize only.
    srgb_list = list(srgb_tuple)
    if len(srgb_list) == 3:
        srgb_list.append(1.0)
    if all(x == 0 for x in srgb_list):
        return (1.0, 1.0, 1.0, 1.0)
    result = []
    for x in srgb_list:
        n = x if x <= 1 else x / 255.0
        result.append(max(0.0, min(float(n), 1.0)))
    return tuple(result)


def srgb_to_linear_list(srgb_list: list) -> list:
    return list(_srgb_to_linear_tuple(tuple(srgb_list)))


# =============================================================================
# Validation
# =============================================================================

def validate_config(cfg: ScriptConfig) -> dict:
    """
    Validate every field the rest of the script depends on.
    Returns a dict of normalised paths on success.
    Calls abort() (which raises) on any failure.
    """
    if not cfg.map_name:
        abort("Map name is empty.", log_prefix="[Validate]")

    decompiler_path = os.path.normpath(cfg.decompiler_path)
    if not decompiler_path.endswith("CLI.exe"):
        abort("Decompiler path is wrong. Use CLI, not Source2Viewer", log_prefix="[Validate]")
    game_folder = os.path.normpath(cfg.game_folder)
    game_decompiled_folder = os.path.normpath(cfg.game_decompiled_folder)
    map_vpk_file = os.path.normpath(cfg.map_vpk_file)

    if cfg.game == 'CS2':
        game_exe = rf"{game_folder}\\game\\bin\\win64\\cs2.exe"
        prefix = rf"{game_folder}\\game\\csgo"
    elif cfg.game == 'HL:Alyx':
        game_exe = rf"{game_folder}\\game\\bin\\win64\\hlvr.exe"
        prefix = rf"{game_folder}\\game\\hlvr"
    elif cfg.game == 'Dota2':
        game_exe = rf"{game_folder}\\game\\bin\\win64\\dota2.exe"
        prefix = rf"{game_folder}\\game\\dota"
    else:
        abort(f"Unsupported game: {cfg.game!r}", log_prefix="[Validate]")

    if not os.path.isfile(game_exe):
        abort(f"Game folder's path is wrong — cannot find: {game_exe}", log_prefix="[Validate]")

    pak01_dir_vpk_file = rf"{prefix}\\pak01_dir.vpk"

    return {
        'decompiler_path': decompiler_path,
        'game_folder': game_folder,
        'game_decompiled_folder': game_decompiled_folder,
        'map_vpk_file': map_vpk_file,
        'prefix': prefix,
        'pak01_dir_vpk_file': pak01_dir_vpk_file,
    }


# =============================================================================
# IO / Parsing helpers
# =============================================================================

def read_decompiler_output_paths(sub_process, extension: str) -> list:
    # Accept both `"path.ext"` (current Source2Viewer-CLI) and `\"path.ext\"`
    # (older/escape-printed builds Adenex was originally written against).
    pattern = rf'.+\\?"(.+{extension})\\?"'
    results = []
    for line in sub_process.stdout.splitlines():
        if "Dump written" in line:
            match = re.search(pattern, line.strip())
            if match:
                results.append(match.group(1))
    return results


_STRIP_PAIRS = [
    ('m_keyValueText', 'm_ExtParts', 1),
    ('m_extraVertexStreams', 'm_layerNames', 0),
    ('message', 'classname', 0),
    ('m_dynamicParams', 'm_intAttributes', 0),
    ('m_refMeshGroupMasks', 'm_meshGroups', 0),
]


def _strip_sections(text: str) -> str:
    lines = text.split('\n')
    for start_key, end_key, offset in _STRIP_PAIRS:
        s = e = None
        for i, line in enumerate(lines):
            if s is None and start_key in line:
                s = i
            elif s is not None and end_key in line:
                e = i
                break
        if s is not None and e is not None:
            del lines[s:max(s, e - offset)]
    return '\n'.join(lines)


def _preprocess_dump(text: str) -> str:
    """Stage 1: clean raw Source2Viewer block-dump text before tokenising."""

    text = _strip_sections(text)

    # Strip hex byte sequences like "43 4F 4C 4F 52 00 00"
    text = re.sub(r'(?:\b[0-9A-Fa-f]{2}\s){2,}', '', text)
    # Strip lines with 6+ consecutive quotes
    text = re.sub(r'.+?"{6,}.+\n', '', text)
    # resource:"path" / resource_name:"path" → bare quoted string
    text = re.sub(r'resource(?:_name)?:"(.*?)"', r'"\1"', text)
    # null → sentinel (parser converts "__NULL__" → 0)
    text = text.replace('null', '"__NULL__"')
    # Special float sentinels
    text = re.sub(r'\b-Infinity\b', '""', text)
    text = re.sub(r'\bInfinity\b', '""', text)
    text = re.sub(r'\bNaN\b', '""', text)
    # Strip hashes, normalise backslashes
    text = text.replace('#', '').replace('\\', '/')
    return text


# Token type constants
_TK_LBRACE = 'LBRACE'
_TK_RBRACE = 'RBRACE'
_TK_LBRACK = 'LBRACK'
_TK_RBRACK = 'RBRACK'
_TK_EQUAL = 'EQUAL'
_TK_COMMA = 'COMMA'
_TK_STRING = 'STRING'
_TK_NUMBER = 'NUMBER'
_TK_IDENT = 'IDENT'
_TK_EOF = 'EOF'

_TOKEN_RE = re.compile(
    r'(?P<STRING>"(?:[^"\\]|\\.)*")'
    r'|(?P<NUMBER>-?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)'
    r'|(?P<LBRACE>\{)'
    r'|(?P<RBRACE>\})'
    r'|(?P<LBRACK>\[)'
    r'|(?P<RBRACK>\])'
    r'|(?P<EQUAL>=)'
    r'|(?P<COMMA>,)'
    r'|(?P<IDENT>[A-Za-z_][A-Za-z0-9_.:/\\-]*)'
    r'|(?P<WS>\s+)',
    re.DOTALL
)


def _tokenize(text: str) -> list:
    tokens = []
    for m in _TOKEN_RE.finditer(text):
        kind = m.lastgroup
        if kind == 'WS':
            continue
        tokens.append((kind, m.group()))
    tokens.append((_TK_EOF, ''))
    return tokens


class _Parser:
    def __init__(self, tokens: list):
        self._tokens = tokens
        self._pos = 0

    def _peek(self):
        return self._tokens[self._pos]

    def _consume(self, expected_kind=None):
        kind, val = self._tokens[self._pos]
        if expected_kind and kind != expected_kind:
            raise ValueError(f"Expected {expected_kind}, got {kind!r} ({val!r}) at token {self._pos}")
        self._pos += 1
        return val

    def _skip_commas(self):
        while self._peek()[0] == _TK_COMMA:
            self._pos += 1

    def parse_value(self) -> Any:
        kind, val = self._peek()

        if kind == _TK_LBRACE:
            return self.parse_object()
        if kind == _TK_LBRACK:
            return self.parse_array()

        if kind == _TK_STRING:
            self._pos += 1
            inner = val[1:-1].replace('\\"', '"').replace('\\\\', '\\')
            if inner == '__NULL__':
                return 0
            return inner

        if kind == _TK_NUMBER:
            self._pos += 1
            if '.' in val or 'e' in val.lower():
                return float(val)
            return int(val)

        if kind == _TK_IDENT:
            self._pos += 1
            if val == 'true':
                return True
            if val == 'false':
                return False
            if val == 'null':
                return 0
            return val

        raise ValueError(f"Unexpected token {kind!r} ({val!r}) at position {self._pos}")

    def parse_object(self) -> dict:
        self._consume(_TK_LBRACE)
        result = {}
        while self._peek()[0] != _TK_RBRACE:
            if self._peek()[0] == _TK_EOF:
                raise ValueError("Unexpected EOF inside object")
            self._skip_commas()
            if self._peek()[0] == _TK_RBRACE:
                break
            kind, val = self._peek()
            if kind in (_TK_IDENT, _TK_STRING):
                self._pos += 1
                key = val[1:-1] if kind == _TK_STRING else val
            else:
                raise ValueError(f"Expected key (IDENT or STRING), got {kind!r} ({val!r})")
            self._skip_commas()
            self._consume(_TK_EQUAL)
            self._skip_commas()
            value = self.parse_value()
            result[key] = value
            self._skip_commas()
        self._consume(_TK_RBRACE)
        return result

    def parse_array(self) -> list:
        self._consume(_TK_LBRACK)
        result = []
        while self._peek()[0] != _TK_RBRACK:
            if self._peek()[0] == _TK_EOF:
                raise ValueError("Unexpected EOF inside array")
            self._skip_commas()
            if self._peek()[0] == _TK_RBRACK:
                break
            value = self.parse_value()
            result.append(value)
            self._skip_commas()
        self._consume(_TK_RBRACK)
        return result

    def parse(self) -> Any:
        return self.parse_value()


def parse_decompiled_data(filename: str, console_lines: list, output_path: str = '') -> Optional[dict]:
    """Parse Source2Viewer block dump into Python dict. Proper recursive descent parser, no eval()."""
    input_text = '\n'.join(console_lines)
    cleaned_text = _preprocess_dump(input_text)

    try:
        tokens = _tokenize(cleaned_text)
        parser = _Parser(tokens)
        decompiled_data = parser.parse()
    except Exception:
        if filename:
            log(f'[IO] Failed to parse file "{filename}"', error=True)
            abs_filename = os.path.abspath(filename)
            basefolder = os.path.dirname(abs_filename)
            if basefolder:
                os.makedirs(basefolder, exist_ok=True)
            with open(f'{abs_filename}.txt', 'w') as f:
                f.write(cleaned_text)
        return None

    if output_path:
        log(f'[IO] JSON for decompiled data wrote to {output_path}')
        with open(output_path, 'w') as f:
            json.dump(decompiled_data, f, indent=4)

    return decompiled_data


# =============================================================================
# vwnod parser (fast, regex-based)
# =============================================================================

_VWNOD_TOKEN_RE = re.compile(
    r'(?P<COMMENT>//[^\n]*|#[^\n]*)'
    r'|(?P<RES>resource(?:_name)?:"(?:[^"\\]|\\.)*")'
    r'|(?P<STR>"(?:[^"\\]|\\.)*")'
    r'|(?P<NUM>-?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)'
    r'|(?P<LBRACE>\{)'
    r'|(?P<RBRACE>\})'
    r'|(?P<LBRACK>\[)'
    r'|(?P<RBRACK>\])'
    r'|(?P<EQ>=)'
    r'|(?P<SEP>[,\n])'
    r'|(?P<ID>[A-Za-z_][A-Za-z0-9_.:/\\-]*)'
    r'|(?P<WS>[ \t\r]+)',
    re.DOTALL,
)

_VWNOD_KEYWORDS: dict[str, Any] = {
    'true': True, 'false': False,
    'null': None, 'none': None,
    'nan': None, 'infinity': None,
}


def parse_vwnod_text(filename: str, text_lines, output_path: str = '') -> Optional[dict]:
    """
    Parse a Source2Viewer vwnod DATA block into a Python dict.
    Regex-based tokenizer; error-tolerant (returns partial dict on bad input).
    resource:"path" refs → plain strings. null/nan/infinity → None.
    Handles both braced { ... } and implicit key = value top-level formats.
    """
    tokens: list[tuple[str, Any]] = []
    for m in _VWNOD_TOKEN_RE.finditer('\n'.join(text_lines)):
        kind = m.lastgroup
        if kind in ('WS', 'COMMENT'):
            continue
        if kind == 'SEP':
            tokens.append(('SEP', None))
        elif kind == 'STR':
            raw = m.group()
            tokens.append(('STR', raw[1:-1].replace('\\"', '"').replace('\\\\', '\\')))
        elif kind == 'RES':
            raw = m.group()
            inner = raw[raw.index('"') + 1:-1].replace('\\"', '"').replace('\\\\', '\\')
            tokens.append(('STR', inner))
        elif kind == 'NUM':
            s = m.group()
            try:
                v: Any = float(s) if any(c in s for c in '.eE') else int(s)
            except ValueError:
                v = s
            tokens.append(('NUM', v))
        elif kind == 'ID':
            s = m.group()
            kw = s.lower()
            tokens.append(('LIT', _VWNOD_KEYWORDS[kw]) if kw in _VWNOD_KEYWORDS else ('ID', s))
        else:
            tokens.append((kind, None))
    tokens.append(('EOF', None))

    pos = [0]

    def cur() -> tuple[str, Any]:
        return tokens[pos[0]]

    def advance() -> None:
        if pos[0] < len(tokens) - 1:
            pos[0] += 1

    def skip_sep() -> None:
        while cur()[0] == 'SEP':
            advance()

    def parse_value() -> Any:
        skip_sep()
        k, v = cur()
        if k == 'LBRACE':
            return parse_object(True)
        if k == 'LBRACK':
            return parse_list()
        if k in ('STR', 'NUM', 'LIT', 'ID'):
            advance()
            return v
        advance()
        return None

    def parse_object(braced: bool) -> dict:
        obj: dict[str, Any] = {}
        if braced:
            advance()  # consume {
        while True:
            skip_sep()
            k, v = cur()
            if k == 'EOF' or (braced and k == 'RBRACE'):
                if k == 'RBRACE':
                    advance()
                break
            if not braced and k in ('RBRACE', 'RBRACK'):
                advance()
                continue
            if k != 'ID':
                advance()
                continue
            key = v
            advance()
            skip_sep()
            if cur()[0] != 'EQ':
                continue
            advance()  # consume =
            obj[key] = parse_value()
        return obj

    def parse_list() -> list:
        arr: list[Any] = []
        advance()  # consume [
        while True:
            skip_sep()
            if cur()[0] in ('RBRACK', 'EOF'):
                if cur()[0] == 'RBRACK':
                    advance()
                break
            arr.append(parse_value())
        return arr

    skip_sep()
    result = parse_value() if cur()[0] == 'LBRACE' else parse_object(False)

    if output_path:
        with open(output_path, 'w') as f:
            json.dump(result, f, indent=4)

    return result


_vmdl_materials_cache: dict[str, set] = {}


def read_vmdl_materials(file_: str) -> set:
    if file_ in _vmdl_materials_cache:
        return _vmdl_materials_cache[file_]
    all_materials = set()
    mat_lines = []
    with open(file_, errors="ignore") as file:
        for line in file:
            if 'MBUF' in line:
                break
            mat_lines.extend(line.replace('\x00', ' ').split(' '))
    vmat = [f.replace('.vmat', '') for f in mat_lines
            if f.endswith('.vmat') and (f.startswith('materials/') or
                                        f.startswith('models/')   or
                                        f.startswith('weapons/'))]
    for v in vmat:
        if not adl.check_ascii(v):
            continue
        all_materials.add(v)
    _vmdl_materials_cache[file_] = all_materials
    return all_materials


_vpk_files_cache: dict[str, list] = {}


@timed
def get_vpk_files(vpk_file: str, decompiler_path: str) -> list:
    if vpk_file in _vpk_files_cache:
        return _vpk_files_cache[vpk_file]
    result = adl.subprocess_run([decompiler_path, '-i', vpk_file, '--vpk_list'])
    files = []
    for f in result.stdout.split('\n'):
        f = f.strip()
        if not f:
            continue
        if ' CRC' in f:
            f = f.split(' CRC')[0]
        files.append(f)
    _vpk_files_cache[vpk_file] = files
    return files


# =============================================================================
# Decompilation
# =============================================================================

def decompile_vpk_files(vpk_path: str, output_list: list, decompiler_path: str, game_decompiled_folder: str, st=None):
    def decompile_and_collect(extension: str):
        if st:
            st.enter_progress_frame(1)
        command = [decompiler_path, '-i', vpk_path, '-o', game_decompiled_folder, '--vpk_extensions', extension]
        if extension == 'vents_c':
            command.append('--vpk_decompile')
            result = adl.subprocess_run(command)
            output_list.extend(read_decompiler_output_paths(result, '.vents'))
        else:
            result = adl.subprocess_run(command)
            output_list.extend(read_decompiler_output_paths(result, f'.{extension}'))

    for ext in ['vmdl_c', 'vmesh_c', 'vmap_c', 'vrman_c', 'vents_c', 'vwnod_c', 'vpk']:
        log(f'Decompiling .{ext}', depth=1)
        decompile_and_collect(ext)


def decompile_vwnod_files(decompiled_files: list, output_list: list, decompiler_path: str, game_decompiled_folder: str):
    for vwnod_c_filepath in decompiled_files:
        compiled_file_data = adl.subprocess_run([decompiler_path, '-i', vwnod_c_filepath, '-b', 'DATA'])
        lines = compiled_file_data.stdout.splitlines()
        data_start = lines.index('{')
        vwnod = parse_vwnod_text(vwnod_c_filepath, lines[data_start:], output_path=vwnod_c_filepath.replace('.vwnod_c', '.json'))
        output_list.append(vwnod)


def decompile_props(vpk_path: str, entity_props_list: list, decompiler_path: str, game_decompiled_folder: str):
    if entity_props_list:
        adl.subprocess_run([decompiler_path, '-i', vpk_path, '-f', ",".join(entity_props_list), '-o', game_decompiled_folder])


import os


def verify_decompiled_textures(textures_list: list, game_decompiled_folder: str) -> dict:
    missing = []
    found = 0

    for texture_relpath in textures_list:
        # texture_relpath: "materials/models/foo/bar.vtex"
        base_path = os.path.join(game_decompiled_folder, os.path.splitext(texture_relpath)[0])
        base_dir = os.path.dirname(base_path)
        base_name = os.path.splitext(os.path.basename(texture_relpath))[0]

        found_file = False
        if os.path.isdir(base_dir):
            for fname in os.listdir(base_dir):
                if os.path.splitext(fname)[0] == base_name:
                    found_file = True
                    break

        if found_file:
            found += 1
        else:
            missing.append(texture_relpath)
            log(f'[Verify] Missing: {texture_relpath}')

    log(f'[Verify] {found}/{found + len(missing)} textures decompiled. Missing: {len(missing)}')


def decompile_textures(vpk_file_list: list, textures_list: list, decompiler_path: str, game_decompiled_folder: str):
    textures_relpaths = [f'{f}_c' for f in textures_list]
    cubemaps = ["cubemap", "pfm", "exr"]
    chunk_size = 300
    vpk_count = float(len(vpk_file_list))
    with unreal.ScopedSlowTask(float(len(textures_relpaths)), 'Decompiling textures...') as outer:
        outer.make_dialog(True)
        for i in range(0, len(textures_relpaths), chunk_size):
            chunk = textures_relpaths[i:i + chunk_size]
            outer.enter_progress_frame(float(len(chunk)), f'Chunk {i // chunk_size + 1}: {len(chunk)} textures')
            with unreal.ScopedSlowTask(vpk_count, '') as inner:
                for vpk in vpk_file_list:
                    inner.enter_progress_frame(1.0, vpk or '')
                    if vpk:
                        remaining = list(chunk)
                        while remaining:
                            result = adl.subprocess_run([decompiler_path, '-i', vpk, '-f', ','.join(remaining), '-o', game_decompiled_folder,
                                                         '--vpk_decompile', '--vpk_extensions', 'vtex_c'])
                            if result is None or result.returncode == 0:
                                break
                            m = re.search(r'File:\s+([^\s(]+\.vtex_c)', result.stderr)
                            if m:
                                bad_file = m.group(1).replace('\\', '/')
                                if any(item in bad_file for item in cubemaps):
                                    log(f'[Decompile] Skipping bad cubemap (crash): {bad_file}')
                                else:
                                    log(f'[Decompile] Skipping bad vtex (crash): {bad_file}', error=True)
                                remaining = [f for f in remaining if f != bad_file]
                            else:
                                log(f'[Decompile] Decompiler error (code {result.returncode}): {result.stderr[:300]!r}', error=True)
                                break

    verify_decompiled_textures(textures_list, game_decompiled_folder)


_REFLECTIVITY_RE = re.compile(
    r'Reflectivity\\s*=\\s*[\\(\\[]\\s*([\\d.]+)\\s*,\\s*([\\d.]+)\\s*,\\s*([\\d.]+)\\s*,\\s*([\\d.]+)\\s*[\\)\\]]'
)


@timed
def extract_color_textures_reflectivity(materials_dict: dict, vpk_file_list: list, decompiler_path: str, game_decompiled_folder: str, force: bool = False):
    # Build mapping: vtex_path -> list of (material_name, slot_idx)
    texture_slots_map = {}
    with unreal.ScopedSlowTask(float(len(materials_dict)), f'Collecting texture paths') as st:
        st.make_dialog(True)
        for i, (mat_name, mat_data) in enumerate(materials_dict.items()):
            st.enter_progress_frame(1.0, f'[{i + 1} / {len(materials_dict)}] Collecting textures from {mat_name}')
            for slot_idx in (1, 2, 3):
                vtex_path = mat_data.get(f'g_tColor{slot_idx}')
                if not vtex_path or not isinstance(vtex_path, str):
                    continue
                if not vtex_path.endswith('.vtex') and '.' in vtex_path.split('/')[-1]:
                    continue
                texture_slots_map.setdefault(vtex_path, []).append((mat_name, slot_idx))

    if not texture_slots_map:
        return

    unique_paths = list(texture_slots_map.keys())
    chunk_size = 300

    def base_of(vtex_path):
        return vtex_path[:-5] if vtex_path.endswith('.vtex') else vtex_path

    # Phase 1: Batch-decompile missing PNGs directly from VPK (--vpk_decompile, one call per chunk)
    missing_png_vtex_c = [base_of(p) + '.vtex_c' for p in unique_paths
                          if force or not os.path.exists(adl.join_paths(game_decompiled_folder, base_of(p) + '.png'))]
    if missing_png_vtex_c:
        with unreal.ScopedSlowTask(float(1), f'Decompiling vtex_c files') as st:
            st.make_dialog(True)
            for i in range(0, len(missing_png_vtex_c), chunk_size):
                joined_files = ",".join(missing_png_vtex_c[i:i + chunk_size])
                for vpk in vpk_file_list:
                    if vpk:
                        adl.subprocess_run([decompiler_path, '-i', vpk, '-f', joined_files,
                                            '-o', game_decompiled_folder, '--vpk_decompile', '--vpk_extensions', 'vtex_c'])
            st.enter_progress_frame(1)

    # Phase 2: Bulk-extract raw vtex_c files for DATA reads
    with unreal.ScopedSlowTask(float(1), f'Reading vtex_c files') as st:
        st.make_dialog(True)
        vtex_c_relpaths = [base_of(p) + '.vtex_c' for p in unique_paths]
        for i in range(0, len(vtex_c_relpaths), chunk_size):
            joined_files = ",".join(vtex_c_relpaths[i:i + chunk_size])
            for vpk in vpk_file_list:
                if vpk:
                    adl.subprocess_run([decompiler_path, '-i', vpk, '-f', joined_files,
                                        '-o', game_decompiled_folder, '--vpk_extensions', 'vtex_c'])
        st.enter_progress_frame(1)

    # Phase 3: Per-texture DATA read, reflectivity write, vtex_c cleanup
    with unreal.ScopedSlowTask(float(len(unique_paths)), f'Extracting reflectivity for {len(unique_paths)} color textures') as st:
        st.make_dialog(True)
        for i, vtex_path in enumerate(unique_paths):
            base = base_of(vtex_path)
            vtex_c_path = adl.join_paths(game_decompiled_folder, base + '.vtex_c')

            st.enter_progress_frame(1.0, f'[{i + 1} / {len(unique_paths)}] {os.path.basename(base)}')

            if not os.path.exists(vtex_c_path):
                log(f'[Reflectivity] vtex_c not found: {base}.vtex_c', error=True)
                continue

            result = adl.subprocess_run([decompiler_path, '-i', vtex_c_path, '-b', 'DATA'])
            m = _REFLECTIVITY_RE.search(result.stdout)
            reflectivity = [float(m.group(j)) for j in range(1, 5)] if m else None

            os.remove(vtex_c_path)

            for mat_name, slot_idx in texture_slots_map[vtex_path]:
                if reflectivity:
                    materials_dict[mat_name][f'reflectivity{slot_idx}'] = reflectivity


# =============================================================================
# Model parsing
# =============================================================================

def parse_vmdl_c_data(filtered_list: list, vpk_path: str, decompiler_path: str, game_decompiled_folder: str, is_prop: bool = False) -> list:
    vmdl_c_external_mats = {}

    def find_vmdl_c_lines(vmdl_c_list: list, get_external_refs: bool = False) -> dict:
        vmdl_c_lines = {}
        vmdl_c_name = None
        data_start = None
        _in_ext_refs = False

        for idx, line in enumerate(vmdl_c_list):
            stripped = line.strip()

            if 'Decompiler.Decompiler' in line:
                log('[Parse] Decompiler error!', error=True)

            if stripped.startswith('[') and stripped.endswith('.vmdl_c'):
                if data_start is not None and vmdl_c_name:
                    vmdl_c_lines[vmdl_c_name] = [data_start, idx]
                    data_start = None
                vmdl_c_name = stripped.split(' ')[-1]
                vmdl_c_lines.setdefault(vmdl_c_name, [])

            elif stripped.startswith('[') and stripped.endswith('.vpk'):
                if data_start is not None and vmdl_c_name:
                    vmdl_c_lines[vmdl_c_name] = [data_start, idx]
                    data_start = None
                vmdl_c_name = None

            elif stripped.startswith('---'):
                if _in_ext_refs:
                    _in_ext_refs = False
                if data_start is not None and vmdl_c_name:
                    vmdl_c_lines[vmdl_c_name] = [data_start, idx]
                    data_start = None
                if get_external_refs and stripped.startswith('--- Resource External Refs'):
                    _in_ext_refs = True
                    vmdl_c_external_mats.setdefault(vmdl_c_name, [])
                elif stripped.startswith('--- Data for block ') and vmdl_c_name is not None:
                    data_start = idx + 2

            elif _in_ext_refs and stripped.endswith('.vmat'):
                vmdl_c_external_mats[vmdl_c_name].append(
                    stripped.split(' ')[-1].replace('.vmat', ''))

        if data_start is not None and vmdl_c_name:
            vmdl_c_lines[vmdl_c_name] = [data_start, len(vmdl_c_list)]
        return vmdl_c_lines

    def create_vmdl_c_dict(vmdl_c_mdat_lines: dict, vmdl_c_data_lines: dict, vmdl_c_mdat: list, vmdl_c_data: list) -> list:
        vmdl_c_dict = []
        for key in vmdl_c_mdat_lines:
            values_mdat = vmdl_c_mdat_lines.get(key)
            if values_mdat is None or not values_mdat:
                log(f'Exclude "{key}" from vmdl_c data', depth=1)
                continue

            vmdl_c_mdat_dict = parse_decompiled_data(key, vmdl_c_mdat[values_mdat[0]:values_mdat[1]])

            if vmdl_c_mdat_dict is None:
                log(f'[Parse] Exclude "{key}" from vmdl_c data')
                continue

            scene_objects = vmdl_c_mdat_dict.get('m_sceneObjects')
            if not scene_objects:
                continue

            drawcalls_dict = scene_objects[0].get('m_drawCalls', [])
            if not drawcalls_dict:
                continue

            local_vmdl_c_dict = {
                'vmdl_c_path': key,
                'hex': ''.join(random.choices('0123456789abcdef', k=6)),
                'num_drawcalls': 1 if is_prop else len(drawcalls_dict),
                'parsed_data': []
            }
            model_materials = set()

            if is_prop:
                parsed_data = {'drawcall_index': 0}
                m_vTintColor = drawcalls_dict[0].get('m_vTintColor', 1.0)
                m_flAlpha = drawcalls_dict[0].get('m_flAlpha', 1.0)
                m_vTintColor.append(m_flAlpha)
                parsed_data['drawcall_color'] = m_vTintColor
                prop_materials = set()
                for drawcall in drawcalls_dict:
                    m_material = drawcall.get('m_material')
                    m_material = m_material.replace('.vmat', '') if m_material is not None else m_material
                    prop_materials.add(m_material)
                    model_materials.add(m_material)
                parsed_data['material'] = list(prop_materials)
                local_vmdl_c_dict['parsed_data'].append(parsed_data)

            else:
                for drawcall_index, drawcall in enumerate(drawcalls_dict):
                    parsed_data = {'drawcall_index': drawcall_index}
                    m_vTintColor = drawcall.get('m_vTintColor', 1.0)
                    m_flAlpha = drawcall.get('m_flAlpha', 1.0)
                    m_vTintColor.append(m_flAlpha)
                    parsed_data['drawcall_color'] = m_vTintColor
                    m_material = drawcall.get('m_material')
                    m_material = m_material.replace('.vmat', '') if m_material is not None else m_material
                    parsed_data['material'] = [m_material]
                    model_materials.add(m_material)
                    local_vmdl_c_dict['parsed_data'].append(parsed_data)

            values_data = vmdl_c_data_lines.get(key)
            if values_data is None or not values_data:
                continue

            vmdl_c_data_dict = parse_decompiled_data(key, vmdl_c_data[values_data[0]:values_data[1]])
            if vmdl_c_data_dict is None:
                continue

            m_materialGroups = vmdl_c_data_dict.get('m_materialGroups', [])
            external_materials = vmdl_c_external_mats.get(key, [])

            if m_materialGroups:
                skin_material = []
                for s in m_materialGroups:
                    s_material = [m.replace(".vmat", "") for m in s.get('m_materials', [])]
                    for m in s_material:
                        model_materials.add(m)
                    s_skin = {'skin_name': s.get('m_name'), 'material': s_material}
                    skin_material.append(s_skin)
                local_vmdl_c_dict['skin_material'] = skin_material

            local_vmdl_c_dict['model_materials'] = external_materials or list(model_materials)
            vmdl_c_dict.append(local_vmdl_c_dict)

        return vmdl_c_dict

    def get_vmdl_c_info(block_name, output_list):
        chunk_size = 300
        for i in range(0, len(relpath_list), chunk_size):
            chunk = relpath_list[i:i + chunk_size]
            joined_files = ",".join(chunk)
            compiled_mdat_info = adl.subprocess_run([decompiler_path, '-i', vpk_path, '-f', joined_files, '-b', block_name])
            output_list.extend(compiled_mdat_info.stdout.splitlines())

    relpath_list = [os.path.relpath(f, game_decompiled_folder).replace("\\", "/") for f in filtered_list]

    if not relpath_list:
        return []

    vmdl_c_mdat = []
    vmdl_c_data = []

    get_vmdl_c_info('MDAT', vmdl_c_mdat)
    vmdl_c_mdat_lines = find_vmdl_c_lines(vmdl_c_mdat, True)

    exclude_files = [mdat_key for mdat_key, mdat_value in vmdl_c_mdat_lines.items() if not mdat_value]
    relpath_list = [relpath for relpath in relpath_list if relpath not in exclude_files]

    get_vmdl_c_info('DATA', vmdl_c_data)
    vmdl_c_data_lines = find_vmdl_c_lines(vmdl_c_data)

    vmdl_c_dict = create_vmdl_c_dict(vmdl_c_mdat_lines, vmdl_c_data_lines, vmdl_c_mdat, vmdl_c_data)
    return vmdl_c_dict


@timed
def parse_vmesh_c_data(vmesh_c_filtered_list: list, vmdl_c_filtered_list: list, vpk_path: str, vmap_resources_list: set, decompiler_path: str, game_decompiled_folder: str) -> list:
    def find_vmesh_c_lines(vmesh_c_list: list) -> dict:
        vmesh_c_lines = {}
        vmesh_c_name = None
        data_start = None

        for idx, line in enumerate(vmesh_c_list):
            stripped = line.strip()

            if 'Decompiler.Decompiler' in line:
                log('[Parse] Decompiler error!', error=True)

            if stripped.startswith('[') and stripped.endswith('.vmesh_c'):
                if data_start is not None and vmesh_c_name:
                    vmesh_c_lines[vmesh_c_name] = [data_start, idx]
                    data_start = None
                vmesh_c_name = stripped.split(' ')[-1]
                vmesh_c_lines.setdefault(vmesh_c_name, [])

            elif stripped.startswith('[') and stripped.endswith('.vpk'):
                if data_start is not None and vmesh_c_name:
                    vmesh_c_lines[vmesh_c_name] = [data_start, idx]
                    data_start = None
                vmesh_c_name = None

            elif stripped.startswith('---'):
                if data_start is not None and vmesh_c_name:
                    vmesh_c_lines[vmesh_c_name] = [data_start, idx]
                    data_start = None
                if stripped.startswith('--- Data for block ') and vmesh_c_name is not None:
                    data_start = idx + 2

        if data_start is not None and vmesh_c_name:
            vmesh_c_lines[vmesh_c_name] = [data_start, len(vmesh_c_list)]
        return vmesh_c_lines

    def create_vmesh_c_dict(vmesh_c_mdat_lines: dict, vmdl_c_mdat: list) -> list:
        vmesh_c_dict = []
        vmdl_vmesh = []
        for vmdl_c in vmdl_c_filtered_list:
            vmdl_dict = {vmdl_c: []}
            for vmesh_c in vmesh_c_filtered_list:
                if vmesh_c.startswith(f"{vmdl_c.replace('.vmdl_c', '')}_") or vmesh_c.replace('.vmesh_c', '') == vmdl_c.replace('.vmdl_c', ''):
                    vmdl_dict[vmdl_c].append(vmesh_c)

            if vmdl_dict[vmdl_c]:
                vmdl_dict[vmdl_c] = sorted(vmdl_dict[vmdl_c])
                vmdl_vmesh.append(vmdl_dict)

        for vmdl_c_d in vmdl_vmesh:
            key = list(vmdl_c_d.keys())[0]
            vmesh_c_drawcalls = vmdl_c_d[key]

            local_vmesh_c_dict = {
                'vmdl_c_path': os.path.relpath(key, game_decompiled_folder).replace("\\", "/"),
                'hex': ''.join(random.choices('0123456789abcdef', k=6)),
                'is_vmesh': True,
                'num_drawcalls': len(vmesh_c_drawcalls),
                'parsed_data': [],
                'model_materials': []
            }
            model_materials = set()
            is_empty = True

            for drawcall_index, vmesh_c in enumerate(vmesh_c_drawcalls):
                vmesh_c_relpath = os.path.relpath(vmesh_c, game_decompiled_folder).replace("\\", "/")
                values_data = vmesh_c_mdat_lines.get(vmesh_c_relpath)
                if values_data is None or not values_data:
                    log(f'[Parse] Exclude "{key}" from vmdl_c data')
                    continue

                vmesh_c_mdat_dict = parse_decompiled_data(key, vmdl_c_mdat[values_data[0]:values_data[1]])

                if vmesh_c_mdat_dict is None:
                    log(f'[Parse] Exclude "{key}" from vmdl_c data')
                    continue

                scene_objects = vmesh_c_mdat_dict.get('m_sceneObjects')
                if not scene_objects:
                    continue

                drawcalls_dict = scene_objects[0].get('m_drawCalls', [])
                if not drawcalls_dict:
                    continue

                drawcalls_dict = drawcalls_dict[0]

                parsed_data = {'drawcall_index': drawcall_index}
                m_vTintColor = drawcalls_dict.get('m_vTintColor', 1.0)
                m_flAlpha = drawcalls_dict.get('m_flAlpha', 1.0)
                m_vTintColor.append(m_flAlpha)
                parsed_data['drawcall_color'] = m_vTintColor
                m_material = drawcalls_dict.get('m_material')
                m_material = m_material.replace('.vmat', '') if m_material is not None else m_material
                parsed_data['material'] = [m_material]
                local_vmesh_c_dict['parsed_data'].append(parsed_data)
                is_empty = False

                model_materials.update(read_vmdl_materials(vmesh_c))

            if is_empty:
                continue

            local_vmesh_c_dict['model_materials'] = list(model_materials)
            vmesh_c_dict.append(local_vmesh_c_dict)

        return vmesh_c_dict

    def get_vmesh_c_info(block_name, output_list):
        chunk_size = 200
        for i in range(0, len(relpath_list), chunk_size):
            chunk = relpath_list[i:i + chunk_size]
            joined_files = ",".join(chunk)
            compiled_mdat_info = adl.subprocess_run([decompiler_path, '-i', vpk_path, '-f', joined_files, '-b', block_name])
            output_list.extend(compiled_mdat_info.stdout.splitlines())

    relpath_list = [os.path.relpath(f, game_decompiled_folder).replace("\\", "/") for f in vmesh_c_filtered_list]

    if not relpath_list:
        return []

    filtered_vmdl_c_list = []
    for vmdl_c in vmdl_c_filtered_list:
        modified_vmdl_c = os.path.relpath(vmdl_c, game_decompiled_folder).replace("\\", "/").replace('.vmdl_c', '.vmdl')
        if modified_vmdl_c in vmap_resources_list:
            filtered_vmdl_c_list.append(vmdl_c)
        else:
            log(f'[Parse] Exclude "{modified_vmdl_c}" from vmdl_c data')

    vmdl_c_filtered_list = filtered_vmdl_c_list

    vmesh_c_data = []
    get_vmesh_c_info('DATA', vmesh_c_data)
    vmesh_c_data_lines = find_vmesh_c_lines(vmesh_c_data)
    vmesh_c_dict = create_vmesh_c_dict(vmesh_c_data_lines, vmesh_c_data)
    return vmesh_c_dict


def parse_vwnod_c_data(vwnod_data_list: list, vmdl_c_dict: list, vmdl_c_props_dict: list):
    def find_vmdl_c_parsed_data(vmdl_c_name: str):
        for vmdl_c in vmdl_c_dict:
            if 'parsed_data' in vmdl_c:
                vmdl_c_file = vmdl_c.get('vmdl_c_path')
                if vmdl_c_file == f"{vmdl_c_name}_c":
                    return vmdl_c

        for vmdl_c_props in vmdl_c_props_dict:
            if 'parsed_data' in vmdl_c_props:
                vmdl_c_file = vmdl_c_props.get('vmdl_c_path')
                if vmdl_c_file == f"{vmdl_c_name}_c":
                    return vmdl_c_props

        log(f"[Parse] Could not find vmdl_c for vwnod model {vmdl_c_name}", error=True)
        return None

    def solve_transform_matrix(matrix_value):
        R11 = matrix_value[0]
        R12 = matrix_value[1]
        R13 = matrix_value[2]
        pos_x = matrix_value[3]
        R21 = matrix_value[4]
        R22 = matrix_value[5]
        R23 = matrix_value[6]
        pos_y = matrix_value[7]
        R31 = matrix_value[8]
        R32 = matrix_value[9]
        R33 = matrix_value[10]
        pos_z = matrix_value[11]

        if R31 not in [1, -1]:
            R31 = adl.clamp(R31, -1, 1)
            pitch_1 = -1 * asin(R31)
            roll_1 = atan2(R32 / cos(pitch_1), R33 / cos(pitch_1))
            yaw_1 = atan2(R21 / cos(pitch_1), R11 / cos(pitch_1))
            pitch = pitch_1
            roll = roll_1
            yaw = yaw_1
        else:
            yaw = 0
            if R31 == -1:
                pitch = pi / 2
                roll = yaw + atan2(R12, R13)
            else:
                pitch = -pi / 2
                roll = -1 * yaw + atan2(-1 * R12, -1 * R13)

        scale_x = sqrt(R11 ** 2 + R12 ** 2 + R13 ** 2)
        scale_y = sqrt(R21 ** 2 + R22 ** 2 + R23 ** 2)
        scale_z = sqrt(R31 ** 2 + R32 ** 2 + R33 ** 2)

        roll = roll * 180 / pi
        pitch = pitch * 180 / pi
        yaw = yaw * 180 / pi

        return roll, pitch, yaw, pos_x, pos_y, pos_z, scale_x, scale_y, scale_z

    def add_value(idx, parsed_data_key, vwnod_key):
        if has_transform:
            old_data = parsed_data[idx].get(parsed_data_key)
            new_data = scene_object.get(vwnod_key)
            if old_data is not None and old_data:
                if not isinstance(old_data, list):
                    parsed_data[idx][parsed_data_key] = [old_data, new_data]
                else:
                    parsed_data[idx][parsed_data_key].append(new_data)
            else:
                parsed_data[idx][parsed_data_key] = [new_data]
        else:
            new_data = scene_object.get(vwnod_key)
            if new_data is not None and new_data:
                parsed_data[idx][parsed_data_key] = new_data

    for vwnod in vwnod_data_list:
        if vwnod is None:
            return

        layer_names = vwnod.get('m_layerNames')
        layer_indices = vwnod.get('m_sceneObjectLayerIndices')

        missing_vmdl_c_count = 0

        log(f"Total m_sceneObjects: {len(vwnod.get('m_sceneObjects', []))}", depth=1)
        log(f"Total m_aggregateSceneObjects: {len(vwnod.get('m_aggregateSceneObjects', []))}", depth=1)
        log(f'Layer Names: {layer_names}', depth=1)
        log(f'Layer Indices: {len(layer_indices)}', depth=1)

        for idx, scene_object in enumerate(vwnod.get('m_sceneObjects', [])):
            vwnod_model = scene_object.get('m_renderableModel')
            if vwnod_model is None:
                continue

            vmdl_c_data = find_vmdl_c_parsed_data(vwnod_model)
            if vmdl_c_data is None:
                missing_vmdl_c_count += 1
                continue

            parsed_data = vmdl_c_data['parsed_data']
            vwnod_tint = scene_object.get('m_vTintColor', [1.0, 1.0, 1.0, 1.0])
            if vwnod_tint == [0.0, 0.0, 0.0, 0.0]:
                vwnod_tint = [1.0, 1.0, 1.0, 1.0]
            else:
                vwnod_tint = srgb_to_linear_list(vwnod_tint)

            vwnod_transform = scene_object.get('m_vTransform', [])
            matrix = sum(vwnod_transform, [])
            calculated_transform = None
            if matrix != [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0]:
                calculated_transform = solve_transform_matrix(matrix)

            try:
                layer_idx = layer_indices[idx]
                layer_name = layer_names[layer_idx]
            except Exception:
                layer_name = layer_names[0] if layer_names else "Unknown"

            scene_object['layer_name'] = layer_name

            for am_idx in range(len(parsed_data)):
                instanced_model = has_transform = False
                if 'vwnod_tint_color' in parsed_data[am_idx]:
                    instanced_model = True
                else:
                    parsed_data[am_idx]['vwnod_tint_color'] = []

                vmdl_c_data['is_vwnod'] = True

                original_tint_color = parsed_data[am_idx].get('drawcall_color', [1.0, 1.0, 1.0, 1.0])
                original_tint_color = srgb_to_linear_list(original_tint_color)

                final_color = [x * y for x, y in zip(original_tint_color, vwnod_tint)]
                parsed_data[am_idx]['vwnod_tint_color'].append(final_color)

                if calculated_transform is not None:
                    has_transform = True
                    if 'vwnod_transform' not in parsed_data[am_idx]:
                        parsed_data[am_idx]['vwnod_transform'] = []
                    parsed_data[am_idx]['vwnod_transform'].append({
                        'origin': [calculated_transform[3], calculated_transform[4], calculated_transform[5]],
                        'angles': [calculated_transform[0], calculated_transform[1], calculated_transform[2]],
                        'scales': [calculated_transform[6], calculated_transform[7], calculated_transform[8]],
                    })

                add_value(am_idx, 'overlay_render_order', 'm_nOverlayRenderOrder')
                add_value(am_idx, 'object_type_flags', 'm_nObjectTypeFlags')
                add_value(am_idx, 'vwnod_skin', 'm_skin')
                add_value(am_idx, 'layer_name', 'layer_name')

                if instanced_model and 'vwnod_transform' in parsed_data[am_idx]:
                    vmdl_c_data['vwnod_instances'] = len(parsed_data[am_idx]['vwnod_transform'])

        for aggregate_scene_object in vwnod.get('m_aggregateSceneObjects', []):
            vwnod_model = aggregate_scene_object.get('m_renderableModel')

            if vwnod_model is None:
                continue

            vmdl_c_data = find_vmdl_c_parsed_data(vwnod_model)
            if vmdl_c_data is None:
                missing_vmdl_c_count += 1
                continue

            parsed_data = vmdl_c_data['parsed_data']

            aggregate_meshes = aggregate_scene_object.get('m_aggregateMeshes', [])
            vmdl_c_data['num_aggregate_meshes'] = len(aggregate_meshes)
            lod_setups = aggregate_scene_object.get('m_lodSetups', [])
            vmdl_c_data['num_lods'] = len(lod_setups)
            vwnod_transform = aggregate_scene_object.get('m_fragmentTransforms', [])
            vmdl_c_data['vwnod_instances'] = len(vwnod_transform) if vwnod_transform else 0
            vmdl_c_data['is_vwnod'] = True

            if len(vwnod_transform) > 0:
                if len(vwnod_transform) != len(aggregate_meshes):
                    log(f"[Parse] Model {vwnod_model} has {len(aggregate_meshes)} aggregate meshes and {len(vwnod_transform)} instances", error=True)

            if aggregate_meshes:
                for am_idx, am in enumerate(aggregate_meshes):
                    drawcall_index = am.get('m_nDrawCallIndex')

                    if 'vwnod_tint_color' not in parsed_data[drawcall_index]:
                        parsed_data[drawcall_index]['vwnod_tint_color'] = []

                    original_tint_color = parsed_data[drawcall_index].get('drawcall_color', [1.0, 1.0, 1.0, 1.0])
                    original_tint_color = srgb_to_linear_list(original_tint_color)

                    vwnod_tint = am.get('m_vTintColor', [1.0, 1.0, 1.0, 1.0])
                    vwnod_tint = srgb_to_linear_list(vwnod_tint)

                    final_color = [x * y for x, y in zip(original_tint_color, vwnod_tint)]
                    parsed_data[drawcall_index]['vwnod_tint_color'].append(final_color)

                    parsed_data[drawcall_index]['lod_setup_index'] = am.get('m_nLODSetupIndex')
                    parsed_data[drawcall_index]['lod_group_mask'] = am.get('m_nLODGroupMask')
                    parsed_data[drawcall_index]['object_type_flags'] = am.get('m_objectFlags')

                    layer_idx = layer_indices[am.get('m_nLayer', 0)]
                    try:
                        layer_name = layer_names[layer_idx]
                    except Exception:
                        layer_name = layer_names[0] if layer_names else "Unknown"

                    parsed_data[drawcall_index]['layer_name'] = layer_name

                    if vwnod_transform:
                        if 'vwnod_transform' not in parsed_data[drawcall_index]:
                            parsed_data[drawcall_index]['vwnod_transform'] = []
                        matrix = vwnod_transform[am_idx]
                        calculated_transform = solve_transform_matrix(matrix)
                        parsed_data[drawcall_index]['vwnod_transform'].append({
                            'origin': [calculated_transform[3], calculated_transform[4], calculated_transform[5]],
                            'angles': [calculated_transform[0], calculated_transform[1], calculated_transform[2]],
                            'scales': [calculated_transform[6], calculated_transform[7], calculated_transform[8]]
                        })

        if missing_vmdl_c_count > 20:
            abort(
                f"Failed to find {missing_vmdl_c_count} vmdl_c files. Processing was stopped.\\n"
                "Try using a different version of the S2V decompiler CLI.",
                log_prefix="[Parse]"
            )


# =============================================================================
# Entity parsing
# =============================================================================

def parse_entity_files(vents_c_filepath: str, vents_c_compiled_dict: list, is_sky: bool):
    def read_entity_file(ent_file):
        ent_data = []
        with open(ent_file) as f:
            vents_c_chunks = f.read().split('\n=')

            for chunk in vents_c_chunks:
                data_dict = {}
                lines = chunk.split('\n')
                entity_id = lines[0].replace('=', '')
                data_dict['entity_number'] = adl.num(entity_id)

                for line_num, line in enumerate(lines):
                    parts = line.split(' ', maxsplit=1)
                    if len(parts) < 2:
                        continue

                    key, value = parts

                    if not key or not value or key.startswith('\t'):
                        continue

                    if not key[0].isalpha():
                        continue

                    # CS2 path_particle_rope_clientside dumps pathnodes as a
                    # triple-quoted multi-line block:
                    #   pathnodes                      \"\"\"
                    #   [
                    #       [ 0,0,0, 0,0,0, -164,-50,-16, ],
                    #       [ -492,-152,-48, ... ],
                    #   ]
                    #   \"\"\"
                    # Each inner row is 9 floats: pos(x,y,z) + 6 bezier handle
                    # components. We only need the first three (position offset
                    # from `origin`) so the C# importer can draw straight
                    # segments. Detect the triple-quote opener BEFORE the
                    # generic strip wipes it out.
                    if key == 'pathnodes' and value.strip().startswith('"""'):
                        nodes = []
                        current_row = []
                        in_block = False
                        for ln in lines[line_num + 1:]:
                            stripped = ln.strip()
                            if stripped == '"""':
                                break
                            if stripped == '[':
                                if not in_block:
                                    in_block = True
                                else:
                                    current_row = []
                                continue
                            if stripped in (']', '],'):
                                if current_row:
                                    nodes.append(current_row[:3])
                                    current_row = []
                                continue
                            if not in_block:
                                continue
                            cleaned = stripped.rstrip(',').replace('[', '').replace(']', '')
                            for tok in cleaned.split(','):
                                tok = tok.strip()
                                if not tok:
                                    continue
                                try:
                                    current_row.append(float(tok))
                                except ValueError:
                                    pass
                        data_dict[key] = nodes
                        data_dict['entity_file'] = ent_file
                        continue

                    # Source 2's .vents text dump wraps every string value
                    # in literal double quotes (`classname "prop_dynamic"`).
                    # Strip them so downstream `startswith('models/')` and
                    # classname comparisons work; without this every prop
                    # is silently dropped, leaving map_props_models empty.
                    value = normalize_resource_reference(value)

                    if not value or value == " ":
                        continue
                    if value.startswith('Array'):
                        array_values = value[value.index('[') + 1:value.index(']')].split(',')
                        data_dict[key] = [adl.num(v.strip()) for v in array_values]
                    elif value.replace('.', '', 1).isdigit() or (value[0] == '-' and value[1:].replace('.', '', 1).isdigit()):
                        data_dict[key] = float(value) if '.' in value else int(value)
                    elif value in ['True', 'False']:
                        data_dict[key] = value == 'True'
                    elif value.lower() in ['-nan(ind)', 'infinity']:
                        data_dict[key] = 0
                    elif len(value.split()) > 2:
                        value = re.sub(r'[\[\]<>,]', '', value)
                        data_dict[key] = [adl.num(a) for a in value.split()]
                    elif key == 'pathnodes':
                        pathnodes = []
                        pathnodes_end_line = next(
                            (line_num_ for line_num_, line_ in enumerate(lines[line_num + 1:], start=line_num)
                             if len(line_.split(maxsplit=1)) >= 2 and line_.split(maxsplit=1)[0].isalpha()),
                            len(lines)
                        )
                        pathnodes_start_line = line_num + 1
                        pathnodes_list = [f for f in lines[pathnodes_start_line:pathnodes_end_line]]

                        current_list = []
                        for item in pathnodes_list:
                            item = item.strip()
                            if item == '[':
                                current_list = []
                            elif item == '],':
                                pathnodes.append(current_list)
                            elif item == ']':
                                break
                            else:
                                if len(item.split()) > 1:
                                    for subitem in item.split():
                                        subitem = subitem.rstrip(',')
                                        current_list.append(float(subitem.strip()))
                                else:
                                    item = item.rstrip(',')
                                    current_list.append(float(item))
                        data_dict[key] = pathnodes
                    elif value in ['{', '}']:
                        continue
                    else:
                        data_dict[key] = value.strip()
                    data_dict['entity_file'] = ent_file

                ent_data.append(data_dict)

        return ent_data

    def process_entity(entity_list: list):
        for entity_dict in entity_list:
            for key in list(entity_dict.keys()):
                entity_dict[key.lower()] = adl.num(entity_dict.pop(key))

            entity_dict['sky_entity'] = is_sky
            entity_class = entity_dict.get('classname')
            old_entity_id = entity_dict.get('entity_number', 0)
            entity_dict['entity_id'] = f'sky__{entity_class}_{str(old_entity_id)}' if is_sky else f'{entity_class}_{str(old_entity_id)}'

            if model := entity_dict.get("model"):
                entity_dict['model'] = posixpath.normpath(normalize_resource_reference(model))

            for key in ['origin', 'scales', 'angles', 'rendercolor']:
                value = entity_dict.get(key)
                if value is not None and isinstance(value, str):
                    entity_dict[key] = [float(x) for x in value.split()]

            if pathnodes := entity_dict.get('pathnodes'):
                processed_pathnodes = []
                for p, node in enumerate(pathnodes):
                    if p == 0 and node[:3] == [0.0, 0.0, 0.0]:
                        pathnoderadiusscales = entity_dict.get('pathnoderadiusscales')
                        if isinstance(pathnoderadiusscales, list) and len(pathnoderadiusscales) > 1:
                            entity_dict['pathnoderadiusscales'] = pathnoderadiusscales[1:]
                        pathnodecolors = entity_dict.get('pathnodecolors')
                        if isinstance(pathnodecolors, list) and len(pathnodecolors) > 1:
                            entity_dict['pathnodecolors'] = pathnodecolors[1:]
                        continue
                    processed_pathnodes.append(node[:3])
                entity_dict['pathnodes'] = processed_pathnodes

        return entity_list

    vents_dict = read_entity_file(vents_c_filepath)

    if vents_dict is None:
        return

    ent_dict = process_entity(vents_dict)
    vents_c_compiled_dict.extend(ent_dict)


# =============================================================================
# Material parsing
# =============================================================================
PHYSASSETS_MAPPING = {
    # asphalt
    'asphalt': 'asphalt',

    # brick
    'brick': 'brick', 'stucco': 'brick', 'plaster': 'brick', 'sheetrock': 'brick', 'plaster_drywall': 'brick',

    # ceramic
    'tile': 'ceramic', 'porcelain': 'ceramic', 'pottery': 'ceramic', 'potterylarge': 'ceramic', 'clay': 'ceramic', 'ceiling_tile': 'ceramic',
    'tile_survivalcase': 'ceramic', 'tile_survivalcase_gib': 'ceramic',

    # concrete
    'concrete': 'concrete', 'concrete_block': 'concrete', 'concrete_polished': 'concrete', 'default': 'concrete', 'default_silent': 'concrete',
    'wet_concrete': 'concrete', 'audioblocker': 'concrete', 'blockbullets': 'concrete', 'no_decal': 'concrete', 'player_control_clip': 'concrete',

    # dirt
    'dirt': 'dirt',

    # electrical
    'computer': 'electrical',

    # fabric
    'carpet': 'fabric', 'upholstery': 'fabric', 'cloth': 'fabric', 'dufflebag_survivalcase': 'fabric',

    # flesh
    'flesh': 'flesh', 'bloodyflesh': 'flesh', 'alienflesh': 'flesh', 'armorflesh': 'flesh', 'player': 'flesh', 'playerflesh': 'flesh', 'beans': 'flesh', 'fruit': 'flesh', 'watermelon': 'flesh',

    # glass
    'glass': 'glass', 'glassfloor': 'glass', 'glassbottle': 'glass', 'weaponmolotov': 'glass',

    # grass
    'grass': 'grass', 'slowgrass': 'grass', 'sugarcane': 'grass',

    # gravel
    'gravel': 'gravel',

    # ice
    'ice': 'ice', 'slipperyslide': 'ice',

    # leaves
    'foliage': 'leaves',

    # metal
    'solidmetal': 'metal', 'metal': 'metal', 'metaldogtags': 'metal', 'metalgrate': 'metal', 'metal_box': 'metal', 'metalvent': 'metal', 'metalpanel': 'metal',
    'weapon_magazine': 'metal', 'metal_barrel': 'metal', 'metal_shield': 'metal', 'metalvehicle': 'metal', 'metal_sand_barrel': 'metal', 'metalrailing': 'metal',
    'chainlink': 'metal', 'chain': 'metal', 'defuser': 'metal', 'strongman_bell': 'metal', 'slipperymetal': 'metal', 'floating_metal_barrel': 'metal',
    'grate': 'metal', 'canister': 'metal', 'grenade': 'metal', 'item': 'metal', 'ladder': 'metal', 'paintcan': 'metal', 'popcan': 'metal', 'roller': 'metal',
    'brass_bell_large': 'metal', 'brass_bell_medium': 'metal', 'brass_bell_small': 'metal', 'brass_bell_smallest': 'metal', 'brass_bell_smallest_g': 'metal',
    'metal_barrel_explodingsurvival': 'metal', 'metal_barrelsoundoverride': 'metal', 'metal_bouncy': 'metal', 'metal_dumpster': 'metal', 'metal_sheetmetal': 'metal',
    'metal_survivalcase': 'metal', 'metal_survivalcase_unpunchable': 'metal', 'metal_vehiclesoundoverride': 'metal', 'metal_ventslat': 'metal',
    'weapon': 'metal', 'weaponc4': 'metal', 'weaponflashbang': 'metal', 'weaponheavy': 'metal', 'weaponhegrenade': 'metal', 'weaponincendiary': 'metal', 'weaponknife': 'metal',
    'weaponmagazine': 'metal', 'weaponpistol': 'metal', 'weaponrifle': 'metal', 'weaponshotgun': 'metal', 'weaponsmg': 'metal', 'weaponsniper': 'metal',

    # mud
    'mud': 'mud', 'wet_mud': 'mud',

    # paper
    'cardboard': 'paper', 'cardboard_smallbox': 'paper', 'paper': 'paper', 'papercup': 'paper', 'papertowel': 'paper',

    # plastic
    'plastic_barrel': 'plastic', 'plastic_box': 'plastic', 'plastic_solid': 'plastic', 'plastic': 'plastic', 'plastic_autocover': 'plastic', 'plastic_barrel_buoyant': 'plastic',
    'plastic_dumpster': 'plastic', 'plastic_milkcrate': 'plastic', 'plastic_survivalcase': 'plastic', 'plastic_tape': 'plastic', 'plasticbottle': 'plastic',

    # rock
    'rock': 'rock', 'boulder': 'rock',

    # rubber
    'rubber': 'rubber', 'balloon': 'rubber', 'soccerball': 'rubber', 'rubbertire': 'rubber', 'brakingrubbertire': 'rubber', 'slidingrubbertire': 'rubber',
    'slidingrubbertire_front': 'rubber', 'slidingrubbertire_rear': 'rubber', 'slidingrubbertire_jalopyfront': 'rubber', 'slidingrubbertire_jalopyrear': 'rubber',
    'jalopytire': 'rubber', 'jeeptire': 'rubber',

    # sand / soil
    'sand': 'sand', 'wet_sand': 'sand', 'quicksand': 'soil',

    # snow
    'snow': 'snow',

    # water
    'water': 'water', 'wet': 'water', 'puddle': 'water', 'slime': 'water', 'wade': 'water', 'floatingstandable': 'water', 'slipperyslime': 'water',

    # wood
    'wood': 'wood', 'wood_box': 'wood', 'wood_basket': 'wood', 'wood_crate': 'wood', 'wood_plank': 'wood', 'wood_solid': 'wood', 'wood_dense': 'wood',
    'wood_ladder': 'wood', 'wood_lowdensity': 'wood', 'wood_furniture': 'wood', 'wood_panel': 'wood', 'wood_tree': 'wood',
}


_PARAM_RENAME_TABLE: list[tuple[re.Pattern, str]] = [
    (re.compile(r'^(Texture|g_.+)(Layer0)(.+)'), r'\1\g<3>1'),
    (re.compile(r'^(Texture|g_.+)(Layer1)(.+)'), r'\1\g<3>1'),
    (re.compile(r'^(Texture|g_.+)(Layer2)(.+)'), r'\1\g<3>2'),
    (re.compile(r'^(Texture|g_.+)(Layer3)(.+)'), r'\1\g<3>3'),
    (re.compile(r'^(.+[a-z])A$'),                r'\g<1>1'),
    (re.compile(r'^(.+[a-z])B$'),                r'\g<1>2'),
    (re.compile(r'^(Texture)(\d)(.+)'),          r'\1\3\2'),
]
_PARAM_APPEND_RE = re.compile(r'^(g_t)|(Tex)')
_PARAM_DIGIT_RE  = re.compile(r'\d')
_PARAM_SKIP_SET  = frozenset({'g_tBlendModulation', 'TextureBlendModulation'})


def rename_param_regex(param_current: str) -> str:
    if param_current in _PARAM_SKIP_SET:
        return param_current
    for pat, repl in _PARAM_RENAME_TABLE:
        if pat.match(param_current):
            return pat.sub(repl, param_current)
    if not _PARAM_DIGIT_RE.search(param_current) and _PARAM_APPEND_RE.match(param_current):
        return param_current + '1'
    return param_current


def parse_vmat_c_data(vpk_file_list: list, decompiled_files: list, decompiler_path: str, game_decompiled_folder: str) -> dict:
    def find_vmat_c_lines(vmat_c_list: list) -> dict:
        vmat_c_lines = {}
        vmat_c_name = None
        data_start = None

        for idx, line in enumerate(vmat_c_list):
            stripped = line.strip()

            if 'Decompiler.Decompiler' in line:
                log('[Material] Decompiler error!', error=True)

            if stripped.startswith('[') and stripped.endswith('.vmat_c'):
                if data_start is not None and vmat_c_name:
                    vmat_c_lines[vmat_c_name] = [data_start, idx]
                    data_start = None
                vmat_c_name = stripped.split(' ')[-1]
                vmat_c_lines.setdefault(vmat_c_name, [])

            elif stripped.startswith('[') and stripped.endswith('.vpk'):
                if data_start is not None and vmat_c_name:
                    vmat_c_lines[vmat_c_name] = [data_start, idx]
                    data_start = None
                vmat_c_name = None

            elif stripped.startswith('---'):
                if data_start is not None and vmat_c_name:
                    vmat_c_lines[vmat_c_name] = [data_start, idx]
                    data_start = None
                    vmat_c_name = None
                if stripped.startswith('--- Data for block ') and vmat_c_name is not None:
                    data_start = idx + 2

        if data_start is not None and vmat_c_name:
            vmat_c_lines[vmat_c_name] = [data_start, len(vmat_c_list)]
        return vmat_c_lines

    def create_vmat_c_dict(vmat_c_mdat_lines: dict, vmdl_c_mdat: list) -> dict:
        vmat_c_dict = {}
        for key in vmat_c_mdat_lines:
            values_mdat = vmat_c_mdat_lines.get(key)
            if values_mdat is None or not values_mdat:
                log(f'[Material] Exclude "{key}" from vmat_c data')
                continue

            vmat_c_mdat_dict = parse_decompiled_data(key, vmdl_c_mdat[values_mdat[0]:values_mdat[1]])

            if vmat_c_mdat_dict is None:
                continue

            material_name = vmat_c_mdat_dict.get('m_materialName').replace('.vmat', '')
            vmat_c_dict[material_name] = {}

            for param, value in vmat_c_mdat_dict.items():
                if isinstance(value, str):
                    if param == 'm_shaderName':
                        value = value.replace('.vfx', '')
                        param = 'shader'

                    param = rename_param_regex(param)
                    vmat_c_dict[material_name][param] = value
                elif isinstance(value, list):
                    for nested_value in value:
                        if isinstance(nested_value, dict):
                            for vmat_key in nested_value.keys():
                                if 'value' in vmat_key.lower():
                                    nested_name = nested_value.get('m_name')
                                    nested_value_content = nested_value[vmat_key]
                                    if nested_name is not None:
                                        nested_name = rename_param_regex(nested_name)
                                        if nested_name.startswith('g_b'):
                                            nested_value_content = bool(nested_value_content)
                                        vmat_c_dict[material_name][nested_name] = nested_value_content

            if 'm_materialName' in vmat_c_dict[material_name]:
                del vmat_c_dict[material_name]['m_materialName']

            for material_name, material in vmat_c_dict.items():
                for param, value in list(material.items()):
                    if param in ('PhysicsSurfaceProperties1', 'PhysicsSurfaceProperties'):
                        material['physics_surface'] = PHYSASSETS_MAPPING.get(value.lower(), value.lower())
                        del material[param]
                    elif param in ('PhysicsSurfaceProperties2', 'PhysicsSurfaceProperties3',
                                   'RepresentativeTextureHeight', 'RepresentativeTextureWidth',
                                   'g_bFogEnabled'):
                        del material[param]

        return vmat_c_dict

    def get_vmat_c_info(vpk_file: str, block_name: str, output_list: list):
        chunk_size = 300
        for i in range(0, len(relpath_list), chunk_size):
            chunk = relpath_list[i:i + chunk_size]
            joined_files = ",".join(chunk)
            compiled_mdat_info = adl.subprocess_run([decompiler_path, '-i', vpk_file, '-f', joined_files, '-b', block_name])
            output_list.extend(compiled_mdat_info.stdout.splitlines())

    relpath_list = [f'{f}.vmat_c' for f in decompiled_files]
    if not relpath_list:
        return {}

    vmat_c_mdat = []
    for vpk_file in vpk_file_list:
        if vpk_file:
            get_vmat_c_info(vpk_file, 'DATA', vmat_c_mdat)

    vmat_c_mdat_lines = find_vmat_c_lines(vmat_c_mdat)
    return create_vmat_c_dict(vmat_c_mdat_lines, vmat_c_mdat)


def check_missing_textures(vmat_dictionary: dict, game_decompiled_folder: str, force: bool = False) -> set:
    missing_textures = set()
    for material in vmat_dictionary.values():
        for value in material.values():
            if isinstance(value, str) and 'perlin_a_z000' not in value and value.endswith('.vtex'):
                if force:
                    missing_textures.add(value)
                else:
                    png_path = adl.join_paths(game_decompiled_folder, value.replace('.vtex', '.png'))
                    mks_path = adl.join_paths(game_decompiled_folder, value.replace('.vtex', '.mks'))
                    if not (os.path.exists(png_path) or os.path.exists(mks_path)):
                        missing_textures.add(value)
    return missing_textures


# =============================================================================
# ORM textures
# =============================================================================
CHANNEL_MAP = {'R': 0, 'G': 1, 'B': 2, 'A': 3}

KEYS_REMOVE_05 = [
    'g_vTexCoordCenter', 'g_vTexCoordCenter1', 'g_vTexCoordCenter2', 'g_vTexCoordCenter3',
    'g_vNormalTexCoordCenter', 'g_vNormalTexCoordCenter1', 'g_vNormalTexCoordCenter2', 'g_vNormalTexCoordCenter3',
    'g_vDetailTexCoordCenter', 'g_vBlendModulateTexCoordCenter',
    'g_vDetailTexCoordCenter1', 'g_vDetailTexCoordCenter2', 'g_vDetailTexCoordCenter3',
]

KEYS_REMOVE_00 = [
    'g_vTexCoordOffset', 'g_vOverlayTexCoordOffset', 'g_vTexCoordScrollSpeed',
    'g_vTexCoordOffset1', 'g_vTexCoordScrollSpeed1',
    'g_vTexCoordOffset2', 'g_vTexCoordOffset3', 'g_vTexCoordScrollSpeed2', 'g_vTexCoordScrollSpeed3',
    'g_vNormalTexCoordOffset', 'g_vNormalTexCoordScrollSpeed',
    'g_vNormalTexCoordOffset1', 'g_vNormalTexCoordScrollSpeed1',
    'g_vNormalTexCoordOffset2', 'g_vNormalTexCoordOffset3',
    'g_vNormalTexCoordScrollSpeed2', 'g_vNormalTexCoordScrollSpeed3',
    'g_vDetailTexCoordOffset', 'g_vDetailTexCoordScrollSpeed',
    'g_vBlendModulateTexCoordOffset',
    'g_vDetailTexCoordOffset1', 'g_vDetailTexCoordScrollSpeed1',
    'g_vDetailTexCoordOffset2', 'g_vDetailTexCoordOffset3',
    'g_vDetailTexCoordScrollSpeed2', 'g_vDetailTexCoordScrollSpeed3',
    'g_vSelfIllumScrollSpeed', 'TextureMetalness1', 'TextureMetalness2',
    'TextureRoughness1', 'TextureRoughness2',
]

KEYS_REMOVE_10 = [
    'g_vTexCoordScale', 'g_vTexCoordScale1', 'g_vTexCoordScale2', 'g_vTexCoordScale3',
    'g_vNormalTexCoordScale', 'g_vNormalTexCoordScale1', 'g_vNormalTexCoordScale2', 'g_vNormalTexCoordScale3',
    'g_vBlendModulateTexCoordScale',
]

KEYS_REMOVE_BRIGHTNESS = [
    'g_vRoughnessAdjustBrightnessContrast', 'g_vRoughnessBrightnessContrast1', 'g_vRoughnessBrightnessContrast2',
]

KEYS_REMOVE_DETAIL = [
    'g_vDetailTexCoordScale', 'g_vDetailTexCoordScale1', 'g_vDetailTexCoordScale2',
]

KEYS_REMOVE_ZERO = [
    'g_flNormalTexCoordRotation', 'g_flDetailTexCoordRotation', 'g_flTexCoordRotation',
    'g_flTexCoordRotation1', 'g_flTexCoordRotation2',
    'g_fTextureColorBrightness1', 'g_fTextureColorContrast1', 'g_fTextureColorSaturation1',
    'g_fTextureColorBrightness2', 'g_fTextureColorBrightness3',
    'g_fTextureColorContrast2', 'g_fTextureColorContrast3',
    'g_fTextureColorSaturation2', 'g_fTextureColorSaturation3',
    'g_fTintMaskBrightness1', 'g_fTintMaskBrightness2', 'g_fTintMaskBrightness3',
    'g_fTintMaskContrast1', 'g_fTintMaskContrast2', 'g_fTintMaskContrast3',
    'g_nTextureAddressModeU', 'g_nTextureAddressModeV',
    'g_nScaleTexCoordUByModelScaleAxis', 'g_nScaleTexCoordVByModelScaleAxis',
    'g_vSelfIllumScrollSpeed', 'g_flSelfIllumBrightness',
    'g_flDetailTexCoordRotation', 'g_flTexCoordRotation3',
    'g_flDetailTexCoordRotation1', 'g_flDetailTexCoordRotation3',
    'g_flOverlayTexCoordRotation',
    'g_flNormalTexCoordRotation1', 'g_flNormalTexCoordRotation2', 'g_flNormalTexCoordRotation3',
    'g_flBlendModulateTexCoordRotation',
    'g_vTexCoordRotation', 'g_vNormalTexCoordRotation',
]

KEYS_REMOVE_TINT = [
    'g_vColorTint', 'g_vTint1', 'g_vTextureColorTint1', 'g_vTextureColorTint2',
    'g_vSelfIllumTint', 'TextureAmbientOcclusion1', 'TextureAmbientOcclusion2',
]

_EXT_RE = re.compile(r'\.(vtex|tga)$')


@timed
def create_orm_textures(vmat_dictionary: dict, game: str, game_decompiled_folder: str):
    _img_cache: dict[str, Any] = {}
    _split_cache: dict[str, list] = {}

    def _load_image(texture_path: str):
        if texture_path not in _img_cache:
            _img_cache[texture_path] = Image.open(texture_path).convert('RGBA')
        return _img_cache[texture_path]

    def get_param(dict_key: str):
        return material.get(dict_key, '')

    def get_image(dict_key: str, channel: str, default_color: int):
        texture_path = material.get(dict_key)
        if isinstance(texture_path, str):
            texture_path = adl.join_paths(game_decompiled_folder, texture_path) if not posixpath.isabs(texture_path) else texture_path
            if texture_path.endswith('.vtex'):
                texture_path = texture_path[:-5] + '.png'
            if os.path.isfile(texture_path):
                img = _load_image(texture_path)
                if texture_path not in _split_cache:
                    _split_cache[texture_path] = img.split()
                return _split_cache[texture_path][CHANNEL_MAP[channel]]
            else:
                log(f'[ORM] Cant find the texture "{texture_path}", skipping', error=True)
        return Image.new(mode="L", size=(2, 2), color=default_color)

    def save_image(new_orm_file: str, bands: list):
        os.makedirs(os.path.dirname(new_orm_file), exist_ok=True)
        Image.merge('RGB', bands).save(new_orm_file, 'TGA')

    def process_orm(idx: int, orm_name):
        new_orm_file = f'{orm_name}_orm_{idx}.tga'
        if os.path.isfile(new_orm_file):
            return posixpath.normpath(os.path.relpath(new_orm_file, game_decompiled_folder))

        ao = roughness = metalness = None

        if shader == 'csgo_simple':
            if get_param('F_AMBIENT_OCCLUSION_TEXTURE') == 1 and get_param('F_METALNESS_TEXTURE') == 1:
                metalness = get_image(f'g_tColor{idx}', 'A', 0)
            elif get_param('F_AMBIENT_OCCLUSION_TEXTURE') == 1:
                ao = get_image(f'g_tColor{idx}', 'A', 255)
            elif get_param('F_METALNESS_TEXTURE') == 1:
                metalness = get_image(f'g_tColor{idx}', 'A', 0)

        elif shader == 'csgo_complex' and get_param('F_METALNESS_TEXTURE') == 1:
            metalness = get_image(f'g_tColor{idx}', 'A', 0)

        elif shader in {'csgo_environment', 'csgo_environment_blend'}:
            metalness = get_image(f'g_tHeight{idx}', 'A', 0)
            ao = get_image(f'g_tHeight{idx}', 'B', 255) if get_param('F_ALPHA_TEST') == 1 else get_image(f'g_tColor{idx}', 'A', 255)

        elif shader in {'csgo_simple_2way_blend', 'vr_simple_2way_blend'}:
            ao = get_image(f'g_tColor{idx}', 'A', 255)

        elif shader == 'csgo_lightmappedgeneric' and get_param('F_METALNESS_TEXTURE') == 1:
            metalness = get_image(f'g_tColor{idx}', 'A', 0)

        elif shader == 'generic':
            metalness = get_image(f'g_tMetalnessReflectanceFresnel{idx}', 'R', 0)

        elif shader == 'csgo_static_overlay' and get_param('F_MATERIAL_REFERENCE') == 1:
            if get_param('F_BLEND_MODE') == 1:
                ao = get_image(f'g_tColor{idx}', 'A', 255)
            metalness = get_image(f'g_tHeight{idx}', 'A', 0)

        elif shader == 'csgo_simple_3layer_parallax' and get_param('F_METALNESS_TEXTURE') == 1:
            metalness = get_image(f'g_tColor{idx}', 'A', 0)

        roughness = get_image(f'g_tNormal{idx}', 'A', 220) if material.get(f'g_tNormal{idx}') else get_image(f'g_tNormalRoughness{idx}', 'A', 220)
        ao = ao or get_image(f'g_tAmbientOcclusion{idx}', 'R', 255)
        metalness = metalness or get_image(f'g_tMetalness{idx}', 'G', 0)

        if ao.getbbox() is None:
            log('[ORM] AO is completely black, using default color 255')
            ao = Image.new(mode="L", size=(2, 2), color=255)

        orm_texture_size = max(ao.size, roughness.size, metalness.size)
        bands = [
            img.resize(orm_texture_size) if img.size < orm_texture_size else img
            for img in (ao, roughness, metalness)
        ]
        save_image(new_orm_file, bands)
        return posixpath.normpath(os.path.relpath(new_orm_file, game_decompiled_folder))

    def remove_from_dict(key, default_value):
        if material.get(key) == default_value:
            del material[key]

    with unreal.ScopedSlowTask(float(len(vmat_dictionary)), 'Creating ORM textures for missing materials') as slow_task:
        slow_task.make_dialog(True)
        log(f'[ORM] Creating ORM textures for {len(vmat_dictionary)} materials')
        for i, material_name in enumerate(vmat_dictionary):
            slow_task.enter_progress_frame(1, f'[{i + 1} / {len(vmat_dictionary)}] Creating ORM textures for {len(vmat_dictionary)} missing materials')

            if slow_task.should_cancel():
                raise SystemExit

            material = vmat_dictionary[material_name]
            shader = get_param('shader')

            if shader not in {'csgo_effects', 'csgo_black_unlit'} and game != 'Dota2':
                layer_2 = any(material.get(p) for p in ('g_tColor2', 'g_tHeight2', 'g_tNormal2', 'g_tBlendModulation'))
                layer_3 = any(material.get(p) for p in ('g_tColor3', 'g_tHeight3', 'g_tNormal3'))

                orm_filepath_base = adl.join_paths(game_decompiled_folder, material_name)
                material['g_tORM1'] = process_orm(1, orm_filepath_base)
                if layer_2:
                    material['g_tORM2'] = process_orm(2, orm_filepath_base)
                if layer_3:
                    material['g_tORM3'] = process_orm(3, orm_filepath_base)

            for key in KEYS_REMOVE_05:
                remove_from_dict(key, [0.5, 0.5, 0.0, 0.0])
            for key in KEYS_REMOVE_00:
                remove_from_dict(key, [0.0, 0.0, 0.0, 0.0])
            for key in KEYS_REMOVE_10:
                remove_from_dict(key, [1.0, 1.0, 0.0, 0.0])
            for key in KEYS_REMOVE_BRIGHTNESS:
                remove_from_dict(key, [0.0, 1.0, 0.0, 0.0])
            for key in KEYS_REMOVE_DETAIL:
                remove_from_dict(key, [4.0, 4.0, 0.0, 0.0])
            for key in KEYS_REMOVE_ZERO:
                remove_from_dict(key, 0)
            for key in KEYS_REMOVE_TINT:
                remove_from_dict(key, [1.0, 1.0, 1.0, 0.0])
                remove_from_dict(key, [1.0, 1.0, 1.0, 1.0])

            default_keys = []
            for key, value in material.items():
                if key.startswith('g_t') and isinstance(value, str):
                    if '/default/' in value:
                        default_keys.append(key)
                    elif value.endswith(('.vtex', '.tga')):
                        material[key] = _EXT_RE.sub('', value).replace('\\', '/')

            for key in default_keys:
                del material[key]


def get_vmap_child_resources(vpk_map: str, relpath: list, decompiler_path: str, game_decompiled_folder: str) -> set:
    def find_resources(vmap_c_list: list):
        start_index = end_index = None
        for vmap_c_line_idx, vmap_c_line in enumerate(vmap_c_list):
            if 'Decompiler.Decompiler' in vmap_c_line:
                log('[IO] Decompiler error!', error=True)

            if vmap_c_line.strip().startswith('--- Resource External'):
                start_index = vmap_c_line_idx + 2
                end_index = next((block_line for block_line in range(start_index, len(vmap_c_list))

                                  if (vmap_c_list[block_line].strip().startswith('[') and
                                      (vmap_c_list[block_line].strip().endswith('.vmap_c') or
                                       vmap_c_list[block_line].strip().endswith('.vpk')))

                                  or (vmap_c_list[block_line].strip().startswith('---'))),

                                 len(vmap_c_list))

        if start_index is not None and end_index is not None:
            for resource_line in vmap_c_list[start_index:end_index]:
                stripped_line = resource_line.strip()
                if ' ' in stripped_line:
                    _, resource = stripped_line.split(' ', 1)
                    resource_list.add(resource.strip())

    resource_list = set()
    relpath_list = [os.path.relpath(f, game_decompiled_folder).replace("\\", "/") for f in relpath]
    compiled_redi_info = adl.subprocess_run([decompiler_path, '-i', vpk_map, '-f', ",".join(relpath_list), '-b', 'RERL'])
    find_resources(compiled_redi_info.stdout.splitlines())
    return resource_list


# =============================================================================
# Map decompilation stage
# =============================================================================

@timed
def decompile_map(vpk_filepath: str, entity_data: list, cfg: ScriptConfig, paths: dict,
                  map_vpk_file_list: list, dir_vpk_file_list: list,
                  community_map_vpk_file_list: list, community_map_vpk_file: str,
                  is_sky: bool = False):
    decompiler_path = paths['decompiler_path']
    game_decompiled_folder = paths['game_decompiled_folder']
    pak01_dir_vpk_file = paths['pak01_dir_vpk_file']

    additional_msg = 'Skybox models' if is_sky else 'World models'
    with unreal.ScopedSlowTask(12.0, f'[{additional_msg}] Decompiling files from {os.path.basename(vpk_filepath)}') as slow_task:
        slow_task.make_dialog(True)

        level_vpk = vpk_filepath

        if slow_task.should_cancel():
            raise SystemExit

        # DECOMPILE VPK
        log('[Decompile] DECOMPILING VPK')
        vpk_decompiled_files = []
        decompile_vpk_files(vpk_filepath, vpk_decompiled_files, decompiler_path, game_decompiled_folder, slow_task)

        # CHECK CHILD RESOURCES
        vmap_c_files = [file for file in vpk_decompiled_files if file.endswith('.vmap_c')]
        if not vmap_c_files:
            nested_vpk_file = [file for file in vpk_decompiled_files if file.endswith('.vpk') and os.path.basename(file) == cfg.map_name + '.vpk']
            if nested_vpk_file:
                log('[Decompile] DECOMPILING NESTED VPK')
                slow_task.enter_progress_frame(1, f'[{additional_msg}] Decompiling nested .vpk')
                level_vpk = nested_vpk_file[0]
                decompile_vpk_files(level_vpk, vpk_decompiled_files, decompiler_path, game_decompiled_folder, slow_task)
            else:
                log('[Decompile] Cannot find .vmap_c file', error=True)
                raise SystemExit

        # DECOMPILE VWNOD
        slow_task.enter_progress_frame(1, f'[{additional_msg}] Decompiling .vwnod_c')
        log('[Decompile] DECOMPILING VWNOD')
        local_vwnod_data = []
        vwnod_c_files = [file for file in vpk_decompiled_files if file.endswith('.vwnod_c')]
        decompile_vwnod_files(vwnod_c_files, local_vwnod_data, decompiler_path, game_decompiled_folder)

        vwnod_c_props_files = []
        for vwnod in local_vwnod_data:
            for key in ['m_sceneObjects', 'm_aggregateSceneObjects']:
                for scene_object in vwnod.get(key, []):
                    vwnod_model = scene_object.get('m_renderableModel')
                    if vwnod_model and vwnod_model.startswith('models/'):
                        vwnod_c_props_files.append(vwnod_model)

        # PARSE ENTITY DICT
        slow_task.enter_progress_frame(1, f'[{additional_msg}] Parsing entities')
        log('[Entity] PARSING ENTITY DICT')
        local_entity_data = []
        vents_c_files = [file for file in vpk_decompiled_files if file.endswith('.vents') and 'default_' in file]
        for vents_c_file in vents_c_files:
            log(f'[Entity] Current entity file: "{vents_c_file}"')
            parse_entity_files(vents_c_file, local_entity_data, is_sky)
        entity_data.extend(local_entity_data)

        # DECOMPILE PROPS
        slow_task.enter_progress_frame(1, f'[{additional_msg}] Decompiling props')
        log('[Decompile] DECOMPILING PROPS')
        entity_props_c_files = [f.get('model') for f in local_entity_data if f.get('model') and f.get('model').startswith('models/')]
        all_props = entity_props_c_files + vwnod_c_props_files
        all_props = list(dict.fromkeys(all_props))

        embed_props_list_relpaths = []
        outer_props_list_relpaths = []
        community_props_list_relpaths = []

        for f in all_props:
            relpath = f'{f}_c'
            if relpath in map_vpk_file_list:
                embed_props_list_relpaths.append(relpath)
            elif relpath in dir_vpk_file_list:
                outer_props_list_relpaths.append(relpath)
            elif relpath in community_map_vpk_file_list:
                community_props_list_relpaths.append(relpath)

        embed_props_list = [adl.join_paths(game_decompiled_folder, f) for f in embed_props_list_relpaths]
        outer_props_list = [adl.join_paths(game_decompiled_folder, f) for f in outer_props_list_relpaths]
        community_props_list = [adl.join_paths(game_decompiled_folder, f) for f in community_props_list_relpaths]

        decompile_props(pak01_dir_vpk_file, outer_props_list_relpaths, decompiler_path, game_decompiled_folder)

        # PARSE VMDL C DATA
        log('[Parse] PARSING VMDL C DATA')
        vmdl_c_list = [f for f in vpk_decompiled_files if f.endswith('.vmdl_c')]
        if cfg.game == 'CS2':
            slow_task.enter_progress_frame(1, f'[{additional_msg}] Reading .vmdl_c data for {len(vmdl_c_list)} files')
            vmdl_c_dict = parse_vmdl_c_data(vmdl_c_list, level_vpk, decompiler_path, game_decompiled_folder)
        else:
            vmap_resources_list = get_vmap_child_resources(level_vpk, vmap_c_files, decompiler_path, game_decompiled_folder)
            vmesh_c_list = [f for f in vpk_decompiled_files if f.endswith('.vmesh_c')]
            slow_task.enter_progress_frame(1, f'[{additional_msg}] Reading .vmesh_c data for {len(vmesh_c_list)} files')
            vmdl_c_dict = parse_vmesh_c_data(vmesh_c_list, vmdl_c_list, vpk_filepath, vmap_resources_list, decompiler_path, game_decompiled_folder)

        slow_task.enter_progress_frame(1, f'[{additional_msg}] Reading props data')
        log('[Parse] PARSING VMDL C PROPS DATA')
        embed_props_dict = parse_vmdl_c_data(embed_props_list, vpk_filepath, decompiler_path, game_decompiled_folder, is_prop=True)
        outer_props_dict = parse_vmdl_c_data(outer_props_list, pak01_dir_vpk_file, decompiler_path, game_decompiled_folder, is_prop=True)
        community_props_dict = []
        if community_map_vpk_file:
            community_props_dict = parse_vmdl_c_data(community_props_list, community_map_vpk_file, decompiler_path, game_decompiled_folder, is_prop=True)

        vmdl_c_props_dict = embed_props_dict + outer_props_dict + community_props_dict

        # GET ENTITY DATA
        log('[Entity] COLLECTING ENTITY DATA')
        entity_by_model: dict[str, list] = {}
        for entity in local_entity_data:
            if em := entity.get('model'):
                entity_by_model.setdefault(f"{em}_c", []).append(entity)
        _mdat_cache: dict[tuple, Any] = {}
        for mdl_idx, all_models in enumerate([vmdl_c_dict, vmdl_c_props_dict]):
            world_model = mdl_idx == 0
            for vmdl_c in all_models:
                if 'parsed_data' not in vmdl_c:
                    continue

                prop_vmdl_c_file = vmdl_c.get('vmdl_c_path')
                if prop_vmdl_c_file is None:
                    continue

                parsed_datas = vmdl_c.get('parsed_data')

                for parsed_data in parsed_datas:
                    original_tint_color = parsed_data.get('drawcall_color')
                    original_tint_color = srgb_to_linear_list(original_tint_color)

                    gltf_exported = False
                    transforms_num = 0
                    for entity in entity_by_model.get(prop_vmdl_c_file, []):
                        entity_model = entity.get('model')

                        if not world_model:
                            vmdl_c['is_entity'] = True

                        if 'entity_tint_color' not in parsed_data:
                            parsed_data['entity_tint_color'] = []

                        rendercolor = entity.get('rendercolor', [255, 255, 255])
                        if len(rendercolor) == 3:
                            renderamt = entity.get('renderamt', 255)
                            rendercolor.append(renderamt)

                        rendercolor = srgb_to_linear_list(rendercolor)
                        final_color = [x * y for x, y in zip(original_tint_color, rendercolor)]

                        parsed_data['entity_tint_color'].append(final_color)

                        layer_name = parsed_data.get('layer_name')
                        parsed_data['layer_name'] = layer_name if layer_name is not None else 'entities'

                        if world_model:
                            continue

                        transform = {'origin': entity.get('origin'), 'angles': entity.get('angles'), 'scales': entity.get('scales')}
                        if 'entity_transform' not in parsed_data:
                            parsed_data['entity_transform'] = []

                        parsed_data['entity_transform'].append(transform)
                        transforms_num += 1

                        if 'entity_data' not in parsed_data:
                            parsed_data['entity_data'] = []

                        e_data = {'entity_id': entity.get('entity_id')}

                        skin_value = entity.get('skin', 'default')
                        if 'entity_skin' not in parsed_data:
                            parsed_data['entity_skin'] = []

                        if entity.get('parentname') is not None:
                            e_data['parentname'] = entity.get('parentname')
                        if entity.get('targetname') is not None:
                            e_data['targetname'] = entity.get('targetname')
                        if entity.get('parentattachmentname') is not None:
                            e_data['parentattachmentname'] = entity.get('parentattachmentname')

                        if skin_value is not None:
                            parsed_data['entity_skin'].append(str(skin_value))

                        idleanim = entity.get('idleanim')
                        startinganim = entity.get('startinganim')
                        defaultanim = entity.get('defaultanim')
                        animname = idleanim or startinganim or defaultanim
                        if animname and isinstance(animname, str):
                            e_data['animname'] = animname
                            vmdl_c['animated'] = True

                        if (animname and isinstance(animname, str)) and not gltf_exported:
                            os_prop_vmdl_c_file = adl.join_paths(game_decompiled_folder, prop_vmdl_c_file)

                            prop_vpk = ''
                            if os_prop_vmdl_c_file in embed_props_list:
                                prop_vpk = vpk_filepath
                            elif os_prop_vmdl_c_file in outer_props_list:
                                prop_vpk = pak01_dir_vpk_file
                            elif os_prop_vmdl_c_file in community_props_list:
                                prop_vpk = community_map_vpk_file

                            if not prop_vpk:
                                log(f'[Decompile] Failed to find VPK for "{prop_vmdl_c_file}"')
                                continue

                            gltf_exists = False
                            if 'gltf_path' in vmdl_c:
                                gltf_exists = True

                            if not gltf_exists:
                                log(f'[Decompile] Decompiling "{entity_model}" to GLTF')
                                adl.subprocess_run([decompiler_path, '-i', prop_vpk, '-o', game_decompiled_folder, '-f', entity_model, '-d', '--gltf_export_format', 'gltf', '--gltf_export_animations', '--gltf_export_materials'])
                                gltf_path = adl.join_paths(game_decompiled_folder, entity_model.replace('.vmdl', '.gltf'))
                                gltf_exported = True

                                gltf_dir = os.path.dirname(gltf_path)
                                for f in glob.glob(os.path.join(gltf_dir, '*.png')) + glob.glob(os.path.join(gltf_dir, '*.vmat')):
                                    os.remove(f)

                                if os.path.exists(gltf_path):
                                    vmdl_c['gltf_path'] = gltf_path

                            if entity.get('targetname') is not None:
                                mdat_key = (prop_vpk, entity_model)
                                if mdat_key not in _mdat_cache:
                                    mdat_data = adl.subprocess_run([decompiler_path, '-i', prop_vpk, '-f', entity_model, '-b', 'MDAT'])
                                    mdat_lines = [line.strip() for line in mdat_data.stdout.splitlines()]
                                    try:
                                        dict_start_index = mdat_lines.index('{')
                                    except ValueError:
                                        _mdat_cache[mdat_key] = None
                                    else:
                                        end_index = next((b for b in range(dict_start_index, len(mdat_lines))
                                                          if mdat_lines[b].strip().startswith('---')),
                                                         len(mdat_lines))
                                        _mdat_cache[mdat_key] = parse_decompiled_data(prop_vmdl_c_file, mdat_lines[dict_start_index:end_index], '')
                                mdat_dict = _mdat_cache[mdat_key]
                                if mdat_dict is None:
                                    continue
                                m_attachments = mdat_dict.get('m_attachments', [])
                                if m_attachments:
                                    vmdl_c['bone_list'] = []
                                    for bone in m_attachments:
                                        bone_data = {'key': bone.get('key')}
                                        bone_part = bone.get('value')
                                        if bone_part is None:
                                            continue
                                        bone_name = bone_part.get('m_influenceNames')[0]
                                        bone_data['bone'] = bone_name
                                        vmdl_c['bone_list'].append(bone_data)

                        else:
                            vmdl_c['animated'] = False

                        parsed_data['entity_data'].append(e_data)

                        vmdl_c['entity_instances'] = transforms_num

        # PARSE VWNOD DATA
        log('[Parse] PARSING VWNOD DATA')
        parse_vwnod_c_data(local_vwnod_data, vmdl_c_dict, vmdl_c_props_dict)

        # CLEAN LIST OF DICTS
        log('[Parse] CLEANING VMDL DICT')
        vmdl_c_dict = [
            vmdl_c for vmdl_c in vmdl_c_dict
            if not (vmdl_c.get('model_materials') and any('/tools/' in m for m in vmdl_c['model_materials']))
        ]

        return vpk_decompiled_files, vmdl_c_dict, vmdl_c_props_dict


# =============================================================================
# Entrypoint
# =============================================================================

@timed
def run(cfg: Optional[ScriptConfig] = None) -> None:
    """
    Public entrypoint. Blueprint should call this, then read module globals.
    Must never return partial garbage silently: abort() on critical failures.
    """
    global bp_success, bp_models_filepath, bp_skybox_vpk_file, bp_map_dir
    bp_success = False
    bp_models_filepath = bp_skybox_vpk_file = bp_map_dir = ""

    try:
        if cfg is None:
            cfg = ScriptConfig()

        adl.set_verbose_logging(cfg.extended_log)
        log('===========================')
        log(f'{WIDGET_CAPTION} started...')
        log(f'Widget version: {cfg.widget_version}')
        log(f'PyToolkit version: {unreal.PluginBlueprintLibrary.get_plugin_version("PyToolkit")}')
        log(f'Config: {[(k, v) for k, v in vars(cfg).items()]}')

        paths = validate_config(cfg)

        decompiler_path = paths['decompiler_path']
        game_decompiled_folder = paths['game_decompiled_folder']
        map_vpk_file = paths['map_vpk_file']
        pak01_dir_vpk_file = paths['pak01_dir_vpk_file']
        prefix = paths['prefix']

        unreal.PyToolkitBPLibrary.reset_widget_message_log(cfg.map_name)

        # ---- Stage 1: VPK file lists ----
        log_part("VPK File Lists")
        community_addons_folder = rf"{cfg.game_folder}\\game\\csgo_community_addons"
        community_map_path = os.path.join(community_addons_folder, cfg.map_name)
        community_map_vpk_file = next(
            (os.path.join(root, file) for root, _, files in os.walk(community_map_path) for file in files if file.endswith('_dir.vpk')),
            ''
        )
        community_map_vpk_file_list = []
        community_map_vpk_decompiled_files = []
        if community_map_vpk_file:
            community_map_vpk_file_list = get_vpk_files(community_map_vpk_file, decompiler_path)
            with unreal.ScopedSlowTask(1.0, 'Decompiling community VPK') as slow_task:
                decompile_vpk_files(community_map_vpk_file, community_map_vpk_decompiled_files, decompiler_path, game_decompiled_folder, slow_task)

        map_vpk_file_list = get_vpk_files(map_vpk_file, decompiler_path)
        dir_vpk_file_list = get_vpk_files(pak01_dir_vpk_file, decompiler_path)

        entity_data_ = []

        # ---- Stage 2: Main VPK decompilation ----
        log_part("Main VPK")
        main_vpk_decompiled_files, world_vmdl_c_dict, world_vmdl_c_props_dict = decompile_map(
            map_vpk_file, entity_data_, cfg, paths,
            map_vpk_file_list, dir_vpk_file_list, community_map_vpk_file_list, community_map_vpk_file,
            is_sky=False
        )

        # Find map directory.  Adenex looked for "world_physics" but newer CS2
        # maps don't ship that file; fall back to any file inside maps/<name>/
        # (world.vrman_c, worldnodes/n0.vwnod_c, …).
        def _find_map_dir(files):
            for marker in ('world_physics', f'{os.sep}{cfg.map_name}{os.sep}', f'/{cfg.map_name}/'):
                m = next((os.path.dirname(f) for f in files if marker in f), None)
                if m:
                    if marker == 'world_physics':
                        return m
                    # For map_name marker, climb to the map_name folder itself.
                    parts = m.replace('/', os.sep).split(os.sep)
                    if cfg.map_name in parts:
                        return os.sep.join(parts[: parts.index(cfg.map_name) + 1])
                    return m
            return None

        map_dir = _find_map_dir(main_vpk_decompiled_files)
        log(f'[Main] Map directory: {map_dir}')
        if map_dir is None:
            abort('Cannot get map directory', log_prefix='[Main]')

        # ---- Stage 3: Skybox VPK decompilation ----
        log_part("Skybox VPK")
        skybox_vmdl_c_props_dict = []
        skybox_vmdl_c_dict = []

        skybox_vpk = next((f.get('targetmapname') for f in entity_data_ if f.get('classname') == 'skybox_reference'), None)
        if skybox_vpk is None:
            log('[Main] No skybox reference found')
            skybox_vpk_file = ''
        else:
            all_decompiled_files = main_vpk_decompiled_files + community_map_vpk_decompiled_files
            is_skybox_nested = any(("sky" in nested_vpk and '.vpk' in nested_vpk) for nested_vpk in all_decompiled_files)
            skybox_vpk_file = ''
            log(f'[Main] is_skybox_nested: {is_skybox_nested}')

            if is_skybox_nested:
                skybox_vpk_file = next((f for f in all_decompiled_files if f.endswith(os.path.normpath(skybox_vpk).replace('.vmap', '.vpk'))), None)
            else:
                skybox_vpk_file = adl.join_paths(prefix, skybox_vpk.replace(".vmap", ".vpk"))

            if skybox_vpk_file is None:
                log(f"[Main] Can't find skybox VPK file {skybox_vpk}", error=True)
            else:
                log(f'[Main] Skybox VPK file {skybox_vpk_file}')
                if not os.path.exists(skybox_vpk_file):
                    log(f"[Main] Can't find skybox VPK file in OS: {skybox_vpk_file}", error=True)
                else:
                    log(f'[Main] Found skybox VPK file: {skybox_vpk_file}')
                    skybox_vpk_decompiled_files, skybox_vmdl_c_dict, skybox_vmdl_c_props_dict = decompile_map(
                        skybox_vpk_file, entity_data_, cfg, paths,
                        map_vpk_file_list, dir_vpk_file_list, community_map_vpk_file_list, community_map_vpk_file,
                        is_sky=True
                    )

        models_dictionary = {
            "map_models": world_vmdl_c_dict,
            "skybox_models": skybox_vmdl_c_dict,
            "map_props_models": world_vmdl_c_props_dict,
            "skybox_props_models": skybox_vmdl_c_props_dict
        }

        # ---- Stage 4: Material parsing ----
        log_part("Materials")
        with unreal.ScopedSlowTask(4.0, 'Parsing materials') as slow_task:
            slow_task.make_dialog(True)
            log('[Material] WORKING WITH MATERIALS AND TEXTURES')
            all_materials_list = set()
            for part in models_dictionary:
                for vmdl in models_dictionary[part]:
                    model_materials = vmdl.get('model_materials')
                    if model_materials is not None and model_materials:
                        all_materials_list.update(model_materials)

            # env_sky entities reference a painted-cubemap vmat via the
            # `skyname` field (e.g. materials/skybox/sky_de_mirage.vmat).
            # That vmat is NOT in any mesh's model_materials list, so
            # without this pass it never gets pulled out of the VPK and
            # the Unity-side skybox loader has nothing to bind.
            for ent in entity_data_:
                if ent.get('classname') == 'env_sky':
                    skyname = ent.get('skyname')
                    if skyname:
                        # Some entity dumps wrap the value as
                        # `resource_name:"materials/..."` (often missing the
                        # closing quote). Strip both forms so the materials
                        # extraction sees the bare vmat path.
                        if skyname.startswith('resource_name:'):
                            skyname = skyname[len('resource_name:'):]
                        skyname = skyname.strip().strip('"').strip()
                        ent['skyname'] = skyname
                        if skyname:
                            all_materials_list.add(skyname.replace('.vmat', ''))

            slow_task.enter_progress_frame(1.0, f'Parsing {len(all_materials_list)} vmat files')
            all_vpk_files = [map_vpk_file, pak01_dir_vpk_file, community_map_vpk_file]
            materials_dict = parse_vmat_c_data(all_vpk_files, list(all_materials_list), decompiler_path, game_decompiled_folder)

            slow_task.enter_progress_frame(1.0, 'Extracting color texture reflectivity')
            extract_color_textures_reflectivity(materials_dict, all_vpk_files, decompiler_path, game_decompiled_folder, force=cfg.force_redecompile_textures)

            missing_textures_list = check_missing_textures(materials_dict, game_decompiled_folder, force=cfg.force_redecompile_textures)
            log(f'[Material] Missing textures: {len(missing_textures_list)}')
            slow_task.enter_progress_frame(1.0, f'Decompiling {len(missing_textures_list)} textures')
            decompile_textures(all_vpk_files, list(missing_textures_list), decompiler_path, game_decompiled_folder)

            slow_task.enter_progress_frame(1.0)

        # ---- Stage 5: ORM creation ----
        log_part("ORM")
        create_orm_textures(materials_dict, cfg.game, game_decompiled_folder)

        # ---- Stage 6: Save JSON outputs ----
        log_part("Save")
        entity_filepath = os.path.join(map_dir, f"{cfg.map_name}_entity_data.json")
        models_filepath = os.path.join(map_dir, f"{cfg.map_name}_models.json")
        materials_filepath = os.path.join(map_dir, f"{cfg.map_name}_materials.json")

        adl.save_json(models_filepath, models_dictionary)
        adl.save_json(entity_filepath, entity_data_)
        adl.save_json(materials_filepath, materials_dict)

        bp_success = True
        bp_models_filepath = models_filepath
        bp_skybox_vpk_file = skybox_vpk_file
        bp_map_dir = map_dir

        # ---- Notifications ----
        end_time = strftime("%Mm %Ss", gmtime(time() - start_time))
        notification_time = time() - start_time + 10

        if errors := adl.get_errors():
            for error in errors:
                unreal.PyToolkitBPLibrary.add_simple_message_to_widget_message_log(error, unreal.Severity.ERROR, True)

            if not adl.is_verbose_logging_enabled():
                for tl in errors:
                    unreal.log_warning(tl)

            unreal.PyToolkitBPLibrary.show_notification(
                f"{WIDGET_CAPTION} finished in {end_time}\\n"
                "There were errors during decompilation.\\n"
                "Check MessageLog / OutputLog for details.",
                expire_duration=notification_time,
                completion_state=unreal.State.FAIL
            )
        else:
            unreal.PyToolkitBPLibrary.show_notification(
                f"{WIDGET_CAPTION} finished in {end_time}",
                expire_duration=notification_time,
                completion_state=unreal.State.SUCCESS
            )

    except Exception as err:
        if not adl.is_verbose_logging_enabled():
            for tl in adl.get_logs():
                unreal.log_warning(tl)

        tb = traceback.extract_tb(err.__traceback__)
        last = tb[-1] if tb else None

        if last:
            log(f'[Main] Unhandled error at {last.lineno} → {last.line} | {err}', error=True)
        else:
            log(f'[Main] Unhandled error: {err}', error=True)

        notification_time = time() - start_time + 10
        unreal.PyToolkitBPLibrary.show_notification(
            f"{WIDGET_CAPTION} finished with errors!\\n"
            "Check Output Log for details.",
            expire_duration=notification_time,
            completion_state=unreal.State.FAIL,
        )
        raise

    finally:
        end_time = strftime("%Mm %Ss", gmtime(time() - start_time))
        if cfg and cfg.extended_log:
            log_execution_times()
        log(f'{WIDGET_CAPTION} finished! Total time: {end_time}.')
        log('===========================')


# CONFIG = ScriptConfig(
#     game="CS2",
#     map_name="de_anubis",
#     decompiler_path=r"D:\\Games_Decompiled\\Source2Viewer\\Source2Viewer-CLI.exe",
#     game_decompiled_folder=r"D:/Games_Decompiled/CS2",
#     game_folder=r"D:\\SteamLibrary\\steamapps\\common\\Counter-Strike Global Offensive",
#     map_vpk_file=rf"D:\\SteamLibrary\\steamapps\\common\\Counter-Strike Global Offensive/game/csgo/maps/de_anubis.vpk",
#     extended_log=True,
#     widget_version=0.1,
#     force_redecompile_textures=False,
# )
#
# # Entry point
# run(CONFIG)

# --- Auto-run guard ----------------------------------------------------
# Adenex's UE5 Blueprint injects `game`, `map_name`, `decompiler_path` etc.
# into the script's globals before executing it via PyExec. CS2MapToolV2
# imports this module as a library and invokes `run(cfg)` from the V2
# pipeline orchestrator with its own settings, so the auto-run block must
# be skipped when those Blueprint-supplied globals are absent.
if all(_n in globals() for _n in (
    "game", "map_name", "decompiler_path", "game_decompiled_folder",
    "game_folder", "map_vpk_file", "extended_log", "widget_version",
    "force_redecompile_textures",
)):
    cfg = ScriptConfig(
        game=game,
        map_name=map_name,
        decompiler_path=decompiler_path,
        game_decompiled_folder=game_decompiled_folder,
        game_folder=game_folder,
        map_vpk_file=map_vpk_file,
        extended_log=extended_log,
        widget_version=widget_version,
        force_redecompile_textures=force_redecompile_textures,
    )

    run(cfg)
