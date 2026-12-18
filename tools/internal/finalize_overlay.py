"""Hide the Overlay host-API export names and pin their ordinals.

The raw NativeAOT Overlay image exposes seven neutral ``OverlayRuntime_*``
exports. Release images keep the export address table (EAT) entries but omit
the names from the PE export name table, so consumers resolve the API by the
pinned ordinals below. ``tests/SteamShim.Overlay.Tests/verify_overlay_exports.py``
independently checks the final image.

Works for both x64 (PE32+) and x86 (PE32).
"""

import argparse
import json
import struct
from pathlib import Path


# Stable calling contract. Keep in sync with
# tests/SteamShim.Overlay.Tests/OverlayRuntimeTest.h, the Overlay C header,
# Native OverlayHost, the C header checks and verify_overlay_exports.py.
PINNED_ORDINALS = {
    "OverlayRuntime_CheckInstallation": 1,
    "OverlayRuntime_GetLastError": 2,
    "OverlayRuntime_Initialize": 3,
    "OverlayRuntime_IsEnabled": 4,
    "OverlayRuntime_SetAuthenticatedClient": 5,
    "OverlayRuntime_Shutdown": 6,
    "OverlayRuntime_StartRenderer": 7,
}


def u16(buffer, position):
    return struct.unpack_from("<H", buffer, position)[0]


def u32(buffer, position):
    return struct.unpack_from("<I", buffer, position)[0]


class PE:
    def __init__(self, data):
        self.data = data
        self.pe = u32(data, 0x3C)
        if data[self.pe : self.pe + 4] != b"PE\0\0":
            raise ValueError("Not a PE image.")
        self.coff = self.pe + 4
        self.machine = u16(data, self.coff)
        self.opt = self.pe + 24
        self.magic = u16(data, self.opt)
        if self.magic == 0x20B:
            self.bits = 64
            self.data_dir = self.opt + 112
        elif self.magic == 0x10B:
            self.bits = 32
            self.data_dir = self.opt + 96
        else:
            raise ValueError(f"Unsupported PE optional-header magic {self.magic:#x}.")
        if (self.machine == 0x8664 and self.bits != 64) or (
            self.machine == 0x14C and self.bits != 32
        ):
            raise ValueError(
                f"Machine {self.machine:#x} does not match optional-header magic {self.magic:#x}."
            )
        if self.machine not in (0x8664, 0x14C):
            raise ValueError(f"Unsupported PE machine {self.machine:#x}.")
        self.count = u16(data, self.coff + 2)
        self.sections = self.opt + u16(data, self.coff + 16)

    def off(self, rva):
        if rva < u32(self.data, self.opt + 60):
            return rva
        for i in range(self.count):
            s = self.sections + i * 40
            size, va, rawsize, raw = struct.unpack_from("<IIII", self.data, s + 8)
            if va <= rva < va + max(size, rawsize):
                return raw + rva - va
        raise ValueError(f"Unmapped RVA {rva:#x}")

    def directory(self, index):
        return struct.unpack_from("<II", self.data, self.data_dir + index * 8)

    def exports(self):
        rva, _size = self.directory(0)
        if rva == 0:
            return {}
        o = self.off(rva)
        base, nfunc, nnames, eat, npt, ordt = struct.unpack_from(
            "<IIIIII", self.data, o + 16
        )
        result = {}
        for i in range(nnames):
            nrva = u32(self.data, self.off(npt) + i * 4)
            no = self.off(nrva)
            end = self.data.index(0, no)
            name = bytes(self.data[no:end]).decode("ascii")
            ordinal = u16(self.data, self.off(ordt) + i * 2)
            address = u32(self.data, self.off(eat) + ordinal * 4)
            result[name] = (base + ordinal, address)
        return result

    def export_ordinals(self):
        rva, _size = self.directory(0)
        if rva == 0:
            return {}
        o = self.off(rva)
        base, nfunc, _nnames, eat, _npt, _ordt = struct.unpack_from(
            "<IIIIII", self.data, o + 16
        )
        eat_off = self.off(eat)
        result = {}
        for index in range(nfunc):
            address = u32(self.data, eat_off + index * 4)
            if address != 0:
                result[base + index] = address
        return result


def finalize(source, destination):
    data = bytearray(source.read_bytes())
    p = PE(data)
    exports = p.exports()
    expected = set(PINNED_ORDINALS)
    if set(exports) != expected:
        missing = sorted(expected - set(exports))
        unexpected = sorted(set(exports) - expected)
        raise ValueError(
            f"Overlay export set mismatch (missing={missing}, unexpected={unexpected})."
        )

    rva, _size = p.directory(0)
    o = p.off(rva)
    base, nfunc, _nnames, eat, _npt, _ordt = struct.unpack_from(
        "<IIIIII", data, o + 16
    )
    if base > min(PINNED_ORDINALS.values()):
        raise ValueError(f"Export base {base} is above a pinned ordinal.")
    required = max(PINNED_ORDINALS.values()) - base + 1
    if required > nfunc:
        raise ValueError(
            f"EAT has {nfunc} entries but pinned ordinals need {required}."
        )
    old_ordinals = p.export_ordinals()
    if set(old_ordinals) != set(PINNED_ORDINALS.values()):
        raise ValueError(
            f"Unexpected existing ordinal set: {sorted(old_ordinals)}."
        )

    # Reorder the EAT into the pinned ordinal slots, then drop the name tables.
    eat_off = p.off(eat)
    for index in range(nfunc):
        struct.pack_into("<I", data, eat_off + index * 4, 0)
    for name, ordinal in PINNED_ORDINALS.items():
        struct.pack_into(
            "<I", data, eat_off + (ordinal - base) * 4, exports[name][1]
        )
    struct.pack_into("<I", data, o + 20, required)
    # Drop the name pointer/ordinal tables but keep AddressOfFunctions intact.
    struct.pack_into("<I", data, o + 24, 0)
    struct.pack_into("<I", data, o + 32, 0)
    struct.pack_into("<I", data, o + 36, 0)

    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_bytes(data)

    final = PE(bytearray(data))
    final_names = final.exports()
    final_ordinals = final.export_ordinals()
    assert not final_names, f"Export names were not removed: {sorted(final_names)}"
    assert set(final_ordinals) == set(PINNED_ORDINALS.values())
    for name, ordinal in PINNED_ORDINALS.items():
        assert final_ordinals[ordinal] == exports[name][1], name
    report = {
        "bits": p.bits,
        "export_names": 0,
        "export_functions": len(final_ordinals),
        "pinned_ordinals": {
            name: ordinal for name, ordinal in sorted(
                PINNED_ORDINALS.items(), key=lambda item: item[1]
            )
        },
        "passed": True,
    }
    print(json.dumps(report, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    finalize(args.source, args.destination)


if __name__ == "__main__":
    main()
