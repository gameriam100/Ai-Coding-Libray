"""Renders the score (4 bars) as seamless layers at three tempos. Edit the notes, run again."""
import os, wave
import numpy as np

SR = 48000
PACES = {'calm': 80, 'flow': 96, 'drive': 112}
CHORDS = [[53, 57, 60, 64], [52, 55, 59, 62], [50, 53, 57, 60], [55, 59, 62, 64]]
ROOTS = [41, 40, 38, 43]
MELODY_A = [(0, 76, 1.5), (2, 72, 1), (4, 74, 1.5), (6, 71, 1), (8, 72, 1), (9.5, 74, .5), (10, 76, 1.5), (12, 79, 2), (14.5, 74, 1)]
MELODY_B = [(.5, 81, .5), (1, 79, 1), (2.5, 76, 1), (4.5, 79, 1), (6, 74, 1.5), (8, 77, 1), (9, 76, .5), (10, 72, 1.5), (12, 74, .5), (13, 79, 1), (14, 83, 1.5)]

def set_tempo(bpm):
    global BEAT, N, rng
    BEAT = 60 / bpm
    N = SR * 960 // bpm
    rng = np.random.default_rng(7)

def hz(m): return 440 * 2 ** ((m - 69) / 12)

def put(buf, beat, sig, gain=1.0, pan=0.0):
    i = (int(beat * BEAT * SR) + np.arange(len(sig))) % N
    np.add.at(buf[:, 0], i, sig * gain * np.sqrt((1 - pan) / 2))
    np.add.at(buf[:, 1], i, sig * gain * np.sqrt((1 + pan) / 2))

def env(t, attack, release):
    return np.minimum(1, t / attack) * np.minimum(1, (t[-1] - t) / release)

def t_of(sec): return np.arange(int(sec * SR)) / SR

def pad(m):
    t = t_of(BEAT * 4 + .7)
    s = sum(np.sin(2 * np.pi * hz(m) * d * t) + .25 * np.sin(4 * np.pi * hz(m) * d * t) for d in (.997, 1, 1.003))
    return s * env(t, .5, .7)

def keys(m):
    t = t_of(1.2)
    mod = np.sin(2 * np.pi * hz(m) * t) * 1.6 * np.exp(-t * 6)
    return np.sin(2 * np.pi * hz(m) * t + mod) * np.exp(-t * 3.5) * env(t, .004, .1)

def bell(m, beats):
    t = t_of(beats * BEAT + .5)
    mod = np.sin(2 * np.pi * hz(m) * 3 * t) * .7 * np.exp(-t * 5)
    return np.sin(2 * np.pi * hz(m) * t + mod) * np.exp(-t * 2) * env(t, .008, .2)

def bass(m, beats):
    t = t_of(beats * BEAT)
    p = 2 * np.pi * hz(m) * t
    return np.tanh(1.5 * (np.sin(p) + .3 * np.sin(2 * p))) * np.exp(-t * 1.6) * env(t, .008, .05)

def kick():
    t = t_of(.3)
    return np.sin(2 * np.pi * np.cumsum(48 + 90 * np.exp(-t * 30)) / SR) * np.exp(-t * 14) * env(t, .002, .03)

def noise(sec, decay):
    t = t_of(sec)
    return np.diff(rng.uniform(-1, 1, len(t) + 1)) * np.exp(-t * decay) * env(t, .002, .01)

def space(x, wet):
    t = t_of(1.6)
    out = x.copy()
    for c in range(2):
        ir = rng.standard_normal(len(t)) * np.exp(-t * 4)
        ir = np.convolve(ir, np.ones(8) / 8, 'same')
        ir /= np.sqrt((ir ** 2).sum())
        out[:, c] += wet * np.fft.irfft(np.fft.rfft(x[:, c]) * np.fft.rfft(ir, N), N)
    return out + .22 * np.roll(out[:, ::-1], int(BEAT * .75 * SR), 0)

def render():
    s = {n: np.zeros((N, 2)) for n in ('pad', 'keys', 'bass', 'melody_a', 'melody_b', 'drums')}
    for bar, (chord, root) in enumerate(zip(CHORDS, ROOTS)):
        b = bar * 4
        for j, m in enumerate(chord):
            put(s['pad'], b, pad(m), .045, (j - 1.5) * .4)
        for k, j in enumerate((0, 2, 1, 3, 2, 3, 1, 2)):
            swing = .08 if k % 2 else 0
            put(s['keys'], b + k / 2 + swing, keys(chord[j] + 12), .12 if k % 2 == 0 else .08, .5 if k % 2 else -.5)
        for off, up, length in ((0, 0, 1.4), (1.5, 0, .5), (2.5, 12, .5), (3, 7, 1)):
            put(s['bass'], b + off, bass(root + up, length), .28)
        for k in range(4):
            put(s['drums'], b + k, kick(), .4)
            put(s['drums'], b + k + .5, noise(.12, 45), .12, .3)
            if k % 2:
                put(s['drums'], b + k, noise(.22, 22), .17, -.1)
        for k in range(16):
            put(s['drums'], b + k / 4, noise(.05, 90), .035, -.4)
    for name, notes in (('melody_a', MELODY_A), ('melody_b', MELODY_B)):
        for beat, m, length in notes:
            put(s[name], beat, bell(m, length), .14, .15)
    wet = dict(pad=.5, keys=.35, bass=0, melody_a=.45, melody_b=.45, drums=.1)
    s = {n: space(v, wet[n]) if wet[n] else v for n, v in s.items()}
    peak = np.abs(s['pad'] + s['keys'] + s['bass'] + s['drums'] + s['melody_a']).max()
    return {n: v * .3 / peak for n, v in s.items()}

def save(path, x):
    with wave.open(path, 'wb') as w:
        w.setparams((2, 2, SR, 0, 'NONE', ''))
        w.writeframes((np.clip(x, -1, 1) * 32767).astype('<i2').tobytes())

if __name__ == '__main__':
    for pace, bpm in PACES.items():
        set_tempo(bpm)
        os.makedirs(f'Assets/Music/{pace}', exist_ok=True)
        for n, v in render().items():
            save(f'Assets/Music/{pace}/{n}.wav', v)
