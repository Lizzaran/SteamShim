#!/usr/bin/env python3
"""Checks for flat-API thunk decoding and SteamClient pin selection."""

import json
import re
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import generate_flat_registry  # noqa: E402
import steam_sdk  # noqa: E402


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def thunk(prefix, expected, name):
    slot = generate_flat_registry.flat_slot_bytes(bytes(prefix))
    require(slot == expected, f"{name}: expected slot {expected}, got {slot!r}")


def thunk_x86(prefix, expected, name):
    slot = generate_flat_registry.flat_slot_x86_bytes(bytes(prefix))
    require(slot == expected, f"{name}: expected slot {expected}, got {slot!r}")


def test_flat_slots():
    thunk([0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0x10], 2, "disp8 rax")
    thunk([0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0xF8], None, "negative disp8 rax")
    thunk(
        [0x48, 0x8B, 0x01, 0x48, 0xFF, 0xA0, 0x98, 0x00, 0x00, 0x00],
        19,
        "disp32 rax",
    )
    thunk([0x48, 0x8B, 0x01, 0x48, 0xFF, 0x20], 0, "slot zero rax")
    thunk(
        [0x4C, 0x8B, 0x11, 0x49, 0xFF, 0x62, 0x68],
        13,
        "disp8 r10",
    )
    thunk(
        [0x4C, 0x8B, 0x11, 0x49, 0xFF, 0xA2, 0xA8, 0x00, 0x00, 0x00],
        21,
        "disp32 r10",
    )
    thunk(
        [
            0x48,
            0x83,
            0xEC,
            0x28,
            0x48,
            0x8B,
            0x01,
            0x4C,
            0x8B,
            0xC2,
            0x48,
            0x8D,
            0x54,
            0x24,
            0x30,
            0xFF,
            0x90,
            0x30,
            0x01,
            0x00,
            0x00,
            0x48,
            0x8B,
            0x00,
            0x48,
            0x83,
            0xC4,
            0x28,
            0xC3,
        ],
        38,
        "stack prologue and call wrapper",
    )
    thunk(
        [
            0x0F,
            0xB7,
            0x44,
            0x24,
            0x28,
            0x4C,
            0x8B,
            0x11,
            0x49,
            0xFF,
            0xA2,
            0x10,
            0x01,
            0x00,
            0x00,
        ],
        34,
        "argument load before vtable load",
    )
    thunk(
        [
            0x48,
            0x8B,
            0x01,
            0x4C,
            0x8B,
            0x90,
            0x10,
            0x01,
            0x00,
            0x00,
            0x0F,
            0xB7,
            0x44,
            0x24,
            0x28,
            0x66,
            0x89,
            0x44,
            0x24,
            0x28,
            0x49,
            0xFF,
            0xE2,
        ],
        34,
        "register-tail dispatch",
    )
    thunk(
        [0x48, 0x8B, 0x01, 0x4C, 0x8B, 0x10, 0x49, 0xFF, 0xE2],
        0,
        "register-tail slot zero",
    )
    thunk(
        [
            0x48,
            0x8B,
            0x01,
            0xF3,
            0x0F,
            0x10,
            0x0D,
            0x00,
            0x00,
            0x00,
            0x00,
            0x48,
            0xFF,
            0x60,
            0x38,
        ],
        7,
        "extra instruction before dispatch",
    )

    require(
        generate_flat_registry.flat_slot_bytes(bytes([0xFF, 0x60, 0x10]))
        is None,
        "a dispatch without a vtable load must not decode",
    )
    require(
        generate_flat_registry.flat_slot_bytes(bytes([0x48, 0x8B, 0x01, 0xC3]))
        is None,
        "a vtable load without a dispatch must not decode",
    )

    class FakeImage:
        bits = 64
        data = bytes([0xC3, 0xCC, 0xCC, 0xCC, 0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0x10])

        @staticmethod
        def off(rva):
            return rva

    image = FakeImage()
    require(
        generate_flat_registry.flat_slot_for_image(image, 0) == 2,
        "an unbounded prefix may scan into the following export",
    )
    require(
        generate_flat_registry.flat_slot_for_image(image, 0, 4) is None,
        "the next export RVA bounds the thunk scan",
    )


def test_flat_slots_x86():
    thunk_x86(
        [0x55, 0x8B, 0xEC, 0x8B, 0x4D, 0x08, 0x8B, 0x01, 0xFF, 0x60, 0x0C],
        3,
        "x86 frame prologue",
    )
    thunk_x86(
        [0x8B, 0x4C, 0x24, 0x04, 0x8B, 0x01, 0xFF, 0x60, 0xF8],
        None,
        "negative x86 disp8",
    )
    thunk_x86(
        [0x8B, 0x4C, 0x24, 0x04, 0x8B, 0x01, 0xFF, 0x50, 0x10],
        4,
        "x86 frameless call",
    )
    thunk_x86(
        [0x8B, 0x4C, 0x24, 0x04, 0x8B, 0x01, 0xFF, 0x20],
        0,
        "x86 slot zero",
    )
    thunk_x86(
        [
            0x8B,
            0x4C,
            0x24,
            0x04,
            0x8B,
            0x01,
            0x8B,
            0x40,
            0x0C,
            0xFF,
            0xE0,
        ],
        3,
        "x86 register tail",
    )
    thunk_x86(
        [
            0x8B,
            0x4C,
            0x24,
            0x04,
            0x8B,
            0x01,
            0xFF,
            0xA0,
            0x10,
            0x01,
            0x00,
            0x00,
        ],
        68,
        "x86 disp32",
    )
    require(
        generate_flat_registry.flat_slot_x86_bytes(
            bytes([0x8B, 0x01, 0xFF, 0x60, 0x0C])
        )
        is None,
        "x86 dispatch without a self->ECX move must not decode",
    )
    require(
        generate_flat_registry.flat_slot_x86_bytes(
            bytes([0x8B, 0x4C, 0x24, 0x04, 0xFF, 0x60, 0x0C])
        )
        is None,
        "x86 dispatch without a vtable load must not decode",
    )


def test_client_pin_version():
    require(
        generate_flat_registry.client_pin_version(
            b"\x00SteamClient017\x00SteamClient020\x00"
        )
        == "SteamClient020",
        "the newest embedded client pin must win",
    )
    require(
        generate_flat_registry.client_pin_version(
            b"SteamClient023\x00SteamClient021\x00"
        )
        == "SteamClient023",
        "client pin selection must not depend on string order",
    )
    require(
        generate_flat_registry.client_pin_version(b"no Steam client pin here")
        is None,
        "missing client pins must stay missing",
    )


def test_versioned_accessors():
    accessor = generate_flat_registry._VERSIONED_ACCESSOR
    for name, expected in (
        ("SteamAPI_SteamUser_v023", ("User", "023")),
        ("SteamAPI_ISteamFriends_v018", ("Friends", "018")),
        (
            "SteamAPI_SteamNetworkingSockets_SteamAPI_v013",
            ("NetworkingSockets", "013"),
        ),
        (
            "SteamAPI_SteamGameServerNetworkingSockets_SteamAPI_v013",
            ("GameServerNetworkingSockets", "013"),
        ),
        (
            "SteamAPI_SteamNetworkingUtils_SteamAPI_v004",
            ("NetworkingUtils", "004"),
        ),
    ):
        match = accessor.match(name)
        require(
            match is not None and match.groups() == expected,
            f"versioned accessor {name} must parse as {expected}",
        )
    require(
        accessor.match("SteamAPI_SteamNetworkingSockets_SteamAPI_13") is None,
        "an accessor needs a three-digit version",
    )


def test_sdk165_interface_exports():
    dll = (
        ROOT
        / "artifacts/cache/partner-sdk/extracted/1.65/win64/steam_api64.dll"
    )
    if not dll.is_file():
        print("SKIP: SDK 1.65 flat export check needs the extracted partner cache")
        return
    data = dll.read_bytes()
    pe = generate_flat_registry.PE(data)
    flat_export = re.compile(r"^SteamAPI_(ISteam[A-Za-z0-9]+)_([A-Za-z0-9_]+)$")
    total = 0
    decoded = 0
    for name, (_ordinal, rva) in pe.exports().items():
        if not flat_export.match(name):
            continue
        total += 1
        if generate_flat_registry.flat_slot(pe, rva) is not None:
            decoded += 1
    require(
        total >= 900 and decoded == total,
        f"SDK 1.65 flat decode coverage regressed: {decoded}/{total}",
    )
    require(
        generate_flat_registry.client_pin_version(data) == "SteamClient023",
        "SDK 1.65 must pin the newest client version",
    )


def test_partner_sdk_fallback():
    inventory = ROOT / "build/metadata/partner-releases.json"
    root = ROOT / "artifacts/cache/partner-sdk/extracted"
    if not inventory.is_file() or not root.is_dir():
        print("SKIP: partner SDK fallback check needs the extracted partner cache")
        return
    releases = json.loads(inventory.read_text(encoding="utf-8-sig")).get(
        "releases", []
    )
    labels = [str(release["label"]) for release in releases]
    if not labels or not all((root / label).is_dir() for label in labels):
        print("SKIP: partner SDK fallback check needs all extracted releases")
        return
    with tempfile.TemporaryDirectory() as temporary:
        output = Path(temporary) / "FlatSlotRegistry.g.cs"
        require(
            generate_flat_registry.main(
                ["--emit-cs-partner-sdk", str(root), str(output)]
            )
            == 0,
            "partner SDK fallback generation failed",
        )
        text = output.read_text(encoding="utf-8")
        require(
            "partner SDK x64 steam_api64.dll" in text,
            "the fallback must record its partner SDK provenance",
        )
        for pin in (
            "SteamClient017",
            "SteamNetworkingMessages002",
            "SteamNetworkingSockets013",
            "SteamNetworkingUtils004",
            "SteamUserStats011",
            "SteamUserStats012",
            "SteamUserStats013",
            "SteamUGC021",
        ):
            require(
                f'"{pin}"' in text,
                f"partner SDK fallback is missing pin {pin}",
            )
        if (root / "1.65/win32/steam_api.dll").is_file():
            require(
                "x86 releases cross-checked" in text,
                "the fallback must record that partner-SDK x86 tables were checked",
            )
        checked = ROOT / "src/SteamShim.Native/Generated/FlatSlotRegistry.g.cs"
        require(checked.is_file(), "the checked-in fallback table is missing")
        expected = checked.read_text(encoding="utf-8-sig")

        def normalized(value):
            value = re.sub(r"\s+", "", value)
            return re.sub(r",(?=[}\)\]])", "", value)

        require(
            normalized(text) == normalized(expected),
            "checked-in FlatSlotRegistry.g.cs is stale or hand-edited",
        )


def test_partner_sdk_architecture_check():
    inventory = ROOT / "build/metadata/partner-releases.json"
    root = ROOT / "artifacts/cache/partner-sdk/extracted"
    if not inventory.is_file() or not root.is_dir():
        print("SKIP: partner SDK architecture check needs the extracted partner cache")
        return
    releases = json.loads(inventory.read_text(encoding="utf-8-sig")).get(
        "releases", []
    )
    labels = [str(release["label"]) for release in releases]
    if not labels or not all((root / label).is_dir() for label in labels):
        print("SKIP: partner SDK architecture check needs all extracted releases")
        return
    report = generate_flat_registry.compare_partner_sdk_architectures(root, set(labels))
    require(
        report["x64_releases"] > 0 and report["x86_releases"] > 0,
        "both partner-SDK architectures must be present for the cross-check",
    )
    require(
        report["common_methods"] > 0,
        "the x86 and x64 partner SDKs must share decoded method slots",
    )
    require(
        not report["x86_only_groups"],
        f"x86-only pin groups are unproven by x64: {report['x86_only_groups']}",
    )
    require(
        not report["x86_only_methods"],
        f"x86-only vtable slots are unproven by x64: {report['x86_only_methods']}",
    )
    require(
        not report["slot_conflicts"],
        f"x86/x64 slot conflicts: {report['slot_conflicts']}",
    )
    require(
        not report["internal_conflicts"],
        f"partner-SDK internal conflicts: {report['internal_conflicts']}",
    )


def test_inventory_labels_fail_closed():
    original = generate_flat_registry.INVENTORY
    try:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "partner-releases.json"
            generate_flat_registry.INVENTORY = path
            for content in ('{"releases":[{"label":"1.65"},]}', '{"releases":[]}'):
                path.write_text(content, encoding="utf-8")
                try:
                    generate_flat_registry.inventory_labels()
                    raise AssertionError("an unusable inventory must fail closed")
                except ValueError:
                    pass
                require(
                    generate_flat_registry.main(
                        ["--check-partner-sdk-arches", temporary]
                    )
                    == 1,
                    "the generator must report an unusable inventory",
                )
            path.unlink()
            require(
                generate_flat_registry.inventory_labels() is None,
                "a missing inventory keeps the standalone diagnostic path",
            )
            require(
                generate_flat_registry.main(
                    ["--check-partner-sdk-arches", temporary]
                )
                == 1,
                "the labelled architecture mode must fail without an inventory",
            )
            require(
                generate_flat_registry.main(
                    [
                        "--emit-cs-partner-sdk",
                        temporary,
                        str(Path(temporary) / "FlatSlotRegistry.g.cs"),
                    ]
                )
                == 1,
                "the labelled fallback mode must fail without an inventory",
            )
    finally:
        generate_flat_registry.INVENTORY = original


def test_header_slots_match_flat_registry():
    root = ROOT / "artifacts/cache/partner-sdk/extracted"
    labels = generate_flat_registry.inventory_labels()
    if not labels or not all((root / label).is_dir() for label in labels):
        print("SKIP: header-to-flat cross-check needs all extracted releases")
        return
    flat_source = (
        ROOT / "src/SteamShim.Native/Generated/FlatSlotRegistry.g.cs"
    ).read_text(encoding="utf-8-sig")
    flat = {
        (version, name): int(slot)
        for version, name, slot in re.findall(
            r'\("([^"]+)", "([^"]+)"\) => (\d+),',
            flat_source,
        )
    }
    checked = 0
    mismatches = []
    for label in labels:
        directory = root / label
        headers = steam_sdk.discover_headers(directory)
        if not headers:
            continue
        warnings = []
        parsed = steam_sdk.parse_headers(label, directory, headers, warnings)
        for entry in parsed["interfaces"].values():
            version = entry["versionString"]
            for method in steam_sdk.assign_vtable_slots(entry["methods"]):
                if method.get("destructor"):
                    continue
                key = (version, method["name"])
                if key not in flat:
                    continue
                checked += 1
                if flat[key] != method["slot"]:
                    mismatches.append(
                        (label, version, method["name"], method["slot"], flat[key])
                    )
    require(
        checked > 0 and not mismatches,
        f"header-derived vtable slots disagree with the flat table: "
        f"checked {checked}, mismatches {mismatches[:10]}",
    )


def main():
    test_flat_slots()
    test_flat_slots_x86()
    test_client_pin_version()
    test_versioned_accessors()
    test_sdk165_interface_exports()
    test_partner_sdk_fallback()
    test_partner_sdk_architecture_check()
    test_header_slots_match_flat_registry()
    test_inventory_labels_fail_closed()
    print("PASS: flat-registry thunk decoding and SteamClient pin checks")


if __name__ == "__main__":
    main()
