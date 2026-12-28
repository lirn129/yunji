#!/usr/bin/env python3
"""Generate original BGM + SFX for the Yunji project video (no third-party assets).

Pure Python (stdlib only) so it runs without numpy. Outputs 48 kHz stereo WAVs
into ../audio/.
"""
from __future__ import annotations

import array
import math
import random
import wave
from pathlib import Path

SR = 48000
ROOT = Path(__file__).resolve().parent.parent
AUDIO = ROOT / "audio"
AUDIO.mkdir(parents=True, exist_ok=True)

DUR = 90.0
N = int(SR * DUR)


def midi(n: float) -> float:
    return 440.0 * (2.0 ** ((n - 69) / 12.0))


def write_wav(path: Path, left, right=None) -> None:
    """left/right are arrays of float in [-1, 1]."""
    if right is None:
        right = left
    frames = len(left)
    data = array.array("h", [0]) * (frames * 2)
    for i in range(frames):
        l = max(-1.0, min(1.0, left[i]))
        r = max(-1.0, min(1.0, right[i]))
        data[2 * i] = int(l * 32767.0)
        data[2 * i + 1] = int(r * 32767.0)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(SR)
        w.writeframes(data.tobytes())


def gen_bgm() -> None:
    L = array.array("f", [0.0]) * N
    R = array.array("f", [0.0]) * N

    bpm = 104.0
    beat = 60.0 / bpm
    bar = beat * 4.0
    nbars = int(math.ceil(DUR / bar))

    # Am7 – Fmaj7 – Cmaj7 – G6 (warm, light-tech)
    chords = [
        dict(bass=45, pad=[57, 64, 67, 72], arp=[69, 72, 76, 79, 81]),
        dict(bass=41, pad=[53, 60, 64, 69], arp=[65, 69, 72, 76, 77]),
        dict(bass=48, pad=[48, 55, 64, 71], arp=[67, 72, 76, 79, 83]),
        dict(bass=43, pad=[55, 62, 64, 71], arp=[67, 71, 74, 76, 79]),
    ]

    def add_pad(start: float, dur: float, freq: float, amp: float, pan: float, detune: float = 0.0) -> None:
        s0 = max(0, int(start * SR))
        s1 = min(N, int((start + dur) * SR))
        n = s1 - s0
        if n <= 0:
            return
        w = 2 * math.pi * freq * (1.0 + detune) / SR
        attack = min(0.55, dur * 0.25)
        release = min(0.6, dur * 0.3)
        for i in range(n):
            t = i / SR
            env = 1.0
            if t < attack:
                env = t / attack
            if t > dur - release:
                env = max(0.0, (dur - t) / release)
            trem = 0.82 + 0.18 * math.sin(2 * math.pi * 0.27 * (start + t) + freq * 0.01)
            v = amp * env * trem * (math.sin(w * i) + 0.16 * math.sin(2.0 * w * i) + 0.05 * math.sin(3.0 * w * i))
            L[s0 + i] += v * (1.0 - pan)
            R[s0 + i] += v * pan

    def add_pluck(start: float, dur: float, freq: float, amp: float, pan: float) -> None:
        s0 = max(0, int(start * SR))
        s1 = min(N, int((start + dur) * SR))
        n = s1 - s0
        if n <= 0:
            return
        w = 2 * math.pi * freq / SR
        for i in range(n):
            t = i / SR
            att = min(1.0, t / 0.006)
            env = att * math.exp(-t * 7.8)
            v = amp * env * (math.sin(w * i) + 0.28 * math.sin(2 * w * i) + 0.10 * math.sin(3 * w * i))
            L[s0 + i] += v * (1.0 - pan)
            R[s0 + i] += v * pan

    def add_bass(start: float, dur: float, freq: float, amp: float) -> None:
        s0 = max(0, int(start * SR))
        s1 = min(N, int((start + dur) * SR))
        n = s1 - s0
        if n <= 0:
            return
        w = 2 * math.pi * freq / SR
        ws = 2 * math.pi * (freq * 0.5) / SR
        for i in range(n):
            t = i / SR
            att = min(1.0, t / 0.012)
            env = att * math.exp(-t * 3.2)
            v = amp * env * (math.sin(w * i) + 0.42 * math.sin(ws * i))
            L[s0 + i] += v * 0.5
            R[s0 + i] += v * 0.5

    def add_hat(start: float, amp: float, pan: float, rng: random.Random) -> None:
        s0 = max(0, int(start * SR))
        n = int(0.045 * SR)
        if s0 + n > N:
            return
        prev = 0.0
        for i in range(n):
            t = i / SR
            x = rng.uniform(-1.0, 1.0)
            hp = x - prev  # crude high-pass
            prev = x
            v = amp * hp * math.exp(-t * 95.0)
            L[s0 + i] += v * (1.0 - pan)
            R[s0 + i] += v * pan

    rng = random.Random(20261218)
    for b in range(nbars):
        t0 = b * bar
        ch = chords[b % 4]
        intro = b < 2
        outro = b >= 37
        groove = not intro and not outro

        # pad voices (always)
        for k, note in enumerate(ch["pad"]):
            pan = 0.38 + 0.08 * k if k % 2 == 0 else 0.62 - 0.06 * k
            add_pad(t0, bar + 0.35, midi(note), 0.032 if not intro else 0.038, pan, detune=-0.0007)
            add_pad(t0 + 0.02, bar + 0.33, midi(note), 0.022, 1.0 - pan, detune=0.0009)

        if groove:
            pat = [0, 2, 1, 3, 2, 4, 3, 1] if b % 2 == 0 else [1, 3, 2, 4, 3, 2, 4, 2]
            for eighth in range(8):
                note = ch["arp"][pat[eighth] % len(ch["arp"])]
                ts = t0 + eighth * (beat / 2.0)
                if ts > DUR - 1.5:
                    continue
                pan = 0.32 if eighth % 2 == 0 else 0.68
                add_pluck(ts, 0.65, midi(note), 0.068, pan)
            # soft bass pulse on beats 1 & 3, gentle pickup on 4-and
            add_bass(t0, 0.95, midi(ch["bass"]), 0.125)
            add_bass(t0 + 2.0 * beat, 0.80, midi(ch["bass"]), 0.105)
            add_bass(t0 + 3.5 * beat, 0.36, midi(ch["bass"] + 7), 0.070)
            # airy offbeat hat
            for eighth in (1, 3, 5, 7):
                add_hat(t0 + eighth * (beat / 2.0), 0.010, 0.45 + 0.1 * rng.random(), rng)

    # global fades: in 1.2s, out 88.6–90.0
    for i in range(N):
        t = i / SR
        g = 1.0
        if t < 1.2:
            g = t / 1.2
        if t > 88.4:
            g = max(0.0, (DUR - t) / 1.6)
        L[i] *= g
        R[i] *= g

    # normalise to a gentle bed peak (~-15 dBFS)
    peak = max(max(abs(v) for v in L), max(abs(v) for v in R)) or 1.0
    scale = 0.18 / peak
    for i in range(N):
        L[i] *= scale
        R[i] *= scale
    out = AUDIO / "bgm.wav"
    write_wav(out, L, R)
    print(f"bgm: {out} peak={0.18:.3f}")


def env_exp(t: float, k: float) -> float:
    return math.exp(-k * t)


def gen_sfx() -> None:
    # ---- click: short down-chirp + tick ----
    dur = 0.14
    n = int(dur * SR)
    L = array.array("f", [0.0]) * n
    rng = random.Random(1)
    phase = 0.0
    for i in range(n):
        t = i / SR
        f = 1700.0 - (700.0 * min(1.0, t / 0.06))
        phase += 2 * math.pi * f / SR
        v = 0.34 * math.sin(phase) * env_exp(t, 38.0)
        v += 0.10 * rng.uniform(-1, 1) * env_exp(t, 180.0)
        v *= min(1.0, t / 0.002)
        L[i] = v
    write_wav(AUDIO / "sfx_click.wav", L)
    print("sfx_click.wav")

    # ---- whoosh: filtered noise swell + falling tone ----
    dur = 0.42
    n = int(dur * SR)
    L = array.array("f", [0.0]) * n
    R = array.array("f", [0.0]) * n
    rng = random.Random(2)
    lp_l = 0.0
    lp_r = 0.0
    phase = 0.0
    for i in range(n):
        t = i / SR
        p = t / dur
        win = math.sin(math.pi * p) ** 1.6
        # moving low-pass on noise for a soft airy sweep
        a = 0.04 + 0.22 * math.sin(math.pi * p)
        lp_l = lp_l + a * (rng.uniform(-1, 1) - lp_l)
        lp_r = lp_r + a * (rng.uniform(-1, 1) - lp_r)
        f = 480.0 + 900.0 * math.sin(math.pi * p)
        phase += 2 * math.pi * f / SR
        tone = 0.11 * math.sin(phase)
        L[i] = (0.34 * lp_l + tone) * win
        R[i] = (0.34 * lp_r + tone) * win
    write_wav(AUDIO / "sfx_whoosh.wav", L, R)
    print("sfx_whoosh.wav")

    # ---- ping: bright two-note chime ----
    dur = 1.0
    n = int(dur * SR)
    L = array.array("f", [0.0]) * n
    R = array.array("f", [0.0]) * n
    for i in range(n):
        t = i / SR
        att = min(1.0, t / 0.004)
        a = 0.16 * math.sin(2 * math.pi * 880 * t) * env_exp(t, 5.2)
        b = 0.09 * math.sin(2 * math.pi * 1320 * t) * env_exp(t, 6.8)
        c = 0.035 * math.sin(2 * math.pi * 1760 * t) * env_exp(t, 9.0)
        v = att * (a + b + c)
        L[i] = v * 0.95
        R[i] = v * 0.80 + 0.04 * math.sin(2 * math.pi * 2640 * t) * env_exp(t, 8.0) * att
    write_wav(AUDIO / "sfx_ping.wav", L, R)
    print("sfx_ping.wav")

    # ---- boom: low frequency drop + soft thump (used only 3x) ----
    dur = 1.1
    n = int(dur * SR)
    L = array.array("f", [0.0]) * n
    R = array.array("f", [0.0]) * n
    rng = random.Random(3)
    phase = 0.0
    sub = 0.0
    for i in range(n):
        t = i / SR
        f = 36.0 + 36.0 * math.exp(-t * 5.5)
        phase += 2 * math.pi * f / SR
        sub += 2 * math.pi * 44.0 / SR
        att = min(1.0, t / 0.012)
        env = env_exp(t, 3.8)
        body = 0.72 * math.sin(phase) + 0.18 * math.sin(sub)
        air = 0.10 * rng.uniform(-1, 1) * env_exp(t, 20.0)
        v = att * env * body + air
        L[i] = v
        R[i] = v * 0.98
    write_wav(AUDIO / "sfx_boom.wav", L, R)
    print("sfx_boom.wav")


if __name__ == "__main__":
    gen_bgm()
    gen_sfx()
