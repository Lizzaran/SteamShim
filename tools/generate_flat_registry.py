#!/usr/bin/env python3
"""Automatic intercept-slot registry from a REAL steam_api64.dll.

Valve's flat API exports every interface method under its name:
    SteamAPI_ISteamFriends_GetPersonaName
    SteamAPI_ISteamApps_BIsSubscribedApp
    ...

Each flat export is a tiny thunk that loads self's vtable and jumps to a
fixed slot:  mov (%rcx),%rax ; jmpq *0xNN(%rax). Disassembling the thunk
yields the EXACT slot number for (Interface, Method) - machine-read from
the very binary the game links against, so it can never drift from the
ABI the game uses. This replaces hand-recovered RVA tables.

Usage (WSL or Windows with objdump + python3):
    python3 generate_flat_registry.py <steam_api64.dll> [output.json]

Output: JSON map  { "ISteamFriends": { "GetPersonaName": 0, ... }, ... }
"""

import json
import re
import struct
import subprocess
import sys
from pathlib import Path


def export_table(path):
    """Yield (name, rva) for every export of the PE file."""
    data = Path(path).read_bytes()
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    nsec = struct.unpack_from("<H", data, pe + 6)[0]
    opt = struct.unpack_from("<H", data, pe + 20)[0]
    sec = pe + 24 + opt
    sections = [
        struct.unpack_from("<IIII", data, sec + i * 40 + 8)
        for i in range(nsec)
    ]  # (vsize, rva, rawsize, rawoff)

    def rva2off(rva):
        for vsize, va, rawsize, rawoff in sections:
            if va <= rva < va + max(vsize, rawsize):
                return rawoff + (rva - va)
        return None

    def cstr(off):
        end = data.index(b"\0", off)
        return data[off:end].decode("ascii", "replace")

    imp_rva, _ = struct.unpack_from("<II", data, pe + 24 + 112)
    eo = rva2off(imp_rva)
    eat_rva = struct.unpack_from("<I", data, eo + 0x1C)[0]
    name_rva = struct.unpack_from("<I", data, eo + 0x20)[0]
    ord_rva = struct.unpack_from("<I", data, eo + 0x24)[0]
    nnames = struct.unpack_from("<I", data, eo + 0x18)[0]
    nt_off, ot_off, eat_off = (
        rva2off(name_rva),
        rva2off(ord_rva),
        rva2off(eat_rva),
    )
    for i in range(nnames):
        nrva = struct.unpack_from("<I", data, nt_off + i * 4)[0]
        name = cstr(rva2off(nrva))
        ordinal = struct.unpack_from("<H", data, ot_off + i * 2)[0]
        frva = struct.unpack_from("<I", data, eat_off + ordinal * 4)[0]
        yield name, frva, rva2off


def disassemble(path, rva, length=48):
    """Raw disassembly of one function via objdump; returns instruction text."""
    out = subprocess.run(
        ["objdump", "-d", str(path), "--start-address=" + hex(rva), "--stop-address=" + hex(rva + length)],
        capture_output=True,
        text=True,
    ).stdout
    return [line for line in out.splitlines() if re.match(r"\s*[0-9a-f]{6,}:", line)]


def flat_slot(path, rva):
    """Extract the vtable slot from a flat thunk.

    Real shapes (verified against shipped steam_api64.dll):
        48 8b 01                  mov (%rcx),%rax
        48 ff 20                  jmp *(%rax)            -> slot 0
        48 ff 60 XX               jmp *0xXX(%rax)        -> slot XX/8 (disp8)
        48 ff a0 XX XX XX XX      jmp *0xXXXXXXXX(%rax)  -> slot XXXXXXXX/8 (disp32)
    The mov is the first instruction; anything else is not a flat thunk.
    """
    data = Path(path).read_bytes()
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    nsec = struct.unpack_from("<H", data, pe + 6)[0]
    opt = struct.unpack_from("<H", data, pe + 20)[0]
    sec = pe + 24 + opt
    sections = [struct.unpack_from("<IIII", data, sec + i * 40 + 8) for i in range(nsec)]
    off = None
    for vsize, va, rawsize, rawoff in sections:
        if va <= rva < va + max(vsize, rawsize):
            off = rawoff + (rva - va)
            break
    if off is None:
        return None

    blob = data[off : off + 12]
    if len(blob) < 6 or blob[:3] != b"\x48\x8b\x01":
        return None  # no "mov (%rcx),%rax" at the function start

    if blob[3:6] == b"\x48\xff\x20":
        return 0
    if blob[3] == 0x48 and blob[4] == 0xFF and blob[5] == 0x60:
        # disp8 form: 48 ff 60 XX
        if len(blob) >= 7:
            displacement = blob[6]
            if displacement % 8 == 0 and displacement < 0x200:
                return displacement // 8
        return None
    if blob[3] == 0x48 and blob[4] == 0xFF and blob[5] == 0xA0:
        # disp32 form: 48 ff a0 XX XX XX XX
        if len(blob) >= 11:
            displacement = struct.unpack_from("<I", blob, 7)[0]
            if displacement % 8 == 0 and displacement < 0x800:
                return displacement // 8
    return None


def main():
    args = sys.argv[1:]
    if not args:
        print(__doc__)
        return 2

    if args[0] == "--emit-cs":
        # Merge mode: several JSON registries -> one generated C# file.
        json_paths, cs_path = args[1:-1], args[-1]
        merged = {}
        pinned = {}
        for path in json_paths:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
            pin = data.get("_pinned", {})
            for interface, version in pin.items():
                pinned.setdefault(interface, version)
            methods = {k: v for k, v in data.items() if not k.startswith("_")}
            for interface, slots in methods.items():
                target = merged.setdefault(interface, {})
                for method, slot in slots.items():
                    if method in target and target[method] != slot:
                        print(
                            f"WARN: {interface}.{method} slot conflict "
                            f"{target[method]} != {slot} - keeping {target[method]}"
                        )
                        continue
                    target[method] = slot
        lines = [
            "// <auto-generated/>",
            "#nullable enable",
            "// Generated ABI slot registry. Edit tools/generate_flat_registry.py instead.",
            "// Source: (interface, method) -> vtable slot, extracted fully",
            "// automatically from the flat export thunks of real steam_api64.dll versions.",
            "namespace SteamShim;",
            "public static unsafe partial class Native {",
        ]
        lines += [
            "internal static string? GetFlatPinnedVersion(string interfaceName) => interfaceName switch {",
        ]
        for interface in sorted(pinned):
            lines.append(f'"{interface}" => "{pinned[interface]}",')
        lines += ["_ => null };"]
        lines += [
            "internal static int? GetFlatSlot(string version, string method) => (version, method) switch {",
        ]
        for interface in sorted(merged):
            version = pinned.get(interface)
            if version is None:
                continue  # without a pinned version there is no reliable mapping
            for method, slot in sorted(merged[interface].items(), key=lambda kv: kv[1]):
                lines.append(f'("{version}", "{method}") => {slot},')
        lines += ["_ => null };", "}"]
        Path(cs_path).write_text("\n".join(lines) + "\n", encoding="utf-8")
        print(f"{cs_path}: {len(merged)} interfaces merged")
        return 0

    api = args[0]
    out_path = args[1] if len(args) > 1 else "flat-interface-registry.json"
    registry = {}
    pinned = {}
    flat_prefix = re.compile(r"^SteamAPI_(ISteam[A-Za-z0-9]+)_([A-Za-z0-9_]+)$")
    versioned = re.compile(r"^SteamAPI_I?Steam([A-Za-z0-9]*)_v(\d+)$")
    for name, rva, _ in export_table(api):
        match = flat_prefix.match(name)
        if match:
            interface, method = match.group(1), match.group(2)
            slot = flat_slot(api, rva)
            if slot is None:
                continue
            registry.setdefault(interface, {})[method] = slot
            continue
        match = versioned.match(name)
        if match:
            # The versioned accessors show which interface version this
            # steam_api pins for the flat family ( e.g.
            # SteamAPI_SteamFriends_v017 -> "SteamFriends017" ).
            stem, digits = match.group(1), match.group(2)
            pinned[f"ISteam{stem}"] = f"Steam{stem}{digits}"

    # ISteamClient has no versioned accessor export - the pinned version sits
    # as a string in the data section ( e.g. "SteamClient020" ).
    data = Path(api).read_bytes()
    text = data.decode("ascii", errors="ignore")
    client_pin = re.search(r"SteamClient\d{3}", text)
    if client_pin:
        pinned["ISteamClient"] = client_pin.group(0)

    registry["_pinned"] = pinned
    Path(out_path).write_text(json.dumps(registry, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    total = sum(len(m) for k, m in registry.items() if not k.startswith("_"))
    print(f"{len([k for k in registry if not k.startswith('_')])} Interfaces, {total} Slots -> {out_path}")
    print(f"  pinned versions: {pinned}")


if __name__ == "__main__":
    sys.exit(main())
