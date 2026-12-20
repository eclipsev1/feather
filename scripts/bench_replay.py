"""
Repeatable local replay benchmark over %LOCALAPPDATA%/Lightning/lightning.log.
Reports real latency distributions (Whisper, Parakeet fast-path hit rate, Codex warm vs cold,
SmartGrid moves/s, speaker rejections) so every change proves an actual gain.
"""
import collections, os, re

LOG_PATH = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Lightning", "lightning.log")

def stats(name, arr):
    if not arr:
        print(f"{name:28s}: n=0")
        return
    s = sorted(arr)
    p50 = s[len(s) // 2]
    p95 = s[min(len(s) - 1, int(len(s) * 0.95))]
    print(f"{name:28s}: n={len(s):3d} min={s[0]:6.1f} p50={p50:6.1f} p95={p95:6.1f} max={s[-1]:6.1f}")

def main():
    if not os.path.exists(LOG_PATH):
        print(f"missing {LOG_PATH}")
        return
    lines = open(LOG_PATH, encoding="utf-8", errors="ignore").read().splitlines()
    whisper_ms, codex_ttft, codex_tot, codex_cold, codex_warm = [], [], [], [], []
    sg_mps, sg_moves = [], []
    parakeet_fast = 0
    punct_leaks = 0
    speaker_rej = 0

    for line in lines:
        if "Parakeet fast (0 ms):" in line:
            parakeet_fast += 1
        elif "SpeakerGate rejected" in line:
            speaker_rej += 1
        m = re.search(r"Whisper Local \((\d+) ms\): '([^']*)' \| parakeet='([^']*)' rms=([\d.]+) -> '([^']*)'", line)
        if m:
            whisper_ms.append(float(m.group(1)))
            fused = m.group(5)
            if fused and not any(c.isalnum() for c in fused):
                punct_leaks += 1
        m = re.search(r"codex planner \([^,]+, (?:effort=[^,]+, )?ttft=(\d+|\?) total=(\d+) ms, cached=(\d+)/(\d+)", line)
        if m:
            tot = float(m.group(2))
            codex_tot.append(tot)
            if m.group(1).isdigit(): codex_ttft.append(float(m.group(1)))
            (codex_cold if int(m.group(3)) == 0 else codex_warm).append(tot)
        m = re.search(r"smart-grid burst .*?moves=(\d+) .*?ms=(\d+) \(([\d.]+) moves/s\)", line)
        if m:
            sg_moves.append(float(m.group(1)))
            sg_mps.append(float(m.group(3)))

    print(f"=== Feather Replay Metrics ({len(lines)} lines) ===")
    stats("Whisper Local (ms)", whisper_ms)
    print(f"{'Parakeet fast hits (0 ms)':28s}: {parakeet_fast}")
    print(f"{'Punct-only leaks':28s}: {punct_leaks}")
    print(f"{'SpeakerGate rejections':28s}: {speaker_rej}")
    stats("Codex TTFT (ms)", codex_ttft)
    stats("Codex total (ms)", codex_tot)
    stats("Codex COLD (ms)", codex_cold)
    stats("Codex WARM (ms)", codex_warm)
    stats("SmartGrid moves/burst", sg_moves)
    stats("SmartGrid moves/s", sg_mps)

if __name__ == "__main__":
    main()
