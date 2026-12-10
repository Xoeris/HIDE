"""
Xalme Bridge Worker for HIDE
------------------------------------
Stdio JSON-lines bridge that lets HIDE (C#/WPF) drive the native
Xalme-XE engine (xalme_xe) and Xalme Models (.xesc) exactly like the
Xalme CLI does, plus unlock the XEM knowledge repository.

Protocol (one JSON object per line):
  -> {"type": "hello"}
  <- {"type": "hello", "ok": true, "python": "...", "torch": "...",
      "engine_found": bool, "engine_path": "..."}

  -> {"type": "load", "path": "<model.xesc>", "device": "auto"}
  <- {"type": "loaded", "ok": true, "device": "...", "metadata": {...}}
  <- {"type": "error", "request": "load", "message": "..."}

  -> {"type": "generate", "prompt": "...", "max_tokens": 1024,
      "temperature": 0.8, "top_k": 40}
  <- {"type": "token", "text": "..."}   (streamed per generated token)
  <- {"type": "done", "ok": true, "cancelled": bool}
  <- {"type": "error", "request": "generate", "message": "..."}

  -> {"type": "cancel"}   (takes effect between generated tokens)

  -> {"type": "xem"}
  <- {"type": "xem", "ok": true, "unlocked": bool,
      "compiled_file": "...|null", "knowledge": {...}}

  -> {"type": "shutdown"}
  <- {"type": "bye", "ok": true}    then the worker exits

Only JSON lines are ever written to stdout; diagnostics go to stderr.
"""

import io
import json
import os
import pickle
import struct
import sys
import threading
import zlib

if hasattr(sys.stdout, "reconfigure"):
    try:
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stderr.reconfigure(encoding="utf-8")
    except Exception:
        pass

_WRITE_LOCK = threading.Lock()
_STATE_LOCK = threading.Lock()

_MODEL = None
_TOKENIZER = None
_GENERATING = False
_CANCEL_EVENT = threading.Event()

_ENGINE = {"root": None, "module": None}

# The 'magic' key for .xem obfuscation - mirrors xalme_cli/xem.py.
_XEM_MAGIC = b"XOERIS-ENGINEERING-SYSTEMS"


def _emit(obj):
    line = json.dumps(obj, ensure_ascii=False, default=str)
    with _WRITE_LOCK:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()


def _walk_up_candidates(start_dir, tail_parts, max_up=12):
    """Yield start_dir/tail_parts for start_dir and each of its parents."""
    d = os.path.abspath(start_dir)
    tail = tail_parts if isinstance(tail_parts, (list, tuple)) else (tail_parts,)
    for _ in range(max_up):
        yield os.path.join(d, *tail)
        parent = os.path.dirname(d)
        if parent == d:
            break
        d = parent


# ---------------------------------------------------------------------------
# Engine discovery / import
# ---------------------------------------------------------------------------

_DEFAULT_ENGINE_ROOT = r"D:\Home\Projects\Users\Acelbyte\Categories\Programmings\projects\applications\Xalme\engine"


def find_engine_root(hint=None):
    candidates = []

    def add(p):
        if p:
            candidates.append(os.path.abspath(p))

    add(hint)

    env = os.environ.get("XALME_ENGINE_PATH")
    if env:
        add(env if os.path.basename(env) == "engine" else os.path.join(env, "engine"))
    home = os.environ.get("XALME_HOME")
    if home:
        add(os.path.join(home, "engine"))

    # Hardcoded default (per project setup).
    add(_DEFAULT_ENGINE_ROOT)

    # Search bases: process cwd (the IDE's exe dir) and this script's dir.
    bases = []
    try:
        bases.append(os.getcwd())
    except Exception:
        pass
    bases.append(os.path.dirname(os.path.abspath(__file__)))

    for base in bases:
        # Deployed layout: <exe>/engine or <exe>/../engine style trees.
        for up in _walk_up_candidates(base, ("engine",)):
            add(up)
        # Xoeris applications layout: .../<root>/applications/Xalme/engine
        for up in _walk_up_candidates(base, ("Xalme", "engine")):
            add(up)

    seen = set()
    for cand in candidates:
        if cand in seen:
            continue
        seen.add(cand)
        if os.path.isdir(os.path.join(cand, "xalme_xe")):
            return cand
    return None


def ensure_engine(hint=None):
    """Import xalme_xe once, adding its repo path to sys.path on the fly."""
    if _ENGINE["module"] is not None:
        return True, _ENGINE["root"]

    root = find_engine_root(hint)
    if root is None:
        return False, None

    if root not in sys.path:
        sys.path.insert(0, root)
    try:
        import xalme_xe
        _ENGINE["module"] = xalme_xe
        _ENGINE["root"] = root
        return True, root
    except Exception as e:
        raise RuntimeError(f"failed to import xalme_xe from '{root}': {e}")


# ---------------------------------------------------------------------------
# .xesc header reading (mirrors engine/xalme_xe/format.py)
# ---------------------------------------------------------------------------

def read_xesc_metadata(path):
    with open(path, "rb") as f:
        magic = f.read(4)
        if magic != b"XESC":
            raise ValueError(f"invalid magic bytes: {magic!r}")
        version, = struct.unpack("<I", f.read(4))
        meta_len, = struct.unpack("<Q", f.read(8))
        metadata = json.loads(f.read(meta_len).decode("utf-8"))
    return metadata


# ---------------------------------------------------------------------------
# Request handlers
# ---------------------------------------------------------------------------

def hello_info():
    info = {
        "type": "hello",
        "ok": True,
        "python": sys.version.split()[0],
        "torch": None,
        "tokenizers": None,
        "engine_found": False,
        "engine_path": None,
    }
    try:
        import torch
        info["torch"] = torch.__version__
    except Exception:
        pass
    try:
        import tokenizers
        info["tokenizers"] = getattr(tokenizers, "__version__", "?")
    except Exception:
        pass
    try:
        ok, root = ensure_engine(None)
        info["engine_found"] = bool(ok)
        info["engine_path"] = root
    except Exception as e:
        info["engine_error"] = str(e)
    return info


def handle_load(req):
    global _MODEL, _TOKENIZER

    ok, root = ensure_engine(req.get("engine_path"))
    if not ok:
        raise RuntimeError(
            "Xalme-XE engine not found. Set XALME_ENGINE_PATH to the folder "
            "containing 'xalme_xe', or place an 'engine' directory next to "
            "the app (the one from applications/Xalme/engine)."
        )

    path = req.get("path") or ""
    if not path or not os.path.isfile(path):
        raise RuntimeError(f"model file not found: {path}")

    device = req.get("device") or "auto"
    xalme_xe = _ENGINE["module"]

    with _STATE_LOCK:
        _CANCEL_EVENT.clear()
        model = xalme_xe.XalmeTransformer.load(str(path), device=device)
        tokenizer = xalme_xe.XalmeTokenizer.load(str(path))
        _MODEL = model
        _TOKENIZER = tokenizer

    dev = next(model.parameters()).device
    arch = {}
    try:
        arch = read_xesc_metadata(path)
    except Exception as e:
        arch = {"warning": f"could not read header: {e}"}

    return {"device": str(dev), "metadata": arch, "engine_path": root}


def handle_generate(req):
    global _GENERATING

    with _STATE_LOCK:
        model, tokenizer = _MODEL, _TOKENIZER
        if model is None or tokenizer is None:
            raise RuntimeError("No model loaded. Send a 'load' request first.")
        if _GENERATING:
            raise RuntimeError("a generation is already in progress")
        _GENERATING = True

    try:
        import torch
        _CANCEL_EVENT.clear()

        prompt = req.get("prompt") or ""
        max_tokens = int(req.get("max_tokens") or 1024)
        temperature = float(req.get("temperature") or 0.8)
        top_k = int(req.get("top_k") or 40)
        top_p = req.get("top_p")
        top_p = float(top_p) if top_p is not None else None
        repetition_penalty = float(req.get("repetition_penalty") or 1.2)
        no_repeat_ngram_size = int(req.get("no_repeat_ngram_size") or 3)
        if no_repeat_ngram_size <= 0:
            no_repeat_ngram_size = None

        device = next(model.parameters()).device
        input_ids = torch.tensor([tokenizer.encode(prompt)], dtype=torch.long, device=device)

        idx = input_ids
        block_size = model.config.block_size
        tail = ""
        with torch.no_grad():
            for _ in range(max_tokens):
                if _CANCEL_EVENT.is_set():
                    break
                idx_cond = idx if idx.size(1) <= block_size else idx[:, -block_size:]
                logits, _ = model(idx_cond)
                logits = logits[:, -1, :] / max(temperature, 1e-6)

                if repetition_penalty and repetition_penalty != 1.0:
                    seen = torch.unique(idx[0])
                    seen_logits = logits[0, seen]
                    logits[0, seen] = torch.where(seen_logits > 0, seen_logits / repetition_penalty, seen_logits * repetition_penalty)

                if no_repeat_ngram_size and idx.size(1) >= no_repeat_ngram_size:
                    seq = idx[0].tolist()
                    n = no_repeat_ngram_size
                    prefix = tuple(seq[-(n - 1):])
                    banned = set()
                    for i in range(len(seq) - n + 1):
                        if tuple(seq[i:i + n - 1]) == prefix:
                            banned.add(seq[i + n - 1])
                    if banned:
                        logits[0, list(banned)] = -float("Inf")

                if top_k is not None and top_k > 0:
                    k = min(top_k, logits.size(-1))
                    v, _ = torch.topk(logits, k)
                    logits[logits < v[:, [-1]]] = -float("Inf")

                if top_p is not None:
                    sorted_logits, sorted_idx = torch.sort(logits, descending=True, dim=-1)
                    sorted_probs = torch.nn.functional.softmax(sorted_logits, dim=-1)
                    cum_probs = torch.cumsum(sorted_probs, dim=-1)
                    sorted_mask = cum_probs - sorted_probs > top_p
                    sorted_logits[sorted_mask] = -float("Inf")
                    logits = torch.full_like(logits, -float("Inf")).scatter(1, sorted_idx, sorted_logits)

                probs = torch.nn.functional.softmax(logits, dim=-1)
                idx_next = torch.multinomial(probs, num_samples=1)
                token_text = tokenizer.decode([idx_next[0].item()])
                if token_text:
                    _emit({"type": "token", "text": token_text})
                    tail += token_text
                    if len(tail) > 32:
                        tail = tail[-32:]
                    if tail.rstrip().endswith("\nUser:") or tail.rstrip().endswith("\nSystem:"):
                        break
                    if any(s in tail for s in ("<|endoftext|>", "</s>", "<pad>", "<unk>")):
                        break
                idx = torch.cat((idx, idx_next), dim=1)

        return {"cancelled": _CANCEL_EVENT.is_set()}
    finally:
        with _STATE_LOCK:
            _GENERATING = False


def find_xem_file():
    candidates = []

    env = os.environ.get("XALME_XEM_FILE")
    if env:
        candidates.append(env)

    candidates.append(
        os.path.join(os.path.expanduser("~"), ".xalme", "xem", "xalme.xem")
    )

    for base in [os.getcwd(), os.path.dirname(os.path.abspath(__file__))]:
        # Xoeris applications layout: .../applications/Xalme/cli/xalme_cli/xalme.xem
        for up in _walk_up_candidates(base, ("cli", "xalme_cli", "xalme.xem")):
            candidates.append(up)
        for up in _walk_up_candidates(base, ("Xalme", "cli", "xalme_cli", "xalme.xem")):
            candidates.append(up)

    for cand in candidates:
        if cand and os.path.isfile(cand):
            return cand
    return None


def handle_xem():
    """Unlock and read the compiled XEM repository (mirrors xem.py)."""
    knowledge = {}
    unlocked = False
    compiled = find_xem_file()

    if compiled:
        try:
            with open(compiled, "rb") as f:
                raw = f.read()
            decrypted = bytes(
                b ^ _XEM_MAGIC[i % len(_XEM_MAGIC)] for i, b in enumerate(raw)
            )
            data = pickle.loads(zlib.decompress(decrypted))
            if isinstance(data, dict):
                knowledge.update(data)
                unlocked = True
        except Exception:
            unlocked = False

    # Merge user-added knowledge.json on top (user keys win, like xem.py).
    kj = os.path.join(os.path.expanduser("~"), ".xalme", "xem", "knowledge.json")
    if os.path.isfile(kj):
        try:
            with open(kj, "r", encoding="utf-8") as f:
                user = json.load(f)
            for k, v in user.items():
                if k not in knowledge or k == "metadata":
                    knowledge[k] = v
        except Exception:
            pass

    return {"unlocked": unlocked, "compiled_file": compiled, "knowledge": knowledge}


def handle_render_xtf(req):
    """Render an .xtf file to Markdown via the engine's xtf module."""
    path = req.get("path") or req.get("file") or ""
    if not path or not os.path.isfile(path):
        raise RuntimeError(f".xtf file not found: {path}")
    ok, _ = ensure_engine(req.get("engine_path"))
    if not ok:
        raise RuntimeError("Xalme-XE engine not found for xtf rendering")
    xalme_xe = _ENGINE["module"]
    # Prefer the engine's own renderer when available
    if hasattr(xalme_xe, "render_xtf_file"):
        return {"markdown": xalme_xe.render_xtf_file(path)}
    # Fallback: local lightweight parse
    from pathlib import Path as _P
    text = _P(path).read_text(encoding="utf-8")
    # Minimal fallback: return raw markdown inside document blocks
    return {"markdown": text, "warning": "engine xtf renderer not found, returned raw"}


def _run_generate(req):
    try:
        res = handle_generate(req)
        _emit({"type": "done", "ok": True, **res})
    except Exception as e:
        _emit({"type": "error", "request": "generate", "message": str(e)})


# ---------------------------------------------------------------------------
# Main loop
# ---------------------------------------------------------------------------

def _err_msg(e: Exception) -> str:
    """Human-readable message; never blank (AssertionError() has str=='')."""
    msg = str(e).strip()
    if not msg:
        tb = traceback.extract_tb(e.__traceback__)
        where = f" ({tb[-1].filename}:{tb[-1].lineno})" if tb else ""
        return f"{type(e).__name__} with no detail{where}"
    return msg


def main():
    _emit(hello_info())

    for raw in iter(sys.stdin.readline, ""):
        line = raw.strip()
        if not line:
            continue

        try:
            req = json.loads(line)
        except json.JSONDecodeError as e:
            _emit({"type": "error", "request": "?", "message": f"bad json: {e}"})
            continue

        rtype = req.get("type")

        if rtype == "shutdown":
            _emit({"type": "bye", "ok": True})
            return
        elif rtype == "cancel":
            _CANCEL_EVENT.set()
        elif rtype == "hello":
            _emit(hello_info())
        elif rtype == "xem":
            try:
                res = handle_xem()
                _emit({"type": "xem", "ok": True, **res})
            except Exception as e:
                _emit({"type": "error", "request": "xem", "message": str(e)})
        elif rtype == "render_xtf":
            try:
                res = handle_render_xtf(req)
                _emit({"type": "render_xtf", "ok": True, **res})
            except Exception as e:
                _emit({"type": "error", "request": "render_xtf", "message": _err_msg(e)})
        elif rtype == "load":
            try:
                res = handle_load(req)
                _emit({"type": "loaded", "ok": True, **res})
            except Exception as e:
                _emit({"type": "error", "request": "load",
                       "message": _err_msg(e)})
        elif rtype == "generate":
            # Background thread so 'cancel' requests keep being processed.
            threading.Thread(target=_run_generate, args=(req,), daemon=True).start()
        else:
            _emit({"type": "error", "request": str(rtype), "message": "unknown request type"})


if __name__ == "__main__":
    main()
