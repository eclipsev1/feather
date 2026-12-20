# bench/dexter/dexter_host.py
# Persistent headless Dexter-1 ONNX GPU worker over length-prefixed stdin/stdout.
# Binary frame in:  <u32 header_len><utf8 json><raw f0 bytes><raw f1 bytes>
# JSON line out:    {"ok":true,...}\n
import json
import os
import struct
import sys
import time

# Save real protocol stdout fd, redirect fd 1 -> stderr so native C++ logs never corrupt framing.
_PROTO_FD = os.dup(1)
os.dup2(2, 1)
_PROTO_OUT = os.fdopen(_PROTO_FD, "wb", buffering=0)
_PROTO_IN = sys.stdin.buffer

import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
MODEL_DIR = os.environ.get("FEATHER_DEXTER_MODEL", os.path.join(SCRIPT_DIR, "model"))
VARIANT = os.environ.get("FEATHER_DEXTER_VARIANT", "q8").strip().lower()
if VARIANT not in ("q8", "fp16"):
    VARIANT = "q8"

TEXT_SLOTS = 256
STATE_ROWS = 60
HEAD_TOKENS = 4
POSITION_SIDE = 48
MERGE = 2
VISION_HEAD_DIM = 64
PATCH = 16
FACTOR = 32
MIN_PIXELS = 65536
MAX_PIXELS = 518400
FOVEA_CROP = 224
FOVEA_RENDER = 672
VISION_START_ID = 248053
VISION_END_ID = 248054
PIXEL_MEAN_XY = np.array([650.0169387569567, 382.25309131441554], np.float32)
PIXEL_SCALE_PX = np.float32(296.3851072094528)
ACTION_OFFSET = 2
CHUNK_ROWS = 4
GESTURES = ["move", "hold", "click", "double_click", "right_click", "scroll_up", "scroll_down"]
STATUSES = ["in_progress", "complete", "impossible"]
COMPLETE_THRESHOLD = 0.9
IMPOSSIBLE_THRESHOLD = 0.9
SEG_TEXT, SEG_STATE, SEG_FOVEA, SEG_HEAD, SEG_FRAME = 0, 1, 2, 4, 5


def send_json(obj):
    data = (json.dumps(obj, separators=(",", ":")) + "\n").encode("utf-8")
    _PROTO_OUT.write(data)
    _PROTO_OUT.flush()


def read_exact(n):
    if n <= 0:
        return b""
    buf = bytearray(n)
    mv = memoryview(buf)
    got = 0
    while got < n:
        chunk = _PROTO_IN.readinto(mv[got:])
        if not chunk:
            return None
        got += chunk
    return buf


def smart_resize(h, w):
    hb = round(h / FACTOR) * FACTOR
    wb = round(w / FACTOR) * FACTOR
    if hb * wb > MAX_PIXELS:
        beta = np.sqrt((h * w) / MAX_PIXELS)
        hb = max(FACTOR, int(np.floor(h / beta / FACTOR)) * FACTOR)
        wb = max(FACTOR, int(np.floor(w / beta / FACTOR)) * FACTOR)
    elif hb * wb < MIN_PIXELS:
        beta = np.sqrt(MIN_PIXELS / (h * w))
        hb = int(np.ceil((h * beta) / FACTOR)) * FACTOR
        wb = int(np.ceil((w * beta) / FACTOR)) * FACTOR
    return hb, wb


def aa_matrix(src, dst):
    scale = src / dst
    fs = max(scale, 1.0)
    m = np.zeros((dst, src), np.float64)
    for i in range(dst):
        center = (i + 0.5) * scale
        lo = max(int(center - fs + 0.5), 0)
        hi = min(int(center + fs + 0.5), src)
        w = np.array([max(0.0, 1.0 - abs((j - center + 0.5) / fs)) for j in range(lo, hi)])
        s = w.sum()
        if s:
            m[i, lo:hi] = w / s
    return m.astype(np.float32)


def merge_order(values, gh, gw):
    grid = values.reshape(*values.shape[:-1], gh // MERGE, MERGE, gw // MERGE, MERGE)
    axes = tuple(range(values.ndim - 1))
    return grid.transpose(*axes, -4, -2, -3, -1).reshape(*values.shape[:-1], -1)


_vt_cache = {}
_aa_cache = {}
_ts_cache = {}
_rgba_buf = None
_rgba_shape = None


def vision_tables(gh, gw):
    key = (gh, gw)
    if key in _vt_cache:
        return _vt_cache[key]
    rows = np.linspace(0, POSITION_SIDE - 1, gh, dtype=np.float32)
    cols = np.linspace(0, POSITION_SIDE - 1, gw, dtype=np.float32)
    rf = rows.astype(np.int64)
    cf = cols.astype(np.int64)
    rc = np.minimum(rf + 1, POSITION_SIDE - 1)
    cc = np.minimum(cf + 1, POSITION_SIDE - 1)
    dh = rows - rf.astype(np.float32)
    dw = cols - cf.astype(np.float32)
    base, base_c = rf * POSITION_SIDE, rc * POSITION_SIDE
    index = np.stack([
        (base[:, None] + cf[None, :]).reshape(-1),
        (base[:, None] + cc[None, :]).reshape(-1),
        (base_c[:, None] + cf[None, :]).reshape(-1),
        (base_c[:, None] + cc[None, :]).reshape(-1),
    ]).astype(np.int64)
    weight = np.stack([
        ((1 - dh)[:, None] * (1 - dw)[None, :]).reshape(-1),
        ((1 - dh)[:, None] * dw[None, :]).reshape(-1),
        (dh[:, None] * (1 - dw)[None, :]).reshape(-1),
        (dh[:, None] * dw[None, :]).reshape(-1),
    ]).astype(np.float32)
    dim = VISION_HEAD_DIM // 2
    inv = (1.0 / (10000.0 ** (np.arange(0, dim, 2, dtype=np.float32) / dim))).astype(np.float32)
    table = np.outer(np.arange(max(gh, gw), dtype=np.float32), inv)
    r = np.repeat(np.arange(gh)[:, None], gw, 1)
    c = np.repeat(np.arange(gw)[None, :], gh, 0)
    coords = merge_order(np.stack([r, c]).reshape(2, -1), gh, gw).T
    emb = table[coords].reshape(len(coords), -1)
    emb = np.concatenate([emb, emb], axis=-1)
    res = dict(
        pos_index=merge_order(index, gh, gw),
        pos_weight=merge_order(weight, gh, gw),
        cos=np.cos(emb).astype(np.float32),
        sin=np.sin(emb).astype(np.float32),
    )
    _vt_cache[key] = res
    return res


def get_aa(src, dst, transpose=False):
    key = (src, dst, transpose)
    if key not in _aa_cache:
        m = aa_matrix(src, dst)
        _aa_cache[key] = np.ascontiguousarray(m.T) if transpose else m
    return _aa_cache[key]


def fovea_origin(w, h, cursor):
    scale = np.array([w, h], np.float32)
    center = np.round(np.asarray(cursor, np.float32) * scale).astype(np.int64)
    slack = np.array([w - FOVEA_CROP, h - FOVEA_CROP], np.int64)
    lo, hi = np.minimum(slack, 0), np.maximum(slack, 0)
    origin = np.clip(center - FOVEA_CROP // 2, lo, hi).astype(np.int64)
    box = (
        np.float32(origin[0] / scale[0]),
        np.float32(origin[1] / scale[1]),
        np.float32(FOVEA_CROP / scale[0]),
        np.float32(FOVEA_CROP / scale[1]),
    )
    return origin, box


def patch_under(pt, grid):
    rows, cols = grid
    cx = min(int(np.float32(np.float32(np.clip(pt[0], 0.0, 1.0)) * cols)), cols - 1)
    cy = min(int(np.float32(np.float32(np.clip(pt[1], 0.0, 1.0)) * rows)), rows - 1)
    return cy, cx


def ts_tokens(tok, sec):
    key = f"<{sec:.2f} seconds>"
    ids = _ts_cache.get(key)
    if ids is None:
        ids = tok.encode(key, add_special_tokens=False).ids
        _ts_cache[key] = ids
    return ids


def build_layout(tok, task, w, h, frame_tokens_hw, fovea_tokens_hw, fovea_box, states, times):
    prompt = f"Device: pc. Screen: {w}x{h}. Task: {task}\n"
    prompt_ids = tok.encode(prompt, add_special_tokens=False).ids
    token_ids, seg, idx, pos0, pos1, pos2, ipos, isz = [], [], [], [], [], [], [], []
    nxt = 0

    def push(s, i, t, hh, ww, ip=(0.0, 0.0), iz=(0.0, 0.0)):
        seg.append(s)
        idx.append(i)
        pos0.append(t)
        pos1.append(hh)
        pos2.append(ww)
        ipos.append(ip)
        isz.append(iz)

    def add_text(ids):
        nonlocal nxt
        base = len(token_ids)
        for k in range(len(ids)):
            push(SEG_TEXT, base + k, nxt + k, nxt + k, nxt + k)
        token_ids.extend(ids)
        nxt += len(ids)

    def add_image(s, grid, box, inside):
        nonlocal nxt
        gh, gw = grid
        start = nxt
        sx = np.float32(box[2] / gw)
        sy = np.float32(box[3] / gh)
        k = 0
        for r in range(gh):
            for c in range(gw):
                cx = np.float32(box[0] + np.float32((c + 0.5) * sx))
                cy = np.float32(box[1] + np.float32((r + 0.5) * sy))
                if inside is None:
                    t, hh, ww = start, start + r, start + c
                else:
                    pr, pc = patch_under((cx, cy), inside[1])
                    t, hh, ww = inside[0], inside[0] + pr, inside[0] + pc
                push(s, k, t, hh, ww, (float(cx), float(cy)), (float(sx), float(sy)))
                k += 1
        nxt += max(gh, gw)
        return (start, grid)

    add_text(prompt_ids)
    add_text([VISION_START_ID])
    span = add_image(SEG_FRAME, frame_tokens_hw, (0.0, 0.0, 1.0, 1.0), None)
    add_text([VISION_END_ID])
    add_text([VISION_START_ID])
    add_image(SEG_FOVEA, fovea_tokens_hw, fovea_box, span)
    add_text([VISION_END_ID])

    ts = np.asarray(times, np.float32)
    dt = ts - ts[-1]
    rebased = dt - dt[0]
    n = len(states)
    for row in range(n):
        before = n - 1 - row
        if before and (before - ACTION_OFFSET) % CHUNK_ROWS == 0:
            add_text(ts_tokens(tok, float(rebased[row])))
        pr, pc = patch_under((float(states[row, 0]), float(states[row, 1])), span[1])
        push(SEG_STATE, row, span[0], span[0] + pr, span[0] + pc)

    for k in range(HEAD_TOKENS):
        push(SEG_HEAD, k, nxt + k, nxt + k, nxt + k)
    nxt += HEAD_TOKENS

    return dict(
        token_ids=np.asarray(token_ids, np.int64),
        seg=np.asarray(seg, np.int64),
        idx=np.asarray(idx, np.int64),
        positions=np.asarray([pos0, pos1, pos2], np.int64),
        image_positions=np.asarray(ipos, np.float32),
        image_sizes=np.asarray(isz, np.float32),
        prompt_length=len(prompt_ids),
    )


def project_states(states, w, h):
    norm = (states.astype(np.float32) - 0.5) / 0.5
    out = np.empty_like(norm)
    out[:, 0] = (((norm[:, 0] + 1.0) * 0.5) * w - PIXEL_MEAN_XY[0]) / PIXEL_SCALE_PX
    out[:, 1] = (((norm[:, 1] + 1.0) * 0.5) * h - PIXEL_MEAN_XY[1]) / PIXEL_SCALE_PX
    out[:, 2:] = norm[:, 2:]
    return out


def fill_rgba_from_bgra(buf0, buf1, w, h):
    global _rgba_buf, _rgba_shape
    shape = (2, h, w, 4)
    if _rgba_shape != shape:
        _rgba_buf = np.full(shape, 255, np.uint8)
        _rgba_shape = shape
    for i, raw in enumerate((buf0, buf1)):
        bgra = np.frombuffer(raw, dtype=np.uint8).reshape((h, w, 4))
        _rgba_buf[i, ..., 0] = bgra[..., 2]
        _rgba_buf[i, ..., 1] = bgra[..., 1]
        _rgba_buf[i, ..., 2] = bgra[..., 0]
        _rgba_buf[i, ..., 3] = 255
    return _rgba_buf


def softmax(x):
    e = np.exp(x - x.max())
    return e / e.sum()


def decide(pointer, status_logits, gesture_logits, states):
    held = states[-1, 2] > 0.5
    logits = gesture_logits.astype(np.float64).copy()
    if held:
        logits[[4, 5, 6]] = -np.inf
    g = int(np.argmax(logits))
    sp = softmax(status_logits.astype(np.float64))
    x = float(np.clip(pointer[0], 0.0, 1.0))
    y = float(np.clip(pointer[1], 0.0, 1.0))
    left_free = g in (4, 5, 6)
    rows = []
    for r in range(CHUNK_ROWS):
        first = r == 0
        left = (g == 1 or (first and (g != 0 or held)) or (g == 3 and r == 2)) and not left_free
        right = g == 4 and first
        scroll = 1 if (first and g == 5) else (-1 if (first and g == 6) else 0)
        rows.append([x, y, 1 if left else 0, 1 if right else 0, scroll])
    verdict = None
    if sp[1] >= COMPLETE_THRESHOLD and (sp[2] < IMPOSSIBLE_THRESHOLD or sp[1] >= sp[2]):
        verdict = "complete"
    elif sp[2] >= IMPOSSIBLE_THRESHOLD:
        verdict = "impossible"
    return dict(
        x=x,
        y=y,
        gesture=GESTURES[g],
        gesture_id=g,
        status=STATUSES[int(np.argmax(sp))],
        status_p=float(sp.max()),
        verdict=verdict,
        rows=rows,
    )


class Worker:
    def __init__(self):
        self.tok = None
        self.embed = None
        self.vision = None
        self.step = None
        self.v_names = None
        self.load_ms = 0.0

    def ensure_loaded(self):
        if self.step is not None:
            return
        t0 = time.perf_counter()
        if hasattr(ort, "preload_dlls"):
            ort.preload_dlls(directory="")
        self.tok = Tokenizer.from_file(os.path.join(MODEL_DIR, "processor", "tokenizer.json")).compile()
        self.embed = np.memmap(
            os.path.join(MODEL_DIR, "onnx", "embed_tokens_fp16.bin"),
            dtype="<f2", mode="r", shape=(248320, 1024),
        )
        so = ort.SessionOptions()
        so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        so.log_severity_level = 3
        providers = ["CUDAExecutionProvider", "CPUExecutionProvider"]
        self.vision = ort.InferenceSession(os.path.join(MODEL_DIR, "onnx", "vision_fp16.onnx"), so, providers=providers)
        self.step = ort.InferenceSession(os.path.join(MODEL_DIR, "onnx", f"step_{VARIANT}.onnx"), so, providers=providers)
        self.v_names = [i.name for i in self.vision.get_inputs()]
        self.load_ms = (time.perf_counter() - t0) * 1000.0

    def run_step(self, req, f0, f1):
        self.ensure_loaded()
        t0 = time.perf_counter()
        w = int(req["w"])
        h = int(req["h"])
        task = str(req["task"])
        states = np.asarray(req["states"], dtype=np.float32)
        times = np.asarray(req["times"], dtype=np.float64)
        if states.shape != (STATE_ROWS, 5):
            raise ValueError(f"bad states shape {states.shape}")
        if times.shape != (STATE_ROWS,):
            raise ValueError(f"bad times shape {times.shape}")

        rh, rw = smart_resize(h, w)
        rgba = fill_rgba_from_bgra(f0, f1, w, h)
        origin, box = fovea_origin(w, h, states[-1, :2])
        vf = dict(
            frames=rgba,
            resize_w=get_aa(w, rw, True),
            resize_h=get_aa(h, rh, False),
            fovea_origin=origin,
            fovea_resize_w=get_aa(FOVEA_CROP, FOVEA_RENDER, True),
            fovea_resize_h=get_aa(FOVEA_CROP, FOVEA_RENDER, False),
        )
        for name, (gh, gw) in (("frame", (rh // PATCH, rw // PATCH)), ("fovea", (FOVEA_RENDER // PATCH, FOVEA_RENDER // PATCH))):
            for k, v in vision_tables(gh, gw).items():
                vf[f"{name}_{k}"] = v
        frame_tokens, fovea_tokens = self.vision.run(["frame_tokens", "fovea_tokens"], {n: vf[n] for n in self.v_names})

        layout = build_layout(self.tok, task, w, h, (rh // FACTOR, rw // FACTOR), (FOVEA_RENDER // FACTOR, FOVEA_RENDER // FACTOR), box, states, times)
        seg, idx = layout["seg"], layout["idx"]
        real = len(seg)
        fovea_n = fovea_tokens.shape[1]
        frame_n = frame_tokens.shape[1]
        starts = {
            SEG_TEXT: 0,
            SEG_STATE: TEXT_SLOTS,
            SEG_FOVEA: TEXT_SLOTS + STATE_ROWS,
            SEG_HEAD: TEXT_SLOTS + STATE_ROWS + fovea_n,
            SEG_FRAME: TEXT_SLOTS + STATE_ROWS + fovea_n + HEAD_TOKENS,
        }
        gather = (np.array([starts[int(s)] for s in seg], dtype=np.int64) + idx)[None]
        text = np.zeros((1, TEXT_SLOTS, 1024), np.float32)
        ids = layout["token_ids"]
        if len(ids) > TEXT_SLOTS:
            ids = ids[:TEXT_SLOTS]
        text[0, : len(ids)] = self.embed[ids].astype(np.float32)
        prompt = np.zeros((1, real), bool)
        prompt[0, : min(layout["prompt_length"], real)] = True
        sf = dict(
            text_embeds=text,
            projection=project_states(states, w, h)[None].astype(np.float32),
            fovea_tokens=fovea_tokens.astype(np.float32),
            frame_tokens=frame_tokens.astype(np.float32),
            gather_index=gather,
            position_ids=layout["positions"][:, None, :],
            image_positions=layout["image_positions"][None],
            image_sizes=layout["image_sizes"][None],
            crop_mask=(seg == SEG_FOVEA)[None],
            prompt_mask=prompt,
            valid_length=np.array(real, np.int64),
        )
        xy, status, gesture, _ = self.step.run(None, sf)
        out = decide(xy[0], status[0], gesture[0], states)
        out["ok"] = True
        out["px"] = round(out["x"] * w, 1)
        out["py"] = round(out["y"] * h, 1)
        out["ms"] = round((time.perf_counter() - t0) * 1000.0, 1)
        return out


def main():
    worker = Worker()
    while True:
        hdr_len_raw = read_exact(4)
        if hdr_len_raw is None:
            break
        hdr_len = struct.unpack("<I", hdr_len_raw)[0]
        if hdr_len == 0 or hdr_len > 1_000_000:
            send_json({"ok": False, "error": f"bad header len {hdr_len}"})
            break
        hdr_raw = read_exact(hdr_len)
        if hdr_raw is None:
            break
        try:
            req = json.loads(hdr_raw.decode("utf-8"))
            cmd = req.get("cmd", "")
            f0_len = int(req.get("f0", 0))
            f1_len = int(req.get("f1", 0))
            f0 = read_exact(f0_len) if f0_len > 0 else b""
            f1 = read_exact(f1_len) if f1_len > 0 else b""
            if (f0_len > 0 and f0 is None) or (f1_len > 0 and f1 is None):
                break
            if cmd == "quit":
                send_json({"ok": True})
                break
            if cmd == "ping":
                worker.ensure_loaded()
                send_json({
                    "ok": True,
                    "variant": VARIANT,
                    "load_ms": round(worker.load_ms, 1),
                    "providers": worker.step.get_providers(),
                })
            elif cmd == "step":
                send_json(worker.run_step(req, f0, f1))
            else:
                send_json({"ok": False, "error": f"unknown cmd {cmd}"})
        except Exception as ex:
            send_json({"ok": False, "error": f"{type(ex).__name__}: {ex}"})


if __name__ == "__main__":
    main()
