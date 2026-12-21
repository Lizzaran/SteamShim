#!/usr/bin/env python3
"""Automatic intercept-slot registry from a REAL steam_api64.dll.

Valve's flat API exports every interface method under its name:
    SteamAPI_ISteamFriends_GetPersonaName
    SteamAPI_ISteamApps_BIsSubscribedApp
    ...

Each flat export loads self's vtable and jumps or calls a fixed slot. The
export is often a terse tail thunk, but some methods return structs or need
argument setup and compile to a short wrapper with a stack frame. Decoding
the first register-loaded vtable dispatch yields the EXACT slot number for
(Interface, Method) - machine-read from the very binary the game links
against, so it can never drift from the ABI the game uses. This replaces
hand-recovered RVA tables.

Usage:
    python3 generate_flat_registry.py <steam_api64.dll> [output.json]
    python3 generate_flat_registry.py --emit-cs <registry.json...> <FlatSlotRegistry.g.cs>
    python3 generate_flat_registry.py --emit-cs-partner-sdk <extracted-partner-sdk-root> <FlatSlotRegistry.g.cs>
    python3 generate_flat_registry.py --check-partner-sdk-arches <extracted-partner-sdk-root>

Output: JSON map  { "ISteamFriends": { "GetPersonaName": 0, ... }, ... }

The checked-in fallback C# table is generated from the x64 steam_api64.dll
files of the hash-pinned partner SDK releases. Per-game extractions remain a
local diagnostic only and are not repository inputs.
"""

import json
import re
import sys
import tempfile
from bisect import bisect_right
from pathlib import Path

from pe_image import PE


ROOT = Path(__file__).resolve().parents[2]
INVENTORY = ROOT / "build/metadata/partner-releases.json"
# Some SDK releases put the vtable dispatch after a longer stack-prologue or
# argument-setup wrapper. Keep the scan bounded by the next export in
# production and leave enough room for those validated wrappers.
FLAT_SCAN_BYTES = 128
_FLAT_EXPORT = re.compile(r"^SteamAPI_(ISteam[A-Za-z0-9]+)_([A-Za-z0-9_]+)$")
# Newer SDKs insert an _SteamAPI token before the version suffix, e.g.
# SteamAPI_SteamNetworkingSockets_SteamAPI_v013. Accept both spellings.
_VERSIONED_ACCESSOR = re.compile(
    r"^SteamAPI_I?Steam([A-Za-z0-9]+)(?:_SteamAPI)?_v(\d+)$"
)
_EMIT_SOURCE_NOTE = None
_QUIET_NO_PIN_NOTES = False

# A few flat exports are C++ inline helpers or deprecation aliases that share
# the same on-wire vtable slot as the function they wrap. They are real
# aliases, not decoder errors. Only the verified groups below may share a
# slot; any other duplicate remains a merge error.
_NETWORKING_UTILS_SET_HELPERS = frozenset(
    {
        "SetConfigValue",
        "SetConfigValueStruct",
        "SetConnectionConfigValueFloat",
        "SetConnectionConfigValueInt32",
        "SetConnectionConfigValueString",
        "SetGlobalCallback_FakeIPResult",
        "SetGlobalCallback_MessagesSessionFailed",
        "SetGlobalCallback_MessagesSessionRequest",
        "SetGlobalCallback_SteamNetAuthenticationStatusChanged",
        "SetGlobalCallback_SteamNetConnectionStatusChanged",
        "SetGlobalCallback_SteamRelayNetworkStatusChanged",
        "SetGlobalConfigValueFloat",
        "SetGlobalConfigValueInt32",
        "SetGlobalConfigValuePtr",
        "SetGlobalConfigValueString",
    }
)

FLAT_SLOT_ALIASES = {
    "ISteamNetworkingUtils": {
        7: frozenset({"CheckPingDataUpToDate", "InitRelayNetworkAccess"}),
        14: _NETWORKING_UTILS_SET_HELPERS
        | frozenset({"GetIPv4FakeIPType", "IsFakeIPv4"}),
        16: _NETWORKING_UTILS_SET_HELPERS,
    },
    # SteamUser021 renamed both methods in place; partner SDK releases carry
    # either spelling for the same two slots.
    "ISteamUser": {
        3: frozenset(
            {"InitiateGameConnection", "InitiateGameConnection_DEPRECATED"}
        ),
        4: frozenset(
            {"TerminateGameConnection", "TerminateGameConnection_DEPRECATED"}
        ),
    },
    # SteamUtils010 likewise changed the name of slot 35 between SDK releases.
    "ISteamUtils": {
        35: frozenset(
            {"ShowFloatingGamepadTextInput", "ShowModalGamepadTextInput"}
        ),
    },
}


def flat_slot_bytes(code):
    """Decode the first vtable dispatch from a flat-export code prefix.

    The scan is deliberately bounded and only understands the instruction
    subset Valve's flat wrappers use: a 64-bit ``mov reg, [rcx|rdx]`` loads
    the vtable, and a later ``call/jmp qword ptr [reg+disp]`` dispatches
    through it. The dispatch may be preceded by a stack prologue, argument
    setup, or a method call that post-processes a returned struct.
    """
    vtable_registers = 0
    slot_registers = {}
    for index in range(len(code) - 2):
        rex = code[index] if 0x40 <= code[index] <= 0x4F else 0
        op_index = index + 1 if rex else index
        if op_index + 1 >= len(code):
            break
        opcode = code[op_index]
        if opcode == 0x8B and (rex & 0x08) != 0:
            modrm = code[op_index + 1]
            mod = modrm >> 6
            register = ((modrm >> 3) & 7) | ((rex & 0x04) << 1)
            base = (modrm & 7) | ((rex & 0x01) << 3)
            if mod == 0:
                if base in (1, 2):  # [rcx] or [rdx]
                    vtable_registers |= 1 << register
                elif vtable_registers & (1 << base):
                    # mov reg, [vtable]: slot 0, then often jmp reg
                    slot_registers[register] = 0
            elif mod in (1, 2) and (vtable_registers & (1 << base)):
                # mov reg, [vtable+disp]: the register receives a method
                # pointer that is then tail-jumped instead of an inline
                # jmp/call [vtable+disp].
                if mod == 1:
                    if op_index + 2 >= len(code):
                        continue
                    displacement = (code[op_index + 2] ^ 0x80) - 0x80
                else:
                    if op_index + 6 > len(code):
                        continue
                    displacement = int.from_bytes(
                        code[op_index + 2 : op_index + 6], "little"
                    )
                if displacement >= 0 and displacement % 8 == 0 and displacement < 0x800:
                    slot_registers[register] = displacement // 8
            continue
        if opcode != 0xFF:
            continue
        modrm = code[op_index + 1]
        mod = modrm >> 6
        extension = (modrm >> 3) & 7
        if extension not in (2, 4):
            continue
        if mod == 3:
            register = (modrm & 7) | ((rex & 0x01) << 3)
            if register in slot_registers:
                return slot_registers[register]
            continue  # not an indirect call/jmp through memory
        base = (modrm & 7) | ((rex & 0x01) << 3)
        if (vtable_registers & (1 << base)) == 0:
            continue
        if mod == 0:
            if base in (4, 5):  # SIB or RIP-relative, never a vtable base
                continue
            displacement = 0
        elif mod == 1:
            if op_index + 2 >= len(code):
                continue
            displacement = (code[op_index + 2] ^ 0x80) - 0x80
        else:
            if op_index + 6 > len(code):
                continue
            displacement = int.from_bytes(code[op_index + 2 : op_index + 6], "little")
        if displacement >= 0 and displacement % 8 == 0 and displacement < 0x800:
            return displacement // 8
    return None


def flat_slot(pe, rva, end_rva=None):
    """Extract the vtable slot from a flat export in a PE image."""
    try:
        off = pe.off(rva)
    except ValueError:
        return None
    limit = FLAT_SCAN_BYTES
    if end_rva is not None and end_rva > rva:
        limit = min(limit, end_rva - rva)
    return flat_slot_bytes(pe.data[off : off + limit])


def _x86_ends_thunk(opcode):
    return opcode in (0xC3, 0xC2, 0xCC)


def _x86_skips_stage(code, index):
    """Byte lengths of inter-stage filler in a 32-bit flat thunk."""
    if code[index] == 0xFF and code[index + 1] == 0x75:
        return 3  # push [ebp+x]
    if 0x50 <= code[index] <= 0x57 or code[index] == 0x5D:
        return 1  # push reg / pop ebp ( tail sequences )
    if code[index] in (0x58, 0x59, 0x5A, 0x5B, 0x5E, 0x5F):
        return 1  # pop reg
    if code[index] == 0x8D and code[index + 1] == 0x55:
        return 3  # lea edx,[ebp-x]
    if code[index] == 0x83 and code[index + 1] in (0xEC, 0xC4):
        return 3  # sub/add esp,imm8
    return 0


def _x86_ends_with_register_tail(code, index):
    """The register jump/call follows within six bytes; pop ebp may sit between."""
    for cursor in range(index, index + 6):
        if code[cursor] == 0x5D:
            continue
        return code[cursor] == 0xFF and code[cursor + 1] in (0xE0, 0xD0)
    return False


def _x86_slot(displacement):
    if displacement >= 0 and displacement % 4 == 0 and displacement < 0x200:
        return displacement // 4
    return None


def flat_slot_x86_bytes(code):
    """Decode the first vtable dispatch from a 32-bit flat-export wrapper.

    This mirrors RuntimeSlotRegistry.ReadThunkSlot32. The cdecl flat export
    moves self into ECX ( thiscall ), loads the vtable and jumps or calls the
    slot. Prologues, argument pushes and small stack scratch frames may sit
    between the stages. Only plain thunks decode; everything else returns
    None and remains pass-through.
    """
    function = bytes(code[:FLAT_SCAN_BYTES]).ljust(FLAT_SCAN_BYTES * 2, b"\xCC")
    index = (
        3
        if function[0] == 0x55 and function[1] == 0x8B and function[2] == 0xEC
        else 0
    )

    # self -> ECX
    found = False
    for _ in range(32):
        if _x86_ends_thunk(function[index]):
            return None
        skip = _x86_skips_stage(function, index)
        if skip > 0:
            index += skip
            continue
        if function[index : index + 3] == b"\x8B\x4D\x08":
            index += 3
            found = True
            break
        if function[index : index + 3] == b"\x8B\x4C\x24":
            index += 4
            found = True
            break
        return None
    if not found:
        return None

    # vtable load: mov eax,[ecx]
    found = False
    for _ in range(32):
        if _x86_ends_thunk(function[index]):
            return None
        skip = _x86_skips_stage(function, index)
        if skip > 0:
            index += skip
            continue
        if function[index : index + 2] == b"\x8B\x01":
            index += 2
            found = True
            break
        return None
    if not found:
        return None

    # slot reference behind the vtable load
    while index + 5 < FLAT_SCAN_BYTES:
        if _x86_ends_thunk(function[index]):
            return None
        skip = _x86_skips_stage(function, index)
        if skip > 0:
            index += skip
            continue
        opcode = function[index]
        if opcode == 0xFF:
            mode = function[index + 1]
            if mode in (0x20, 0x10):
                return 0
            if mode in (0x60, 0x50):
                return _x86_slot((function[index + 2] ^ 0x80) - 0x80)
            if mode in (0xA0, 0x90):
                displacement = int.from_bytes(
                    function[index + 2 : index + 6], "little"
                )
                return _x86_slot(displacement)
            return None
        if opcode == 0x8B:
            mode = function[index + 1]
            if mode == 0x00:
                return 0 if _x86_ends_with_register_tail(function, index + 2) else None
            if mode == 0x40:
                return (
                    _x86_slot((function[index + 2] ^ 0x80) - 0x80)
                    if _x86_ends_with_register_tail(function, index + 3)
                    else None
                )
            if mode == 0x80:
                if not _x86_ends_with_register_tail(function, index + 6):
                    return None
                displacement = int.from_bytes(
                    function[index + 2 : index + 6], "little"
                )
                return _x86_slot(displacement)
            return None
        return None
    return None


def flat_slot_x86(pe, rva, end_rva=None):
    """Extract the vtable slot from a 32-bit flat export in a PE image."""
    try:
        off = pe.off(rva)
    except ValueError:
        return None
    limit = FLAT_SCAN_BYTES
    if end_rva is not None and end_rva > rva:
        limit = min(limit, end_rva - rva)
    return flat_slot_x86_bytes(pe.data[off : off + limit])


def flat_slot_for_image(pe, rva, end_rva=None):
    """Decode a flat export using the image's native thunk convention."""
    if pe.bits == 32:
        return flat_slot_x86(pe, rva, end_rva)
    return flat_slot(pe, rva, end_rva)


def client_pin_version(data):
    """Return the newest SteamClientNNN string embedded in a steam_api image."""
    versions = [int(match) for match in re.findall(rb"SteamClient(\d{3})", data)]
    return f"SteamClient{max(versions):03d}" if versions else None


def extract_registry(data):
    """Extract flat method slots and interface pins from one steam_api image."""
    pe = PE(data)
    registry = {}
    pinned = {}
    exports = pe.exports()
    function_rvas = sorted({rva for _ordinal, rva in exports.values() if rva})
    for name, (_ordinal, rva) in exports.items():
        match = _FLAT_EXPORT.match(name)
        if match:
            interface, method = match.group(1), match.group(2)
            next_index = bisect_right(function_rvas, rva)
            end_rva = function_rvas[next_index] if next_index < len(function_rvas) else None
            slot = flat_slot_for_image(pe, rva, end_rva)
            if slot is not None:
                registry.setdefault(interface, {})[method] = slot
            continue
        match = _VERSIONED_ACCESSOR.match(name)
        if match:
            stem, digits = match.group(1), match.group(2)
            pinned[f"ISteam{stem}"] = f"Steam{stem}{digits}"
    # ISteamClient has no versioned accessor export - the pin sits as one or
    # more strings in the image. Pick the newest, not the first: game and SDK
    # binaries commonly retain "SteamClient017" alongside their target version.
    client_pin = client_pin_version(data)
    if client_pin:
        pinned["ISteamClient"] = client_pin
    registry["_pinned"] = pinned
    return registry


def inventory_labels():
    """Return the pinned partner-release labels when the lockfile is present."""
    if not INVENTORY.is_file():
        return None
    try:
        document = json.loads(INVENTORY.read_text(encoding="utf-8-sig"))
    except (OSError, UnicodeError, json.JSONDecodeError) as error:
        raise ValueError(f"cannot read partner inventory {INVENTORY}: {error}") from error
    if not isinstance(document, dict) or not isinstance(document.get("releases"), list):
        raise ValueError(f"{INVENTORY}: partner inventory has an unsupported schema")
    labels = {
        str(release.get("label"))
        for release in document["releases"]
        if isinstance(release, dict) and release.get("label")
    }
    if not labels:
        raise ValueError(f"{INVENTORY}: partner inventory contains no release labels")
    return labels


def partner_sdk_dlls(root, architecture="x64", labels=None):
    """Yield (release label, DLL path) for extracted partner SDKs."""
    root = Path(root)
    if not root.is_dir():
        return
    folder, filename = (
        ("win64", "steam_api64.dll")
        if architecture == "x64"
        else ("win32", "steam_api.dll")
    )
    for release in sorted(root.iterdir()):
        if not release.is_dir():
            continue
        if labels is not None and release.name not in labels:
            continue
        dll = release / folder / filename
        if not dll.is_file():
            continue
        yield release.name, dll


def _flatten_registry_groups(registries):
    """Group ( interface, pin ) -> { method: slot } and record conflicts."""
    groups = {}
    conflicts = []
    for label, registry in registries:
        pinned = registry.get("_pinned", {})
        for interface, methods in registry.items():
            if interface.startswith("_"):
                continue
            version = pinned.get(interface)
            if version is None:
                continue
            target = groups.setdefault((interface, version), {})
            for method, slot in methods.items():
                if method in target and target[method] != slot:
                    conflicts.append(
                        (label, interface, version, method, target[method], slot)
                    )
                    continue
                target[method] = slot
    return groups, conflicts


def compare_partner_sdk_architectures(root, labels=None):
    """Cross-check all x86 partner SDK flat tables against the x64 source."""
    x64_entries = [
        (label, extract_registry(dll.read_bytes()))
        for label, dll in partner_sdk_dlls(root, "x64", labels)
    ]
    x86_entries = [
        (label, extract_registry(dll.read_bytes()))
        for label, dll in partner_sdk_dlls(root, "x86", labels)
    ]
    x64_groups, x64_conflicts = _flatten_registry_groups(x64_entries)
    x86_groups, x86_conflicts = _flatten_registry_groups(x86_entries)
    x86_only_groups = sorted(set(x86_groups) - set(x64_groups))
    x64_only_groups = sorted(set(x64_groups) - set(x86_groups))
    slot_conflicts = []
    x86_only_methods = []
    common_methods = 0
    for group in sorted(set(x86_groups) & set(x64_groups)):
        x64_methods = x64_groups[group]
        x86_methods = x86_groups[group]
        for method in sorted(x86_methods):
            if method not in x64_methods:
                x86_only_methods.append((group, method, x86_methods[method]))
                continue
            common_methods += 1
            if x64_methods[method] != x86_methods[method]:
                slot_conflicts.append(
                    (group, method, x64_methods[method], x86_methods[method])
                )
    x64_only_methods = sum(
        len(methods)
        - sum(1 for method in methods if method in x86_groups.get(group, {}))
        for group, methods in x64_groups.items()
    )
    x64_labels = {label for label, _ in x64_entries}
    x86_labels = {label for label, _ in x86_entries}
    return {
        "x64_releases": len(x64_entries),
        "x86_releases": len(x86_entries),
        "x64_groups": len(x64_groups),
        "x86_groups": len(x86_groups),
        "common_groups": len(set(x64_groups) & set(x86_groups)),
        "common_methods": common_methods,
        "x64_only_groups": x64_only_groups,
        "x86_only_groups": x86_only_groups,
        "x86_only_methods": x86_only_methods,
        "x64_only_methods": x64_only_methods,
        "slot_conflicts": slot_conflicts,
        "internal_conflicts": x64_conflicts + x86_conflicts,
        "x64_without_x86": sorted(x64_labels - x86_labels),
    }


def architecture_report_errors(report):
    return (
        report["x86_only_groups"]
        or report["x86_only_methods"]
        or report["slot_conflicts"]
        or report["internal_conflicts"]
    )


def print_architecture_report(report):
    print(
        f"x86 partner SDK cross-check: {report['x86_releases']} x86 vs "
        f"{report['x64_releases']} x64 releases; "
        f"{report['common_groups']} common pin groups, "
        f"{report['common_methods']} common method slots, "
        f"{len(report['slot_conflicts'])} slot conflicts, "
        f"{len(report['x86_only_methods'])} x86-only methods."
    )
    if report["x64_without_x86"]:
        print(
            "NOTE: no x86 partner DLL for x64 releases: "
            + ", ".join(report["x64_without_x86"])
        )
    if report["x64_only_methods"]:
        print(
            f"NOTE: x64 decoder covers {report['x64_only_methods']} additional "
            "method slots that the x86 thunk decoder does not resolve."
        )


def print_architecture_errors(report):
    for label, interface, version, method, first, second in report[
        "internal_conflicts"
    ][:20]:
        print(
            f"ERROR: {label}: {interface}/{version}.{method} has conflicting "
            f"slots {first} and {second} within one architecture",
            file=sys.stderr,
        )
    for (interface, version), method, x64_slot, x86_slot in report[
        "slot_conflicts"
    ][:20]:
        print(
            f"ERROR: {interface}/{version}.{method}: x64 slot {x64_slot} != "
            f"x86 slot {x86_slot}",
            file=sys.stderr,
        )
    for (interface, version), method, slot in report["x86_only_methods"][:20]:
        print(
            f"ERROR: {interface}/{version}.{method} (slot {slot}) exists only "
            "in x86 partner DLLs; the x64 fallback would miss it",
            file=sys.stderr,
        )
    for interface, version in report["x86_only_groups"][:20]:
        print(
            f"ERROR: {interface}/{version} exists only in x86 partner DLLs; "
            "the x64 fallback would miss it",
            file=sys.stderr,
        )


def main(args=None):
    args = sys.argv[1:] if args is None else list(args)
    if not args:
        print(__doc__)
        return 2

    if args[0] == "--check-partner-sdk-arches":
        if len(args) != 2:
            print(
                "usage: generate_flat_registry.py --check-partner-sdk-arches "
                "<extracted-partner-sdk-root>",
                file=sys.stderr,
            )
            return 2
        try:
            labels = inventory_labels()
        except ValueError as error:
            print(f"ERROR: {error}", file=sys.stderr)
            return 1
        if labels is None:
            print(
                "ERROR: --check-partner-sdk-arches requires "
                "build/metadata/partner-releases.json",
                file=sys.stderr,
            )
            return 1
        report = compare_partner_sdk_architectures(Path(args[1]), labels)
        print_architecture_report(report)
        if not report["x64_releases"] or not report["x86_releases"]:
            print(
                "ERROR: both x64 and x86 partner SDK DLLs are required for the "
                "architecture cross-check.",
                file=sys.stderr,
            )
            return 1
        if architecture_report_errors(report):
            print_architecture_errors(report)
            print(
                "ERROR: the x86 partner SDK tables disagree with the x64 "
                "fallback source.",
                file=sys.stderr,
            )
            return 1
        return 0

    if args[0] == "--emit-cs-partner-sdk":
        if len(args) != 3:
            print(
                "usage: generate_flat_registry.py --emit-cs-partner-sdk "
                "<extracted-partner-sdk-root> <FlatSlotRegistry.g.cs>",
                file=sys.stderr,
            )
            return 2
        root, cs_path = Path(args[1]), args[2]
        try:
            labels = inventory_labels()
        except ValueError as error:
            print(f"ERROR: {error}", file=sys.stderr)
            return 1
        if labels is None:
            print(
                "ERROR: --emit-cs-partner-sdk requires "
                "build/metadata/partner-releases.json",
                file=sys.stderr,
            )
            return 1
        global _EMIT_SOURCE_NOTE, _QUIET_NO_PIN_NOTES
        with tempfile.TemporaryDirectory(prefix="steamshim-flat-") as temporary:
            json_paths = []
            for label, dll in partner_sdk_dlls(root, labels=labels):
                registry = extract_registry(dll.read_bytes())
                target = Path(temporary) / f"{label}.json"
                target.write_text(
                    json.dumps(registry, indent=2, sort_keys=True) + "\n",
                    encoding="utf-8",
                )
                json_paths.append(str(target))
            if not json_paths:
                print(
                    f"No x64 partner SDK steam_api64.dll found under {root}.",
                    file=sys.stderr,
                )
                return 1
            architecture_report = compare_partner_sdk_architectures(root, labels)
            if not architecture_report["x86_releases"]:
                print(
                    "ERROR: the partner SDK fallback requires the x86 steam_api.dll "
                    "releases for the architecture cross-check.",
                    file=sys.stderr,
                )
                return 1
            print_architecture_report(architecture_report)
            if architecture_report_errors(architecture_report):
                print_architecture_errors(architecture_report)
                print(
                    "ERROR: refusing to emit the shared fallback table: "
                    "x86 and x64 partner SDK tables disagree.",
                    file=sys.stderr,
                )
                return 1
            source_note = (
                f"partner SDK x64 steam_api64.dll ({len(json_paths)} releases)"
            )
            if architecture_report["x86_releases"]:
                source_note += (
                    f"; {architecture_report['x86_releases']} x86 releases "
                    "cross-checked"
                )
            _EMIT_SOURCE_NOTE = source_note
            _QUIET_NO_PIN_NOTES = True
            try:
                return main(["--emit-cs", *json_paths, cs_path])
            finally:
                _EMIT_SOURCE_NOTE = None
                _QUIET_NO_PIN_NOTES = False

    if args[0] == "--emit-cs":
        # Merge mode: several JSON registries -> one generated C# file.
        #
        # Every registry is emitted under the pin version it was extracted
        # from. Methods from different pins of the same family MUST NEVER be
        # merged: older and newer interface versions shift slots (e.g.
        # SteamUserStats012 slot 15 is GetAchievementName, SteamUserStats013
        # slot 15 is RequestUserStats). A sloppy merge would verify a newer
        # adapter against the slot of a method that lives at the same index
        # in another version and mount the wrong ABI.
        json_paths, cs_path = args[1:-1], args[-1]
        groups = {}  # (family interface, exact pin version) -> { method: slot }
        pins_by_family = {}  # family interface -> set of pins seen in the inputs
        errors = []
        for path in json_paths:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
            pin = data.get("_pinned", {})
            for interface, version in pin.items():
                pins_by_family.setdefault(interface, set()).add(version)
            methods = {k: v for k, v in data.items() if not k.startswith("_")}
            for interface, slots in methods.items():
                version = pin.get(interface)
                if version is None:
                    # No versioned accessor in this steam_api: the JSON cannot
                    # prove which interface version the slots belong to.
                    if not _QUIET_NO_PIN_NOTES:
                        print(f"NOTE: {path}: {interface} has no pin - skipped")
                    continue
                target = groups.setdefault((interface, version), {})
                for method, slot in slots.items():
                    if not isinstance(slot, int) or slot < 0:
                        errors.append(
                            f"{interface}/{version}.{method}: invalid slot {slot!r} in {path}"
                        )
                        continue
                    if method in target and target[method] != slot:
                        errors.append(
                            f"{interface}/{version}.{method}: slot conflict "
                            f"{target[method]} != {slot} in {path}"
                        )
                        continue
                    target[method] = slot
        # A single pin version must not map two unrelated methods to the same
        # vtable slot. Verified inline-helper aliases are allowed; any other
        # duplicate is a decoder error and must be rejected.
        for (interface, version), slots in sorted(groups.items()):
            methods_by_slot = {}
            for method, slot in slots.items():
                methods_by_slot.setdefault(slot, []).append(method)
            for slot, methods in sorted(methods_by_slot.items()):
                if len(methods) <= 1:
                    continue
                allowed = FLAT_SLOT_ALIASES.get(interface, {}).get(slot, frozenset())
                if not set(methods) <= set(allowed):
                    errors.append(
                        f"{interface}/{version}: duplicate slot {slot} for "
                        f"{', '.join(sorted(methods))}"
                    )
        # Generated switch keys must stay unique: the version-number lookup
        # keys on (family, number), the slot lookup on (pin version, method).
        pin_numbers = {}
        for interface in sorted(pins_by_family):
            for version in sorted(pins_by_family[interface]):
                match = re.search(r"(\d+)$", version)
                if not match:
                    errors.append(f"{interface}: pin '{version}' has no version number")
                    continue
                key = (interface, int(match.group(1)))
                if key in pin_numbers and pin_numbers[key] != version:
                    errors.append(
                        f"{interface}: pins '{pin_numbers[key]}' and '{version}' "
                        "share the same version number"
                    )
                pin_numbers[key] = version
        emitted_slots = {}
        for (interface, version), slots in sorted(groups.items()):
            for method, slot in slots.items():
                key = (version, method)
                if key in emitted_slots:
                    errors.append(
                        f"duplicate generated key ({version}, {method}) "
                        f"from {interface} and another family"
                    )
                emitted_slots[key] = slot
        if errors:
            for error in errors:
                print(f"ERROR: {error}", file=sys.stderr)
            print(
                f"ERROR: refusing to emit {cs_path}: {len(errors)} registry conflict(s)",
                file=sys.stderr,
            )
            return 1
        lines = [
            "// <auto-generated/>",
            "#nullable enable",
            "// Generated ABI slot registry. Edit tools/internal/generate_flat_registry.py instead.",
            "// Source: (interface, method) -> vtable slot, extracted fully",
            f"// automatically from the flat export thunks of {_EMIT_SOURCE_NOTE or 'steam_api64.dll versions'}.",
            "// Tables are kept separate per exact pin version; cross-version",
            "// merging is impossible by construction.",
            "namespace SteamShim;",
            "public static unsafe partial class Native {",
        ]
        lines += [
            "internal static string? GetFlatPinnedVersion(string interfaceName) => interfaceName switch {",
        ]
        for interface in sorted(pins_by_family):
            versions = sorted(pins_by_family[interface])
            if len(versions) == 1:
                lines.append(f'"{interface}" => "{versions[0]}",')
        lines += ["_ => null };"]
        # Version-aware lookup: the caller passes the requested interface
        # version number ( e.g. 12 for STEAMUSERSTATS_INTERFACE_VERSION012 )
        # and only ever receives a pin table of exactly that version.
        lines += [
            "internal static string? GetFlatPinnedVersion(string interfaceName, int versionNumber) => (interfaceName, versionNumber) switch {",
        ]
        for interface in sorted(pins_by_family):
            for version in sorted(pins_by_family[interface]):
                match = re.search(r"(\d+)$", version)
                if match:
                    lines.append(
                        f'("{interface}", {int(match.group(1))}) => "{version}",'
                    )
        lines += ["_ => null };"]
        lines += [
            "internal static int? GetFlatSlot(string version, string method) => (version, method) switch {",
        ]
        for (interface, version), slots in sorted(groups.items()):
            for method, slot in sorted(slots.items(), key=lambda kv: kv[1]):
                lines.append(f'("{version}", "{method}") => {slot},')
        lines += ["_ => null };", "}"]
        Path(cs_path).write_text("\n".join(lines) + "\n", encoding="utf-8")
        print(
            f"{cs_path}: {len(pins_by_family)} interfaces, "
            f"{len(groups)} pin tables, "
            f"{sum(len(slots) for slots in groups.values())} slots"
        )
        return 0

    api = args[0]
    out_path = args[1] if len(args) > 1 else "flat-interface-registry.json"
    registry = extract_registry(Path(api).read_bytes())
    pinned = registry["_pinned"]
    Path(out_path).write_text(json.dumps(registry, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    total = sum(len(m) for k, m in registry.items() if not k.startswith("_"))
    print(f"{len([k for k in registry if not k.startswith('_')])} Interfaces, {total} Slots -> {out_path}")
    print(f"  pinned versions: {pinned}")


if __name__ == "__main__":
    sys.exit(main())
