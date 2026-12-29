"""Synthesises the eight Space.desk sound sets into ../sounds/<set>/<event>.wav (numpy only).
The sets "ubuntu" and "ocean" are not made here: see THIRD-PARTY-LICENSES.txt."""
import os, sys, wave
import numpy as np

R = 44100
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), '..', 'sounds')
rng = np.random.default_rng(7)
hz = lambda n: 440 * 2 ** ((n - 69) / 12)
T = lambda d: np.arange(int(R * d)) / R

def fade(x, a=.003, r=.02):
    n, m = int(R * a), int(R * r)
    x = x.copy(); x[:n] *= np.linspace(0, 1, n); x[-m:] *= np.linspace(1, 0, m); return x

def low(x, cut):                      # two one-pole filters by FFT: gentle, no phase shift
    f = np.fft.rfftfreq(len(x), 1 / R)
    return np.fft.irfft(np.fft.rfft(x) / (1 + (f / cut) ** 2), len(x))

def room(x, size=.25, wet=.2, bright=5000):
    n = int(R * size); ir = rng.standard_normal(n) * np.exp(-6 * np.arange(n) / n); ir = low(ir, bright); ir /= np.sqrt((ir ** 2).sum())
    m = len(x) + n; y = np.fft.irfft(np.fft.rfft(x, m) * np.fft.rfft(ir, m), m)
    y[:len(x)] += x / max(wet, 1e-3) * 1.0
    return y * wet

# ---------- instruments: note (MIDI), length ----------
def glass(n, d=.9):
    t = T(d); f = hz(n)
    return sum(a * np.sin(2 * np.pi * f * k * t) * np.exp(-t * q) for k, a, q in ((1, 1, 7), (2.76, .45, 12), (5.4, .22, 22), (8.93, .1, 38)))
def drop(n, d=.28):
    t = T(d); f = hz(n) * (1 + .9 * (1 - np.exp(-t * 26)))
    return np.sin(2 * np.pi * np.cumsum(f) / R) * np.exp(-t * 17)
def wood(n, d=.55):
    t = T(d); f = hz(n); knock = low(rng.standard_normal(len(t)), 2500) * np.exp(-t * 260) * .5
    return np.sin(2 * np.pi * f * t) * np.exp(-t * 10) + .32 * np.sin(2 * np.pi * f * 3.93 * t) * np.exp(-t * 34) + knock
def pixel(n, d=.11):
    t = T(d); return low(np.sign(np.sin(2 * np.pi * hz(n) * t) - .5) * np.exp(-t * 9), 7000) * .6
def neon(n, d=.6):
    t = T(d); f = hz(n); saw = sum(((t * f * k) % 1) * 2 - 1 for k in (1, 1.006, .994, .5))
    return low(saw, 1700) * (1 - np.exp(-t * 90)) * np.exp(-t * 6.5)
def tick(n, d=.13):
    t = T(d); return np.sin(2 * np.pi * hz(n) * t) * np.exp(-t * 42) + low(rng.standard_normal(len(t)), 4000) * np.exp(-t * 500) * .3
def space(n, d=1.1):
    t = T(d); f = hz(n); env = (1 - np.exp(-t * 28)) * np.exp(-t * 4.2)
    return sum(np.sin(2 * np.pi * f * k * t + 2.2 * np.sin(2 * np.pi * f * 2 * t) * np.exp(-t * 5)) for k in (1, 1.004, .5)) * env
def string(n, d=.95):
    p = max(2, int(R / hz(n))); buf = low(rng.uniform(-1, 1, p), 6000); out = np.empty(int(R * d))
    for i in range(0, len(out), p):   # Karplus-Strong, one period at a time
        k = min(p, len(out) - i); out[i:i + k] = buf[:k]; buf = .497 * (buf + np.roll(buf, 1))
    return out

# instrument, base note, spacing between notes, room size, wet
SETS = {
    'glass':   (glass, 84, .085, .35, .22), 'drops': (drop, 74, .095, .30, .25), 'wood':  (wood, 67, .090, .18, .16), 'pixel':   (pixel, 72, .070, .05, .03),
    'neon':    (neon, 60, .100, .40, .25),  'quiet': (tick, 79, .075, .10, .10), 'space': (space, 64, .130, .70, .35), 'strings': (string, 62, .095, .30, .20),
}
# melodies: semitones from the base note; rising = something came, falling = something left, low = trouble
TUNES = {
    'notify': (0, 7), 'message': (4, 7), 'mail': (0, 4, 7), 'info': (7,), 'question': (0, 5), 'warning': (3, 3), 'error': (-5, -11),
    'connect': (-5, 0, 7), 'disconnect': (7, 0, -5), 'battery': (3, 0, -4), 'trash': (12, 9, 5, 0, -5),
}
OWN = {   # a few own turns, so the sets differ in melody and not only in timbre
    'glass': {'notify': (0,), 'message': (0, 12)}, 'drops': {'notify': (0, 3), 'mail': (0, 5, 3)}, 'wood': {'notify': (0, 5), 'message': (7, 12)},
    'pixel': {'notify': (0, 12), 'mail': (0, 4, 7, 12), 'error': (-5, -6, -11)}, 'neon': {'notify': (0, 7, 12)}, 'quiet': {'notify': (0,), 'message': (0, 0), 'mail': (0, 5)},
    'space': {'notify': (0, 7), 'message': (12,)}, 'strings': {'notify': (0, 7), 'mail': (0, 7, 12), 'message': (5, 12)},
}

LEVEL = {'quiet': .09, 'pixel': .12}

def save(path, x, level=.17):
    x = fade(x); loud = np.sqrt(np.convolve(x ** 2, np.ones(2205) / 2205, 'same').max())
    x = x * min(level / loud, .8 / np.abs(x).max())       # equal loudness, no clipping
    live = np.nonzero(np.abs(x) > .0015)[0]; x = fade(x[:live[-1] + 1], .001, .03)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with wave.open(path, 'wb') as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(R); w.writeframes((x * 32767).astype('<i2').tobytes())

for name, (play, base, gap, size, wet) in SETS.items():
    for event, tune in {**TUNES, **OWN[name]}.items():
        step = gap * (.55 if event == 'trash' else 1.5 if event in ('warning', 'battery') else 1)
        notes = [play(base + n) for n in tune]
        x = np.zeros(int(R * step * (len(notes) - 1)) + max(map(len, notes)) + 1)
        for i, note in enumerate(notes):
            at = int(R * step * i); x[at:at + len(note)] += note * (1 if i == len(notes) - 1 else .85)
        save(os.path.join(OUT, name, event + '.wav'), room(x, size, wet), LEVEL.get(name, .17))
