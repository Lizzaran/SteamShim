"""Minimal dependency-free PE32/PE32+ image parser shared by export tools.

The finalize/verify tools only need the export directory and its tables. This
module keeps that parsing in one place so the Native and Overlay finalizers
cannot drift apart in section or data-directory handling.
"""

import struct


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

    def exports(self, reject_forwarders=False):
        rva, size = self.directory(0)
        if rva == 0:
            return {}
        o = self.off(rva)
        base, _nfunc, names, eat, npt, ordt = struct.unpack_from(
            "<IIIIII", self.data, o + 16
        )
        result = {}
        for i in range(names):
            nrva = u32(self.data, self.off(npt) + i * 4)
            no = self.off(nrva)
            end = self.data.index(0, no)
            name = bytes(self.data[no:end]).decode("ascii")
            ordinal = u16(self.data, self.off(ordt) + i * 2)
            address = u32(self.data, self.off(eat) + ordinal * 4)
            if reject_forwarders:
                assert not rva <= address < rva + size, (
                    "Input must be NativeAOT, without PE forward strings"
                )
            result[name] = (base + ordinal, address)
        return result

    def export_ordinals(self):
        """Ordinal -> RVA for every non-empty EAT slot (names optional)."""
        rva, _size = self.directory(0)
        if rva == 0:
            return {}
        o = self.off(rva)
        base, nfunc, _names, eat, _npt, _ordt = struct.unpack_from(
            "<IIIIII", self.data, o + 16
        )
        eat_off = self.off(eat)
        result = {}
        for index in range(nfunc):
            address = u32(self.data, eat_off + index * 4)
            if address != 0:
                result[base + index] = address
        return result
