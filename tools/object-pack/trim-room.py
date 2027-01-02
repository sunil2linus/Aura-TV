#!/usr/bin/env python3
"""Keeps one head position of a measured room (a MultiSpeakerBRIR SOFA file), for devices without head tracking.

trim-room.py <room.sofa> <small.sofa>

The BBC R&D room is 262 MB for 180 head positions, and its reader needs about 1.1 GB. Without head tracking the
renderer uses the position nearest to straight ahead and nothing else: that one alone is a few MB. The responses
themselves are kept bit for bit. Needs h5py. CI runs it: .github/workflows/build-android-room.yml
"""
import math
import sys

import h5py
import numpy as np

# Dimensions and variables that never run over the measurements (M), even when their length happens to be M
FIXED = {"C", "E", "I", "N", "R", "S", "Data.SamplingRate", "RoomCorners", "RoomCornerA", "RoomCornerB"}
SCALE_ATTRS = {"DIMENSION_LIST", "REFERENCE_LIST", "CLASS", "NAME", "_Netcdf4Dimid", "_Netcdf4Coordinates",
               "_NCProperties", "_nc3_strict"}


def text(value):
    return value.decode() if isinstance(value, bytes) else str(value)


def straight_ahead(views, kind):
    """The row of ListenerView nearest to +x, the front in SOFA."""
    if kind == "spherical":
        az, el = np.radians(views[:, 0]), np.radians(views[:, 1])
        views = np.stack([np.cos(el) * np.cos(az), np.cos(el) * np.sin(az), np.sin(el)], axis=1)
    return int(np.argmax(views[:, 0] / np.linalg.norm(views, axis=1)))


def trim(source, target):
    # The renderer's own HDF5 reader takes this layout (as netCDF4 writes) and not h5py's default
    with h5py.File(source, "r") as a, h5py.File(target, "w", track_order=True, libver=("v108", "v108")) as b:
        if text(a.attrs["SOFAConventions"]) != "MultiSpeakerBRIR":
            sys.exit("not a MultiSpeakerBRIR file")
        measurements = a["Data.IR"].shape[0]
        view = a["ListenerView"]
        row = straight_ahead(view[()].reshape(-1, 3), text(view.attrs.get("Type", "cartesian")).lower())

        def copy_attrs(x, y):
            for name, value in x.attrs.items():
                if name not in SCALE_ATTRS:
                    y.attrs.create(name, value, dtype=x.attrs.get_id(name).dtype)

        copy_attrs(a, b)
        b.attrs["Comment"] = np.bytes_(
            (text(a.attrs.get("Comment", "")) + f" Changed for Aura TV: only head position {row + 1} of {measurements} "
             "(straight ahead) is kept; its responses are unchanged.").strip())
        scales = []
        for name, x in a.items():
            if not isinstance(x, h5py.Dataset):
                sys.exit("unexpected group " + name)
            if name == "M":
                data = np.zeros(1, x.dtype)
            elif name not in FIXED and not name.startswith(("Emitter", "Receiver")) and x.ndim \
                    and x.shape[0] == measurements:
                data = x[row:row + 1]
            else:
                data = x[()]
            packed = {} if data.ndim == 0 or data.size < 64 or data.dtype.kind not in "fiu" else \
                {"compression": "gzip", "compression_opts": 9, "shuffle": True,
                 "chunks": data.shape[:-1] + data.shape[-1:] if name != "Data.IR" else (1, 1, 1, data.shape[-1])}
            y = b.create_dataset(name, data=data, dtype=x.dtype, track_times=False, **packed)
            copy_attrs(x, y)
            if x.is_scale:
                scales.append(name)
        for name in scales:
            b[name].make_scale(name)
        for name, x in a.items():
            if name in scales:
                continue
            for i, dim in enumerate(x.dims):
                for scale in dim.values():
                    b[name].dims[i].attach_scale(b[scale.name.strip("/")])
        assert np.array_equal(a["Data.IR"][row], b["Data.IR"][0])
        angle = view[row]
        print(f"kept head position {row + 1} of {measurements}, view {angle.ravel()}, IR {b['Data.IR'].shape} {b['Data.IR'].dtype}")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    trim(*sys.argv[1:])
