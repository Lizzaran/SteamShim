"""Add original export ordinals and ABI-transparent forwarders to the NativeAOT PE.

Forwarders preserve RCX/RDX/R8/R9, XMM0..3, and all caller stack arguments. The
resolver is ordinary C#; there are no guessed signatures for legacy exports.
Only this generated ABI glue and the original NativeAOT bootstrap run as x64 code.
"""

import argparse
import json
import struct
from pathlib import Path


# Public control exports the loader, the demo checks and the native tests call.
# Their names are product markers and are removed from the final name table
# (see HIDDEN_EXPORTS), so their ordinals become the stable calling contract.
# 8 is the historical SteamShim factory ordinal from original-exports.json;
# 50..55 are pinned here so adding or removing other NativeAOT exports ( for
# example the debugger contract export ) can never move them.
PINNED_ORDINALS = {
    "SteamShim": 8,
    "SteamShim_Attach": 50,
    "SteamShim_BootstrapWorker": 51,
    "SteamShim_Initialize": 52,
    "SteamShim_LastError": 53,
    "SteamShim_ResolveExport": 54,
    "SteamShim_WrapInterface": 55,
}

# Every export name that exposes the shim contract. The EAT entries ( and thus
# ordinal calls and the finalize-generated forwarders ) stay; only the name
# pointer table entries are dropped. Keep in sync with
# ExposureAudit.IsShimExportName, the loader/demo ordinal constants and
# tests/SteamShim.Native.Tests/verify_pe.py.
HIDDEN_EXPORTS = frozenset(PINNED_ORDINALS) | {"DotNetRuntimeContractDescriptor"}


def u16(buffer, position):
    return struct.unpack_from("<H", buffer, position)[0]


def u32(buffer, position):
    return struct.unpack_from("<I", buffer, position)[0]


def align(value, alignment):
    return (value + alignment - 1) & ~(alignment - 1)


class PE:
    def __init__(self, data):
        self.data = data
        self.pe = u32(data, 0x3C)
        self.coff = self.pe + 4
        self.opt = self.pe + 24
        assert (
            data[self.pe : self.pe + 4] == b"PE\0\0"
            and u16(data, self.coff) == 0x8664
            and u16(data, self.opt) == 0x20B
        )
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
        raise ValueError(f"Unmapped RVA {rva:x}")

    def directory(self, index):
        return struct.unpack_from("<II", self.data, self.opt + 112 + index * 8)

    def exports(self):
        rva, size = self.directory(0)
        o = self.off(rva)
        base, nfunc, names, eat, npt, ordt = struct.unpack_from("<IIIIII", self.data, o + 16)
        result = {}
        for i in range(names):
            nrva = u32(self.data, self.off(npt) + i * 4)
            no = self.off(nrva)
            end = self.data.index(0, no)
            name = bytes(self.data[no:end]).decode("ascii")
            ordinal = u16(self.data, self.off(ordt) + i * 2)
            address = u32(self.data, self.off(eat) + ordinal * 4)
            assert not rva <= address < rva + size, (
                "Input must be NativeAOT, without PE forward strings"
            )
            result[name] = (base + ordinal, address)
        return result

    def export_ordinals(self):
        """Ordinal -> RVA for every non-empty EAT slot ( names optional )."""
        rva, size = self.directory(0)
        o = self.off(rva)
        base, nfunc, names, eat, npt, ordt = struct.unpack_from("<IIIIII", self.data, o + 16)
        eat_off = self.off(eat)
        result = {}
        for index in range(nfunc):
            address = u32(self.data, eat_off + index * 4)
            if address != 0:
                result[base + index] = address
        return result


class Code:
    def __init__(self, rva):
        self.rva = rva
        self.bytes = bytearray()
        self.labels = {}
        self.fixups = []

    def put(self, hextext):
        self.bytes.extend(bytes.fromhex(hextext))

    def label(self, name):
        self.labels[name] = self.rva + len(self.bytes)

    def relative(self, prefix, target, width=4):
        self.put(prefix)
        pos = len(self.bytes)
        self.bytes.extend(bytes(width))
        self.fixups.append((pos, target, width))

    def finish(self):
        for pos, target, width in self.fixups:
            address = self.labels[target] if isinstance(target, str) else target
            displacement = address - (self.rva + pos + width)
            struct.pack_into("<i" if width == 4 else "<b", self.bytes, pos, displacement)
        return self.bytes


def forwarder(rva, name, resolver):
    c = Code(rva)
    c.put("48 81 ec 88 00 00 00")
    c.put("48 89 4c 24 20 48 89 54 24 28 4c 89 44 24 30 4c 89 4c 24 38")
    c.put("0f 11 44 24 40 0f 11 4c 24 50 0f 11 54 24 60 0f 11 5c 24 70")
    c.relative("48 8d 0d", "name")
    c.relative("e8", resolver)
    c.put("49 89 c3")
    c.put("0f 10 44 24 40 0f 10 4c 24 50 0f 10 54 24 60 0f 10 5c 24 70")
    c.put("48 8b 4c 24 20 48 8b 54 24 28 4c 8b 44 24 30 4c 8b 4c 24 38")
    c.put("48 81 c4 88 00 00 00 41 ff e3")
    end = rva + len(c.bytes)
    c.label("name")
    c.bytes.extend(name.encode("ascii") + b"\0")
    return c.finish(), end


def bootstrap(rva, original, worker):
    c = Code(rva)
    # 0x58 bytes: shadow space, CreateThread's two stack arguments, saved args
    # and result. RSP remains 16-byte aligned at all calls.
    c.put("48 83 ec 58 48 89 4c 24 30 48 89 54 24 38 4c 89 44 24 40")
    c.relative("e8", original)
    c.put("48 89 44 24 48 83 7c 24 38 01")
    c.relative("75", "end", 1)
    c.put("48 85 c0")
    c.relative("74", "end", 1)
    c.put("31 c9 31 d2")  # security attributes = NULL, stack size = 0
    c.relative("4c 8d 05", worker)  # thread start address
    c.put("4c 8b 4c 24 30")  # thread parameter = module
    c.put("48 c7 44 24 20 00 00 00 00 48 c7 44 24 28 00 00 00 00")
    c.relative("ff 15", "create_thread_iat")
    c.put("48 85 c0")
    c.relative("74", "end", 1)
    c.put("48 89 c1")
    c.relative("ff 15", "close_handle_iat")
    c.label("end")
    c.put("48 8b 44 24 48 48 83 c4 58 c3")
    return c


def finalize(source, destination, attach=True):
    data = bytearray(source.read_bytes())
    p = PE(data)
    exports = p.exports()
    originals = json.loads(
        (Path(__file__).resolve().parents[2] / "build/metadata/original-exports.json").read_text()
    )
    assert "SteamShim_ResolveExport" in exports and "SteamShim_Attach" in exports
    steam_shim_rows = [row for row in originals if row["name"] == "SteamShim"]
    assert steam_shim_rows and steam_shim_rows[0]["ordinal"] == PINNED_ORDINALS["SteamShim"]
    sec_align = u32(data, p.opt + 32)
    file_align = u32(data, p.opt + 36)
    end = max(
        u32(data, p.sections + i * 40 + 12)
        + max(u32(data, p.sections + i * 40 + 8), u32(data, p.sections + i * 40 + 16))
        for i in range(p.count)
    )
    new_rva = align(end, sec_align)
    raw = align(len(data), file_align)
    blob = bytearray()
    ranges = []

    def append(block, alignment=1):
        blob.extend(bytes(align(len(blob), alignment) - len(blob)))
        address = new_rva + len(blob)
        blob.extend(block)
        return address

    def reserve(size, alignment=1):
        return append(bytes(size), alignment)

    def put32(address, value):
        struct.pack_into("<I", blob, address - new_rva, value)

    original_entry = u32(data, p.opt + 16)
    bootstrap_code = None
    if attach:
        entry = new_rva + len(blob)
        bootstrap_code = bootstrap(entry, original_entry, exports["SteamShim_BootstrapWorker"][1])
        append(bootstrap_code.bytes)
        ranges.append((entry, entry + len(bootstrap_code.bytes), "bootstrap"))
        struct.pack_into("<I", data, p.opt + 16, entry)
    assigned = {}
    for row in originals:
        name = row["name"]
        ordinal = row["ordinal"]
        if name in exports:
            address = exports[name][1]
        else:
            address = reserve(0, 16)
            code, end = forwarder(address, name, exports["SteamShim_ResolveExport"][1])
            append(code)
            ranges.append((address, end, "forward"))
        assigned[name] = (ordinal, address)
    used = {ordinal for ordinal, _ in assigned.values()}
    # Pin the control exports BEFORE the remaining NativeAOT extras so their
    # ordinal numbers are a build contract rather than a side effect of the
    # alphabetical export order ( DotNetRuntimeContractDescriptor used to sit
    # below them and removed/added one ordinal when it disappeared ).
    for name, ordinal in sorted(PINNED_ORDINALS.items()):
        if name in assigned:
            continue
        assert name in exports, f"missing required export {name}"
        assert ordinal not in used, f"pinned ordinal {ordinal} collides with an original export"
        assigned[name] = (ordinal, exports[name][1])
        used.add(ordinal)
    # Non-pinned NativeAOT extras keep the historical allocation starting at
    # 45 and skip the pinned slots 50..55.
    extra = max(row["ordinal"] for row in originals) + 1
    for name in sorted(exports):
        if name in assigned:
            continue
        while extra in used:
            extra += 1
        assigned[name] = (extra, exports[name][1])
        used.add(extra)
        extra += 1
    # AMD64 unwind metadata for generated stack allocations.
    unwind_forward = append(bytes.fromhex("01 07 02 00 07 01 11 00"), 4)
    unwind_bootstrap = append(bytes.fromhex("01 04 01 00 04 a2 00 00"), 4)
    exrva, exsize = p.directory(3)
    exception = bytes(data[p.off(exrva) : p.off(exrva) + exsize])
    entries = list(struct.iter_unpack("<III", exception))
    entries.extend(
        (begin, end, unwind_forward if kind == "forward" else unwind_bootstrap)
        for begin, end, kind in ranges
    )
    entries.sort()
    pdata = append(b"".join(struct.pack("<III", *entry) for entry in entries), 4)
    struct.pack_into("<II", data, p.opt + 112 + 3 * 8, pdata, len(entries) * 12)
    # Names are sorted, ordinal numbers retain the original 1..44 mapping.
    # The shim's control exports remain reachable by ordinal only: their names
    # are product markers and are omitted from the name pointer table.
    missing = set(HIDDEN_EXPORTS) - set(assigned)
    assert not missing - {"DotNetRuntimeContractDescriptor"}, (
        f"required hidden exports missing from the image: {sorted(missing)}"
    )
    names = sorted(name for name in assigned if name not in HIDDEN_EXPORTS)
    leaked = [
        name
        for name in names
        if name.lower().startswith("steamshim")
        or name.lower().startswith("shim_")
        or name.lower() == "dotnetruntimecontractdescriptor"
    ]
    assert not leaked, f"marker export name still visible: {leaked}"
    base = 1
    nfunc = max(value[0] for value in assigned.values())
    export = reserve(40, 4)
    eat = reserve(nfunc * 4, 4)
    npt = reserve(len(names) * 4, 4)
    ordt = reserve(len(names) * 2, 2)
    dll_name = append(b"SteamShim.dll\0")
    # EAT for every export, including the ordinal-only control exports whose
    # names are omitted from the name pointer table below.
    for _name, (ordinal, address) in assigned.items():
        put32(eat + (ordinal - base) * 4, address)
    for i, name in enumerate(names):
        ordinal, address = assigned[name]
        put32(npt + i * 4, append(name.encode() + b"\0"))
        struct.pack_into("<H", blob, ordt - new_rva + i * 2, ordinal - base)
    struct.pack_into(
        "<IIHHIIIIIII",
        blob,
        export - new_rva,
        0,
        0,
        0,
        0,
        dll_name,
        base,
        nfunc,
        len(names),
        eat,
        npt,
        ordt,
    )
    struct.pack_into("<II", data, p.opt + 112, export, new_rva + len(blob) - export)
    # Eager native kernel32 imports keep managed code out of the loader lock.
    iat_blob = bytearray()
    iat_rva = align(new_rva + len(blob), sec_align)
    iat_raw = raw + align(len(blob), file_align)
    if attach:
        old_import_rva, old_import_size = p.directory(1)
        imports = bytearray()
        offset = p.off(old_import_rva)
        while any(data[offset : offset + 20]):
            imports.extend(data[offset : offset + 20])
            offset += 20
        imports.extend(bytes(40))  # kernel32 descriptor and terminator
        iat_blob.extend(imports)
        dll_rva = iat_rva + len(iat_blob)
        iat_blob.extend(b"kernel32.dll\0")
        import_names = []
        for name in (b"CreateThread", b"CloseHandle"):
            iat_blob.extend(bytes(align(len(iat_blob), 2) - len(iat_blob)))
            import_names.append(iat_rva + len(iat_blob))
            iat_blob.extend(b"\0\0" + name + b"\0")
        iat_blob.extend(bytes(align(len(iat_blob), 8) - len(iat_blob)))
        lookup = iat_rva + len(iat_blob)
        iat_blob.extend(struct.pack("<QQQ", *import_names, 0))
        iat = iat_rva + len(iat_blob)
        iat_blob.extend(struct.pack("<QQQ", *import_names, 0))
        struct.pack_into("<IIIII", iat_blob, len(imports) - 40, lookup, 0, 0, dll_rva, iat)
        struct.pack_into("<II", data, p.opt + 112 + 8, iat_rva, len(imports))
        # Preserve the original IAT directory. Windows uses it when protecting
        # and updating the original import pages during thread initialization.
        # The additional IAT is already in its own writable section.
        bootstrap_code.labels["create_thread_iat"] = iat
        bootstrap_code.labels["close_handle_iat"] = iat + 8
        patched = bootstrap_code.finish()
        blob[entry - new_rva : entry - new_rva + len(patched)] = patched
    added = 2 if attach else 1
    header = p.sections + p.count * 40
    assert header + 40 * added <= u32(data, p.opt + 60), "No room for new PE section headers"
    struct.pack_into(
        "<8sIIIIIIHHI",
        data,
        header,
        b".ofabi\0\0",
        len(blob),
        new_rva,
        align(len(blob), file_align),
        raw,
        0,
        0,
        0,
        0,
        0x60000020,
    )
    if attach:
        struct.pack_into(
            "<8sIIIIIIHHI",
            data,
            header + 40,
            b".ofiat\0\0",
            len(iat_blob),
            iat_rva,
            align(len(iat_blob), file_align),
            iat_raw,
            0,
            0,
            0,
            0,
            0xC0000040,
        )
    struct.pack_into("<H", data, p.coff + 2, p.count + added)
    struct.pack_into(
        "<I",
        data,
        p.opt + 56,
        align(iat_rva + len(iat_blob) if attach else new_rva + len(blob), sec_align),
    )
    struct.pack_into("<I", data, p.opt + 64, 0)
    # NativeAOT output is unsigned. Clear any stale signing directory explicitly.
    struct.pack_into("<II", data, p.opt + 112 + 4 * 8, 0, 0)
    data.extend(bytes(raw - len(data)))
    data.extend(blob)
    data.extend(bytes(align(len(data), file_align) - len(data)))
    if attach:
        assert len(data) == iat_raw
        data.extend(iat_blob)
        data.extend(bytes(align(len(data), file_align) - len(data)))
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_bytes(data)
    final = PE(data)
    checked = final.exports()
    ordinals = final.export_ordinals()
    for row in originals:
        assert assigned[row["name"]][0] == row["ordinal"], row
        if row["name"] in HIDDEN_EXPORTS:
            assert ordinals.get(row["ordinal"]) == assigned[row["name"]][1], row
        else:
            assert checked[row["name"]][0] == row["ordinal"], row
    report = {
        "original_exports": len(originals),
        "total_exports": len(checked),
        "named_exports": len(checked),
        "hidden_exports": len(assigned) - len(checked),
        "pinned_ordinals": {name: PINNED_ORDINALS[name] for name in sorted(PINNED_ORDINALS)},
        "forwarder_thunks": sum(kind == "forward" for _, _, kind in ranges),
        "bootstrap": attach,
        "exception_entries": len(entries),
        "section_rva": hex(new_rva),
    }
    destination.with_suffix(".abi.json").write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--no-attach", action="store_true")
    args = parser.parse_args()
    finalize(args.source, args.destination, not args.no_attach)
