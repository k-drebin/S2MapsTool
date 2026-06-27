import csv
import hashlib
import inspect
import json
import os
import pathlib
import random
import re
import shutil
import string
import subprocess
import tempfile
from functools import wraps
from pprint import pformat
from time import time
from inspect import currentframe
from typing import Callable, Dict, Any, Iterable, Optional, List, Tuple, Literal, cast
import sys

# adenexlib was originally written for Unreal Engine 5's embedded Python
# runtime; CS2MapToolV2 runs standalone (PyQt6 + headless Blender + Unity
# C# importer), so the `unreal` module is replaced with a no-op stub. All
# engine-agnostic logic below (kv3_parser, vmat_parser, decompile_s2_batch,
# normalization helpers, JSON / CSV IO, timing decorators) is preserved
# verbatim from Adenex. UE5-only entry points (load_asset, create_data_table,
# spawn_actor_*, etc.) raise NotImplementedError because their job is done
# Unity-side by the C# importer reading the manifest JSON.
try:  # pragma: no cover - real Unreal import only inside UE5 editor
    import unreal  # type: ignore
    _HAS_UNREAL = True
except ImportError:
    _HAS_UNREAL = False

    # Standalone host stdio defaults to the OS code page on Windows (cp1252),
    # which crashes print() on the emoji chars in pipeline banner lines (✨, →).
    # Switch the streams to UTF-8 with replacement so log() never raises.
    for _stream in (sys.stdout, sys.stderr):
        try:
            _stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    class _UnrealStub:
        """Returns ``None`` for any attribute access; callable as a no-op.
        Lets type annotations like ``unreal.DataTable`` resolve to ``None``
        at module-load time without breaking the file outside UE5."""

        def __getattr__(self, _name):
            return None

        def __call__(self, *_args, **_kwargs):
            return None

    unreal = _UnrealStub()  # type: ignore

# ============================== Globals ==================================
version = 18

# Execution/diagnostics state
_execution_times: Dict[str, Dict[str, Any]] = {}
_error_set = set()
_log_set = set()
_asset_cache: Dict[str, Any] = {}
_verbose_logging: bool = True
_timed_logs_enabled: bool = True

# Unreal singletons — only initialized when running inside UE5; otherwise None.
if _HAS_UNREAL:
    editor_asset_lib = cast(Any, unreal.get_editor_subsystem(unreal.EditorAssetSubsystem))
    level_lib = cast(Any, unreal.get_editor_subsystem(unreal.EditorActorSubsystem))
    asset_tools = cast(Any, unreal.AssetToolsHelpers.get_asset_tools())
    u_path = unreal.Paths
else:
    editor_asset_lib = None
    level_lib = None
    asset_tools = None
    u_path = None

_LIB_ROOT = os.path.abspath(os.path.dirname(__file__))

# ========================= Logging & Verbosity ============================

def _to_log_string(value: Any, *, max_len: int = 20_000) -> str:
    """
    Convert any value to a safe, readable string for logging.
    - Uses pprint for complex structures.
    - Never raises.
    - Truncates extremely long output.
    """
    try:
        s = value if isinstance(value, str) else pformat(value, width=120, compact=False, sort_dicts=True)
    except Exception:
        try:
            s = repr(value)
        except Exception:
            s = "<unprintable value>"

    if len(s) > max_len:
        s = s[:max_len] + "... <truncated>"
    return s

def _line_outside_lib() -> int:
    """Returns (filename, lineno) of the first frame outside the library."""
    level = 1
    while True:
        try:
            f = sys._getframe(level)
        except ValueError:
            return 0
        filename = os.path.abspath(f.f_code.co_filename)
        if not filename.startswith(_LIB_ROOT):
            return f.f_lineno
        level += 1


def log(text: Any, *, error: bool = False, verbosity_level: str = "INFO", depth: int = 0) -> None:
    """Structured logging used across the module.

    - Prefixes messages with the *caller* line number for quick traceability.
    - Honors `_verbose_logging` for non-error messages.
    - Supports `depth` indentation for hierarchical "step ladder" logs.
    - Collects unique error texts in `_error_set`.
    """
    indent = "    " * max(0, depth)

    line_no = _line_outside_lib()
    line_str = str(line_no).zfill(4)

    message = _to_log_string(text)
    formatted_text = f"{line_str} - {verbosity_level} - {indent}{message}"

    if error:
        if _HAS_UNREAL:
            unreal.log_error(formatted_text)
        else:
            print(formatted_text, file=sys.stderr)
        _error_set.add(formatted_text)
        return

    _log_set.add(formatted_text)

    if _verbose_logging:
        if _HAS_UNREAL:
            # unreal.log_warning used to keep messages visible without being errors
            unreal.log_warning(formatted_text)
        else:
            print(formatted_text)


def show_unreal_message(caption: str, text: str, should_break: bool = False) -> None:
    """Wrapper around `show_message` with SystemExit.

    Outside UE5, falls back to stderr (no GUI dialog). The `should_break`
    SystemExit behavior is preserved so pipeline halts behave identically.
    """
    if _HAS_UNREAL:
        unreal.EditorDialog.show_message(unreal.Text(caption), unreal.Text(text), unreal.AppMsgType.OK, unreal.AppReturnType.OK)
    else:
        print(f"[{caption}] {text}", file=sys.stderr)
    if should_break:
        raise SystemExit


def set_verbose_logging(enabled: bool) -> None:
    """Enable/disable non-error logs (warnings/info)."""
    global _verbose_logging
    _verbose_logging = bool(enabled)


def get_errors() -> set[str]:
    """Return a copy of the collected error messages."""
    return set(_error_set)


def get_logs() -> set[str]:
    """Return a copy of the collected logging messages."""
    return set(_log_set)


def reset_errors() -> None:
    """Clear the collected error messages."""
    _error_set.clear()


def reset_logs() -> None:
    """Clear the collected logging messages."""
    _log_set.clear()


# ========================= Timing & Profiling =============================
def _short_repr(v, limit: int = 200) -> str:
    r = repr(v)
    return r if len(r) <= limit else r[:limit] + "..."


def log_args(func: Callable) -> Callable:
    """Decorator that logs function arguments when _verbose_logging is enabled."""

    sig = inspect.signature(func)

    @wraps(func)
    def _wrapper(*args, **kwargs):
        if _verbose_logging:
            try:
                bound = sig.bind_partial(*args, **kwargs)
                bound.apply_defaults()
                params = ", ".join(
                    f"{k}={_short_repr(v)}" for k, v in bound.arguments.items()
                )
                log(f"[VERBOSE] {func.__name__}({params})")
            except Exception:
                log(f"[VERBOSE] {func.__name__}(<failed to format args>)")

        return func(*args, **kwargs)

    return _wrapper


def timed(func: Callable) -> Callable:
    """
        Decorator to time a function and log start/finish.
        - Uses perf_counter() for high-resolution timing.
        - Aggregates totals in _execution_times.
    """

    @wraps(func)
    def _wrapper(*args, **kwargs):
        if _timed_logs_enabled:
            log(f"================= '{func.__name__}' started.")
        t0 = time()
        result = func(*args, **kwargs)
        elapsed = time() - t0
        if _timed_logs_enabled:
            log(f"================= '{func.__name__}' finished. Elapsed: {elapsed:.4f} seconds.")
        if func.__name__ in _execution_times:
            _execution_times[func.__name__]['total_time'] += elapsed
            _execution_times[func.__name__]['count'] += 1
        else:
            _execution_times[func.__name__] = {'total_time': elapsed, 'count': 1}
        return result

    return _wrapper


def enable_timed_logging(enabled: bool):
    """Enable/disable timed logs globally."""
    global _timed_logs_enabled
    _timed_logs_enabled = bool(enabled)


def is_verbose_logging_enabled() -> bool:
    """Return the current state of verbose logging."""
    return _verbose_logging


def log_execution_times() -> None:
    """Log total execution times and counts for each timed function."""
    if not _execution_times:
        log("No execution stats recorded yet.")
        return

    log(f"================= Execution stats =================")
    for ex in _execution_times:
        log(f"Function '{ex}' executed {_execution_times[ex]['count']} times, total execution time: {_execution_times[ex]['total_time']:.4f} seconds.")


def reset_execution_stats() -> None:
    """Clear recorded execution stats."""
    _execution_times.clear()


# ============================= Normalization Helpers =================================

def num(s: Any) -> Any:
    """
    Try to convert a string to int or float,
    otherwise return the original value unchanged.
    """
    if isinstance(s, str):
        try:
            s = int(s)
        except ValueError:
            try:
                s = float(s)
            except ValueError:
                return s
    return s


def as_bool(x: Any) -> bool:
    """Convert anything to bool."""
    _bool_true = {"1", "true", "yes", "on"}
    _bool_false = {"0", "false", "no", "off"}

    if isinstance(x, bool):
        return x
    if isinstance(x, (int, float)):
        return bool(x)
    if isinstance(x, str):
        s = x.strip().lower()
        if s in _bool_true:
            return True
        if s in _bool_false:
            return False
    return bool(x)


def as_float(x: Any) -> float:
    """Convert anything to float."""
    if isinstance(x, (int, float)):
        return float(x)
    if isinstance(x, str):
        return float(x.strip())
    raise TypeError(f"Cannot convert {x!r} to float")


def seq_to_rgba(seq: Iterable[Any]) -> Dict[str, float]:
    """Convert a sequence of 4 numbers to RGBA dict."""
    r, g, b, a = seq  # raises if length != 4
    return {"R": float(r), "G": float(g), "B": float(b), "A": float(a)}


def as_rgba(x: Any) -> Dict[str, float]:
    """
    Accepts:
      - list/tuple of 4 numbers
      - string like "[1 1 1 0]" or "[1.0 1.0 1.0 0.0]"
    """
    if isinstance(x, (list, tuple)):
        return seq_to_rgba(x)
    if isinstance(x, str):
        m = re.compile(r'^\s*\[([^\]]+)\]\s*$').match(x)
        if m:
            parts = m.group(1).split()
            if len(parts) == 4:
                return seq_to_rgba(float(p) for p in parts)
    raise TypeError(f"Cannot convert {x!r} to RGBA")


def as_vec(x: Any) -> List[Any]:
    """Convert anything to vec."""
    if isinstance(x, (list, tuple)):
        return list(x)
    if isinstance(x, str):
        m = re.compile(r'^\s*\[([^\]]+)\]\s*$').match(x)
        if m:
            parts = m.group(1).split()
            return [float(p) for p in parts]
    raise TypeError(f"Cannot convert {x!r} to VEC")


# ============================= Data Utils =================================

def clamp(n: float, min_: float, max_: float) -> float:
    """Clamp a number between `min_` and `max_`."""
    return max(min(n, max_), min_)


def random_hex(k: int = 6) -> str:
    """Return a random lowercase hex string of length `k`."""
    return "".join(random.choices("0123456789abcdef", k=k))


def check_ascii(s: str) -> bool:
    """Returns True if all characters are ASCII letters/digits/punct or space."""
    return all(c in string.ascii_letters or c in string.digits or c in string.punctuation or c == ' ' for c in s)


def to_valid_filename(original: str) -> str:
    """Convert arbitrary text to a filesystem-safe name by replacing
        disallowed characters with underscores.
    """
    return re.sub(r'[\s.!@#$%^&*(){}\[\]:;"\'<>,?]', '_', original)


def replace_chars(word: str, chars: str, replacement: str) -> str:
    """Replaces all occurrences of characters in 'chars' within 'word' with the specified 'replacement' character."""
    translation_table = str.maketrans(chars, replacement * len(chars))
    return word.translate(translation_table)


def srgb_to_linear(srgb: float, gamma: float = 2.2) -> float:
    return srgb / 12.92 if srgb <= 0.04045 else ((srgb + 0.055) / 1.055) ** gamma


# ============================ Path & Files =================================

def join_paths(*parts: str) -> str:
    """`os.path.join` + `normpath` convenience."""
    return os.path.normpath(os.path.join(*parts))


def save_json(filepath: str, json_data: Any, indent: int = 4) -> None:
    """Serialize JSON to disk with indentation."""
    with open(filepath, "w", encoding="utf-8") as f:
        json.dump(json_data, f, indent=indent)
    log(f"[JSON] File wrote to {filepath}")


def save_text(filepath: str, txt_data: Any) -> None:
    """Write text (string/list/dict) to disk."""
    if isinstance(txt_data, list):
        txt_data = "\n".join(txt_data)
    elif isinstance(txt_data, dict):
        txt_data = str(txt_data)
    with open(filepath, "w", encoding="utf-8") as f:
        f.write(txt_data)
    log(f"[TXT] File wrote to {filepath}")


def load_json_file(filepath: str) -> Any:
    """Load and parse a JSON file."""
    try:
        with open(filepath, encoding="utf-8") as json_file:
            return json.loads(json_file.read())
    except Exception as e:  # noqa: BLE001
        log(f"[JSON] Error loading JSON from {filepath}: {str(e)}", error=True)
        return None


def _json_fallback_serializer(obj: Any) -> Any:
    """
    Fallback JSON serializer for non-serializable objects.
    Converts unknown objects to a readable string representation.
    """
    try:
        return str(obj)
    except Exception:
        return f"<non-serializable: {type(obj).__name__}>"


def log_pretty_json(json_data: Any) -> None:
    """Pretty-print JSON via the logger."""
    formatted_json = json.dumps(json_data, indent=4, separators=(",", ": "), default=_json_fallback_serializer, ensure_ascii=False)
    log(formatted_json)


def get_ue_path(obj: Any, remove_path: bool = False) -> str:
    """Get the path of an Unreal Engine object. UE5-only — returns "" outside UE5."""
    if not _HAS_UNREAL:
        return ""
    return u_path.get_base_filename(obj.get_path_name(), remove_path=remove_path)


# =========================== CSV & Tabular IO ==============================

def parse_csv(filepath: Optional[str], expected_columns: Iterable[str], row_processor: Callable[[Dict[str, Any]], Any], depth=0) -> list:
    """
    Generic CSV parser that processes rows using a provided function.
    Returns a list of items returned by `row_processor`.
    """
    if not filepath:
        log(f"[CSV] {os.path.basename(filepath or '')} path not set. Skipping event parsing.", verbosity_level="WARNING", depth=depth)
        return []

    if not os.path.exists(filepath):
        log(f"[CSV] {os.path.basename(filepath)} not found at: {filepath}. Skipping event parsing.", verbosity_level="WARNING", depth=depth)
        return []

    out = []
    try:
        with open(filepath, "r", newline="", encoding="utf-8") as csvfile:
            reader = csv.DictReader(csvfile)
            fields = reader.fieldnames or []

            if not fields or not all(col in fields for col in expected_columns):
                log(f"{os.path.basename(filepath)} missing columns. Expected: {expected_columns}, Got: {fields}", error=True, verbosity_level="ERROR", depth=depth)
                show_unreal_message("", "Parser error, can't proceed.", True)
                return []

            for idx, row in enumerate(reader, start=1):
                if not all(key in row for key in expected_columns):
                    log(f"[CSV] Skip malformed row {idx} in {os.path.basename(filepath)} (missing keys). Row: {row}", error=True, verbosity_level="ERROR", depth=depth)
                    continue
                result = row_processor(row)
                if result is not None:
                    out.append(result)
    except Exception as exc:  # noqa: BLE001
        log(f"[CSV] Error reading {os.path.basename(filepath)}: {exc}", error=True, depth=depth)
        return []

    return out


# ==================== Unreal Engine Assets & Actors =======================
#
# These wrappers exist so V2 keeps the same call surface as Adenex's library.
# In UE5 they delegate to the real subsystems; in standalone Python (the
# CS2MapToolV2 case) the equivalent work is done by the Unity C# importer
# reading the manifest JSON, so each wrapper raises NotImplementedError to
# fail loudly if anyone wires UE5-bound logic into the standalone pipeline.

def _require_unreal(func_name: str) -> None:
    if not _HAS_UNREAL:
        raise NotImplementedError(
            f"{func_name}() requires Unreal Engine 5; CS2MapToolV2 targets Unity. "
            "The C# S2ImporterV2 in CS2_URP performs the equivalent operation "
            "by reading the V2 manifest JSON."
        )


def load_asset(asset_path: str, unreal_class: Optional[Any] = None, depth=0) -> Any:
    """
    Load an asset by path with optional class cast & caching.
    Logs detailed errors on load/cast failures.
    """
    _require_unreal("load_asset")
    key = asset_path
    cached = _asset_cache.get(key)
    if cached is not None:
        if unreal_class is None or (cached and unreal_class.cast(cached)):
            return cached
        log(f'Cached asset "{key}" found but not compatible with {unreal_class.__name__}, reloading.', verbosity_level='WARNING', depth=depth)
        _asset_cache.pop(key, None)

    loaded = editor_asset_lib.load_asset(u_path.get_base_filename(key, remove_path=False))
    if loaded is None:
        log(f'Failed to load asset: {key}', error=True, verbosity_level='ERROR', depth=depth)
        return None

    if unreal_class is None:
        _asset_cache[key] = loaded
        return loaded

    try:
        casted = unreal_class.cast(loaded)
        if casted:
            _asset_cache[key] = casted
            return casted
        log(f'Failed to cast asset "{key}" to class {unreal_class.__name__}. Asset loaded but type mismatch.', error=True, verbosity_level='ERROR', depth=depth)
        _asset_cache[key] = loaded
        return loaded
    except AttributeError as e:
        log(f'AttributeError casting asset "{key}" to class {unreal_class.__name__}. Error: {str(e)}', error=True, verbosity_level='ERROR', depth=depth)
        _asset_cache[key] = loaded
        return loaded
    except Exception as e:
        log(f'Unexpected error while casting asset "{key}" to class {unreal_class.__name__}. Error: {str(e)}', error=True, verbosity_level='ERROR', depth=depth)
        _asset_cache[key] = loaded
        return loaded


def reset_assets_cache():
    _asset_cache.clear()


def create_data_table(dt_name: str, destination_path: str, dt_struct: Any, depth=0) -> Any:
    """Create and save a `unreal.DataTable` asset with the given struct."""
    _require_unreal("create_data_table")
    dt_factory = unreal.DataTableFactory()
    dt_factory.struct = dt_struct
    dt_factory.create_new = True
    dt = asset_tools.create_asset(dt_name, destination_path, unreal.DataTable.static_class(), dt_factory)
    dt_obj = unreal.DataTable.cast(dt)
    log(f'Created data table asset: "{dt_name}" at "{destination_path}"', verbosity_level='INFO', depth=depth)
    editor_asset_lib.save_loaded_asset(dt_obj)

    return dt_obj


def read_data_table(data_table: Any) -> List[Dict[str, Any]]:
    """Return rows of a `DataTable` as Python objects via JSON export."""
    _require_unreal("read_data_table")
    data_table_string = data_table.export_to_json_string()
    return json.loads(data_table_string) if data_table_string else []


def spawn_actor_from_class(unreal_class, loc, rot, depth=0):
    """Spawn an actor given its `unreal_class`, logging the action."""
    _require_unreal("spawn_actor_from_class")
    # log(f'Spawned actor: {unreal_class}', depth=depth)
    return unreal_class.cast(level_lib.spawn_actor_from_class(unreal_class, loc, rot))


def spawn_actor_from_object(ue_object, loc, rot, depth=0):
    """Spawn an actor using an asset/object reference, logging the action."""
    _require_unreal("spawn_actor_from_object")
    # log(f'Spawned actor: {u_path.get_base_filename(ue_object.get_path_name(), remove_path=False)}', depth=depth)
    return level_lib.spawn_actor_from_object(ue_object, loc, rot)


def spawn_actor_from_path(ue_path, loc, rot):
    """Spawn an actor using object path, logging the action."""
    _require_unreal("spawn_actor_from_path")
    asset = load_asset(u_path.get_base_filename(ue_path.get_path_name(), remove_path=False))
    return spawn_actor_from_object(asset, loc, rot)


def get_component_by_class(unreal_actor: Any, unreal_class: Any, depth: int = 0) -> Optional[Any]:
    """Retrieves the component of the specified class from the Unreal actor and casts it to the desired class."""
    _require_unreal("get_component_by_class")
    component = unreal_actor.get_component_by_class(unreal_class)
    if not component:
        log(f"[Actor] No component of class {unreal_class.__name__} found in the actor.", error=True, verbosity_level='ERROR', depth=depth)
        return None

    try:
        casted_component = unreal_class.cast(component)
        if not casted_component:
            log(f"[Actor] Failed to cast component to class {unreal_class.__name__}.", error=True, verbosity_level='ERROR', depth=depth)
            return None
        return casted_component

    except AttributeError as e:
        log(f'[Actor] AttributeError while casting component to class {unreal_class.__name__}. Error: {str(e)}', error=True, verbosity_level='ERROR', depth=depth)
        return None
    except Exception as e:
        log(f'[Actor] Unexpected error while casting component to class {unreal_class.__name__}. Error: {str(e)}', error=True, verbosity_level='ERROR', depth=depth)
        return None


# ============================== Subprocess and S2 files =================================

def subprocess_run(args: list, show_console=False) -> Optional[subprocess.CompletedProcess]:
    """Wrapper around `subprocess.run`."""
    if show_console:
        subprocess.run(args)
        return None
    else:
        try:
            return subprocess.run(args, capture_output=True, text=True, creationflags=subprocess.CREATE_NO_WINDOW)
        except Exception as e:
            log(f'[Subprocess] Command: {args}')
            log(f'[Subprocess] An unexpected error occurred while running subprocess. Error: {str(e)}', error=True)
            raise e


def decompile_s2_batch(decompiler_exe: str, sources: Iterable[str], allowed_ext: Optional[List[str]] = None) -> None:
    """
    Run a Source 2 decompiler once over a staged temp folder, then move results back.
    - decompiler_exe: path to external decompiler
    - sources: files and/or directories to search
    - allowed_ext: e.g. [".vmat_c", ".vmdl_c", ".vtex_c"]; if None, process *all* *_c files
    """

    def _sha16(s: str) -> str:
        return hashlib.sha1(s.encode("utf-8")).hexdigest()[:16]

    def _dst_for(src: pathlib.Path) -> pathlib.Path:
        # Strip trailing "_c" from the last extension (".vmat_c" -> ".vmat")
        ext = src.suffix
        return src.with_suffix(ext[:-2]) if ext.endswith("_c") else src

    def _needs(src: pathlib.Path, dst: pathlib.Path) -> bool:
        try:
            return (not dst.exists()) or (src.stat().st_mtime > dst.stat().st_mtime)
        except FileNotFoundError:
            return True

    def _try_link(src: pathlib.Path, dst: pathlib.Path) -> bool:
        try:
            os.link(src, dst);
            return True
        except Exception:
            return False

    def _expected_temp_out(temp_in: pathlib.Path) -> pathlib.Path:
        return temp_in.with_suffix(temp_in.suffix[:-2])  # drop "_c"

    def _find_sources(items: Iterable[str], exts: Optional[List[str]]) -> List[pathlib.Path]:
        if not items:
            return []

        out: List[pathlib.Path] = []
        exts_l = [e.lower() for e in exts] if exts else None
        for it in items:
            p = pathlib.Path(it)
            if p.is_file():
                if p.suffix.lower().endswith("_c") and (not exts_l or p.suffix.lower() in exts_l):
                    out.append(p)
            elif p.is_dir():
                for root, _, files in os.walk(p):
                    for name in files:
                        q = pathlib.Path(root, name)
                        sfx = q.suffix.lower()
                        if sfx.endswith("_c") and (not exts_l or sfx in exts_l):
                            out.append(q)
        return out

    def _stage(files: List[pathlib.Path]) -> tuple[str, Dict[str, pathlib.Path], List[pathlib.Path]]:
        tmp = tempfile.mkdtemp(prefix="s2c_")
        m: Dict[str, pathlib.Path] = {}
        staged: List[pathlib.Path] = []
        root = pathlib.Path(tmp)
        for f in files:
            dst = _dst_for(f)
            if not _needs(f, dst):
                continue
            tin = root / f"{_sha16(str(f))}__{f.name}"
            tin.parent.mkdir(parents=True, exist_ok=True)
            if not _try_link(f, tin):
                shutil.copy2(f, tin)
            m[str(tin)] = dst
            staged.append(tin)
        return tmp, m, staged

    def _run_tool(exe: str, input_dir: str) -> int:
        return subprocess.run(
            [exe, "-i", input_dir, "-o", input_dir, "-d"],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
        ).returncode

    def _collect(temp_map: Dict[str, pathlib.Path]) -> int:
        moved = 0
        for tin_s, out_path in temp_map.items():
            tout = _expected_temp_out(pathlib.Path(tin_s))
            if tout.exists():
                out_path.parent.mkdir(parents=True, exist_ok=True)
                try:
                    shutil.move(str(tout), str(out_path))
                except Exception:
                    shutil.copy2(tout, out_path)
                    try:
                        tout.unlink()
                    except Exception:
                        pass
                moved += 1
        return moved

    candidates = _find_sources(sources, allowed_ext)
    if not candidates:
        return

    tmp, temp_map, staged = _stage(candidates)
    try:
        print(f"Found {len(candidates)}; staged {len(staged)} → {tmp}")
        if not staged:
            print("Up to date.");
            return
        rc = _run_tool(decompiler_exe, tmp)
        if rc != 0:
            print(f"Tool exit code {rc}; collecting partial results.")
        done = _collect(temp_map)
        print(f"Wrote {done} file(s); {len(staged) - done} failed.")
    finally:
        try:
            shutil.rmtree(tmp)
        except Exception:
            pass


# # ============================== Valve assets =================================

# --- regexes ------------------------------------------------------------------

RE_KEYVAL = re.compile(r'^\s*"([^"]+)"\s*"([^"]*)"\s*$')
RE_BLOCK_START = re.compile(r'^\s*"([^"]+)"\s*\{\s*$')
RE_BLOCK_END = re.compile(r'^\s*\}\s*$')
RE_VECTOR = re.compile(r'^\s*\[([^\]]+)\]\s*$')
RE_HEADER_LINE = re.compile(r'^\s*"[^"]+"\s*$')  # e.g., "Layer0"


# --- scalar coercion ----------------------------------------------------------

def _parse_vector(s: str) -> Optional[List[float]]:
    m = RE_VECTOR.match(s)
    if not m:
        return None
    parts = m.group(1).split()
    try:
        return [float(p) for p in parts]
    except ValueError:
        return None


def _coerce_value(raw: str) -> Any:
    """
    Coerce VMAT scalar value:
    - "[a b c d]" -> list[float]
    - numeric strings -> int/float
    - else -> original string
    """
    vec = _parse_vector(raw)
    if vec is not None:
        return vec
    return num(raw)


# --- VMAT reader --------------------------------------------------------------
def vmat_reader(vmat_filepath: str) -> Dict[str, Any]:
    """Parse a VMAT (KeyValues-like) file into a nested dict"""
    with open(vmat_filepath, encoding="utf-8") as f:
        lines = [ln.rstrip("\n") for ln in f]

    if not lines:
        return {}

    # Skip empty lines, then optional "LayerX" header
    idx = 0
    while idx < len(lines) and not lines[idx].strip():
        idx += 1
    if idx < len(lines) and RE_HEADER_LINE.match(lines[idx]):
        idx += 1

    root: Dict[str, Any] = {}
    stack: List[Dict[str, Any]] = [root]

    for line in lines[idx:]:
        if not line.strip():
            continue

        # Block end
        if RE_BLOCK_END.match(line):
            if len(stack) == 1:
                # Unbalanced '}' – ignore gracefully
                continue
            stack.pop()
            continue

        # Block start: "Key" {
        m = RE_BLOCK_START.match(line)
        if m:
            key = m.group(1)
            new_block: Dict[str, Any] = {}
            stack[-1][key] = new_block
            stack.append(new_block)
            continue

        # Key/Value: "Key" "Value"
        m = RE_KEYVAL.match(line)
        if m:
            key, raw_val = m.group(1), m.group(2)
            stack[-1][key] = _coerce_value(raw_val)
            continue

    # Remove top-level Texture* keys
    root = {k: v for k, v in root.items() if not k.startswith("Texture")}
    return root


# --- high-level parser --------------------------------------------------------

def vmat_parser(material_path: str, only_allowed_shader: bool = False,
                shadername: str = ".vfx", skip_stickers: bool = True, depth=0) -> Optional[Dict[str, Any]]:
    """Parse a VMAT into normalized parameters."""
    material: Dict[str, Any] = vmat_reader(material_path)

    if only_allowed_shader and material.get('shader') != f'{shadername}.vfx':
        return None

    out: Dict[str, Any] = {}

    prefix_casters = (
        (("g_b", "F_"), as_bool),
        (("g_n", "g_fl"), as_float),
        (("g_v",), as_vec),
    )

    for key, val in material.items():
        # Skip sticker-related top-level keys (unchanged from your code)
        if "sticker" in key.lower() and skip_stickers:
            continue

        # 1) If this is a nested block, copy/normalize its inner values
        if isinstance(val, dict):
            for nkey, nval in val.items():
                # Try RGBA coercion for vector-like leaves
                try:
                    if (
                            isinstance(nval, (list, tuple)) and len(nval) == 4
                    ) or (isinstance(nval, str) and RE_VECTOR.match(nval)):
                        nval = as_vec(nval)
                except Exception:
                    pass
                out[nkey] = nval

            # For blocks, also keep the original block under its key
            out[key] = val
            continue

        # 2) Scalar or list/tuple value at the top level — cast by prefix
        casted = val
        for prefixes, caster in prefix_casters:
            if key.startswith(prefixes):
                try:
                    casted = caster(val)
                except Exception:
                    log(f"Failed to cast {key}={val!r} with {caster.__name__}", verbosity_level="WARNING", depth=depth)
                    pass
                break

        # Also normalize vector-like scalars at top level
        try:
            if (
                    isinstance(casted, (list, tuple)) and len(casted) == 4
            ) or (isinstance(casted, str) and RE_VECTOR.match(casted)):
                casted = as_vec(casted)
        except Exception:
            pass

        out[key] = casted

    return out


def kv3_parser(path: str):
    """
    Parse a Valve KV3 file (e.g., .vcompmat) into Python structures.

    Args:
        path: Path to the .vcompmat/.kv3 file.

    Returns:
        dict / list / str / int / float / bool / None.
    """

    with open(path, "r", encoding="utf-8", errors="replace") as f:
        text = f.read()

    token_spec = [
        ("WS", r"[ \t\r\n]+"),
        ("COMMENT", r"//[^\n]*"),
        ("LBRACE", r"\{"),
        ("RBRACE", r"\}"),
        ("LBRACK", r"\["),
        ("RBRACK", r"\]"),
        ("EQUAL", r"="),
        ("COLON", r":"),
        ("COMMA", r","),
        ("STRING", r'"(?:\\.|[^"\\])*"'),
        ("NUMBER", r"-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?"),
        ("IDENT", r"[A-Za-z_][A-Za-z0-9_]*"),
        ("OTHER", r"."),
    ]
    tok_re = re.compile("|".join(f"(?P<{n}>{p})" for n, p in token_spec), re.S)

    def _unescape(literal: str) -> str:
        body = literal[1:-1]
        return bytes(body, "utf-8").decode("unicode_escape")

    def _tokenize(source: str):
        # strip KV3 XML header comment <!-- ... -->
        source = re.sub(r"<!--.*?-->\s*", "", source, flags=re.S)
        for m in tok_re.finditer(source):
            kind = m.lastgroup
            # Narrow None away for type checkers
            assert kind is not None
            val = m.group()
            if kind in ("WS", "COMMENT"):
                continue
            if kind == "STRING":
                val = _unescape(val)
            yield (kind, val, m.start())
        # Single EOF token to simplify peek logic
        yield "EOF", "", len(source)

    tokens = list(_tokenize(text))
    index = 0

    def _peek():
        return tokens[index]

    def _pop(expected=None):
        nonlocal index
        tok = _peek()
        if expected is not None and tok[0] != expected:
            raise SyntaxError(f"Expected {expected}, got {tok[0]} at char {tok[2]}")
        index += 1
        return tok

    def _next_is(kind: str) -> bool:
        return index + 1 < len(tokens) and tokens[index + 1][0] == kind

    def _parse_value() -> Any:
        kind, val, pos = _peek()

        if kind == "LBRACE":
            return _parse_object()
        if kind == "LBRACK":
            return _parse_array()
        if kind == "STRING":
            _pop()
            return val
        if kind == "NUMBER":
            _pop()
            if any(c in val for c in ".eE"):
                try:
                    return float(val)
                except ValueError:
                    return val
            try:
                return int(val)
            except ValueError:
                return val
        if kind == "IDENT":
            # typed value: IDENT ':' <value>
            if _next_is("COLON"):
                type_name = val
                _pop()  # IDENT
                _pop("COLON")  # :
                inner = _parse_value()
                return inner

            # literals
            if val == "true":
                _pop()
                return True
            if val == "false":
                _pop()
                return False
            if val == "null":
                _pop()
                return None
            if val in ("Infinity", "-Infinity", "NaN"):
                _pop()
                return None

            # bare identifier -> string
            _pop()
            return val

        raise SyntaxError(f"Unexpected token {kind} {val!r} at char {pos}")

    def _parse_key() -> str:
        kind, val, pos = _peek()
        if kind in ("IDENT", "STRING"):
            _pop()
            return val
        raise SyntaxError(f"Expected key, got {kind} at char {pos}")

    def _parse_object() -> Dict[str, Any]:
        _pop("LBRACE")
        obj: Dict[str, Any] = {}
        first = True
        while True:
            kind, _, _ = _peek()
            if kind == "RBRACE":
                _pop()
                break
            if not first and kind == "COMMA":
                _pop()
                kind, _, _ = _peek()
            if kind == "RBRACE":
                _pop()
                break

            key = _parse_key()
            sep_kind, _, pos = _peek()
            if sep_kind not in ("EQUAL", "COLON"):
                raise SyntaxError(f'Expected "=" or ":", got {sep_kind} at char {pos}')
            _pop()  # '=' or ':'
            obj[key] = _parse_value()
            first = False
        return obj

    def _parse_array() -> list[Any]:
        _pop("LBRACK")
        arr: list[Any] = []
        first = True
        while True:
            kind, _, _ = _peek()
            if kind == "RBRACK":
                _pop()
                break
            if not first and kind == "COMMA":
                _pop()
                kind, _, _ = _peek()
            if kind == "RBRACK":
                _pop()
                break
            arr.append(_parse_value())
            first = False
        return arr

    result = _parse_value()

    # After a valid parse, only EOF should remain
    kind, _, pos = _peek()
    if kind != "EOF":
        raise SyntaxError(f"Trailing content after valid KV3 at char {pos}: {kind}")

    return result
