#!/usr/bin/env python3
"""Makes audio/surround/surround-kernels.bin: what each ear hears from the directions of Aura Surround's virtual speakers.

make-surround-kernels.py <MIT_KEMAR_normal_pinna.sofa> [out.bin]      (needs numpy, h5py, scipy)

Source: HRTF measurements of a KEMAR dummy head, Bill Gardner and Keith Martin, MIT Media Lab, 1994, "provided without
any usage restrictions" (audio/surround/SURROUND-NOTICE.md). The SOFA copy of them is the one in hoene/libmysofa.

For every direction: the measured level per frequency, divided by the average of all directions (diffuse field, as
headphones are tuned), flat below 250 Hz where the measuring loudspeaker gave out, as a minimum phase filter, plus the
measured time difference between the ears. Left and right directions are mirror images.

File, little endian: "AURASUR1", int32 rates, int32 directions; directions x int32 degrees; then per rate int32 Hz,
int32 taps, and directions x 2 ears (the near one first) x taps x float32. Zero degrees has the same filter twice.
"""
import hashlib
import struct
import sys

import h5py
import numpy as np
from scipy.signal import resample_poly

SHA256 = "2768ac841213a7ae11d1ea7fd0f25a69b39216102dc5dd913ea6ba0f0dc57e28"
DIRECTIONS = [0, 30, 45, 90, 110, 150]
RATES = [(44100, 256), (48000, 256), (88200, 512), (96000, 512)]
FS, N = 44100, 8192
FREQ = np.fft.rfftfreq(N, 1 / FS)
LOW, HIGH = 250.0, 16000.0     # outside of this the measurement says nothing about the head
LEAD = 0.00025                 # silence before the first sound at the near ear: room for the filter's own onset


def smooth(power, octaves):
    """Average power over a band around every frequency."""
    total = np.concatenate([[0], np.cumsum(power)])
    half = 2 ** (octaves / 2)
    k = np.arange(len(power))
    lo = np.floor(k / half).astype(int)
    hi = np.minimum(np.ceil(k * half).astype(int), len(power) - 1) + 1
    return (total[hi] - total[lo]) / (hi - lo)


def hold_edges(mag):
    lo, hi = np.searchsorted(FREQ, [LOW, HIGH])
    mag = mag.copy()
    mag[:lo] = mag[lo]
    mag[hi:] = mag[hi]
    return mag


def minimum_phase(mag):
    cep = np.fft.irfft(np.log(np.maximum(mag, 1e-4)), N)
    fold = np.zeros(N)
    fold[0], fold[N // 2], fold[1:N // 2] = cep[0], cep[N // 2], 2 * cep[1:N // 2]
    return np.exp(np.fft.rfft(fold))


def onset(h):
    up = resample_poly(h, 16, 1)
    return np.argmax(np.abs(up) > 0.15 * np.abs(up).max()) / (16 * FS)


def main():
    raw = open(sys.argv[1], "rb").read()
    if hashlib.sha256(raw).hexdigest() != SHA256:
        sys.exit("not the expected SOFA file")
    with h5py.File(sys.argv[1]) as f:
        pos, ir = f["SourcePosition"][()], f["Data.IR"][()]
    spectra = np.abs(np.fft.rfft(ir, N, axis=2))
    # Every direction counts for the part of the sphere it stands for
    ring = {e: (abs(pos[:, 1] - e) < 1).sum() for e in set(pos[:, 1])}
    weight = np.array([np.cos(np.radians(e)) / ring[e] if e < 89 else 0.005 for e in pos[:, 1]])
    diffuse = np.sqrt(smooth((spectra ** 2 * weight[:, None, None]).sum((0, 1)) / (2 * weight.sum()), 1 / 3))

    def at(az):                 # SOFA counts anticlockwise: az is on the left, so ear 0 is the near one
        i = np.argmin(abs(pos[:, 0] - az) + 1000 * abs(pos[:, 1]))
        j = np.argmin(abs(pos[:, 0] - (360 - az) % 360) + 1000 * abs(pos[:, 1]))
        near = np.sqrt((spectra[i, 0] ** 2 + spectra[j, 1] ** 2) / 2)
        far = np.sqrt((spectra[i, 1] ** 2 + spectra[j, 0] ** 2) / 2)
        itd = (onset(ir[i, 1]) - onset(ir[i, 0]) + onset(ir[j, 0]) - onset(ir[j, 1])) / 2
        return near, far, max(0.0, itd)

    ears = []
    for az in DIRECTIONS:
        near, far, itd = at(az)
        if az == 0:
            near = far = np.sqrt((near ** 2 + far ** 2) / 2)
            itd = 0.0
        for mag, late in ((near, 0.0), (far, itd)):
            # 1/6 octave keeps what the ear uses for direction and lets 5 ms hold it
            mag = hold_edges(np.sqrt(smooth((mag / diffuse) ** 2, 1 / 6)))
            # A deep notch belongs to this one pair of ears (KEMAR's at 8 kHz takes the edge off voices) and is cut short
            mag = np.maximum(mag, 10 ** ((-9 if late == 0 else -24) / 20))
            ears.append((mag, LEAD + late))
        print(f"{az:4d} deg  itd {itd * 1e6:4.0f} us  low {20 * np.log10(ears[-2][0][0]):+.1f} / {20 * np.log10(ears[-1][0][0]):+.1f} dB")
    # Low tones reach both ears alike from any loudspeaker: one level for all, so bass keeps its balance
    low = np.sqrt(np.mean([m[0] ** 2 for m, _ in ears]))

    out = bytearray(b"AURASUR1" + struct.pack("<ii", len(RATES), len(DIRECTIONS)))
    out += struct.pack(f"<{len(DIRECTIONS)}i", *DIRECTIONS)
    for rate, taps in RATES:
        out += struct.pack("<ii", rate, taps)
        for mag, late in ears:
            blend = np.clip(np.log2(np.maximum(FREQ, 1) / 200) / 1.5, 0, 1)      # 200 to 570 Hz
            mag = np.exp(blend * np.log(np.maximum(mag, 1e-4)) + (1 - blend) * np.log(low))
            # The same curve on this rate's own frequencies, flat above the measured band
            n = 16384
            f2 = np.fft.rfftfreq(n, 1 / rate)
            curve = np.interp(f2, FREQ, mag)
            cep = np.fft.irfft(np.log(curve), n)
            fold = np.zeros(n)
            fold[0], fold[n // 2], fold[1:n // 2] = cep[0], cep[n // 2], 2 * cep[1:n // 2]
            h = np.fft.irfft(np.exp(np.fft.rfft(fold)) * np.exp(-2j * np.pi * f2 * late), n)[:taps]
            fade = taps // 4
            h[-fade:] *= 0.5 + 0.5 * np.cos(np.pi * (np.arange(fade) + 1) / (fade + 1))
            out += h.astype("<f4").tobytes()
    target = sys.argv[2] if len(sys.argv) > 2 else "audio/surround/surround-kernels.bin"
    open(target, "wb").write(out)
    print(target, len(out), hashlib.sha256(out).hexdigest())


if __name__ == "__main__":
    main()
