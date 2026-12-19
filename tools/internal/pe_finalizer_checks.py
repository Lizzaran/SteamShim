#!/usr/bin/env python3
"""Checks for the PE export finalizers across build configurations.

The overlay host ABI is ordinal-only: raw NativeAOT images expose the seven
``OverlayRuntime_*`` exports and Debug images additionally expose the
debugger contract marker. The finalizer must pin the seven ordinals in both
configurations, remove the marker, and reject it in a Release image.
"""

import contextlib
import io
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import finalize_overlay  # noqa: E402
from pe_image import PE  # noqa: E402


NAMES = [
    "OverlayRuntime_CheckInstallation",
    "OverlayRuntime_GetLastError",
    "OverlayRuntime_Initialize",
    "OverlayRuntime_IsEnabled",
    "OverlayRuntime_SetAuthenticatedClient",
    "OverlayRuntime_Shutdown",
    "OverlayRuntime_StartRenderer",
]
DEBUG_MARKER = "DotNetRuntimeContractDescriptor"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def build_image(export_names):
    """Return a minimal PE32+ image with named exports in ordinal order."""
    count = len(export_names)
    blob = bytearray(0x1000)
    addresses = {
        name: 0x1800 + index * 0x10 for index, name in enumerate(export_names)
    }
    offset = 0x28
    eat = offset
    offset += count * 4
    offset = (offset + 3) & ~3
    name_pointers = offset
    offset += count * 4
    offset = (offset + 1) & ~1
    name_ordinals = offset
    offset += count * 2
    offset = (offset + 3) & ~3
    name_rvas = {}
    for name in export_names:
        name_rvas[name] = 0x1000 + offset
        encoded = name.encode("ascii") + b"\0"
        blob[offset : offset + len(encoded)] = encoded
        offset += len(encoded)
    dll_rva = 0x1000 + offset
    encoded = b"SteamShim.Overlay.dll\0"
    blob[offset : offset + len(encoded)] = encoded
    for index, name in enumerate(export_names):
        struct.pack_into("<I", blob, eat + index * 4, addresses[name])
        struct.pack_into(
            "<I", blob, name_pointers + index * 4, name_rvas[name]
        )
        struct.pack_into("<H", blob, name_ordinals + index * 2, index)
    struct.pack_into(
        "<IIHHIIIIIII",
        blob,
        0,
        0,
        0,
        0,
        0,
        dll_rva,
        1,
        count,
        count,
        0x1000 + eat,
        0x1000 + name_pointers,
        0x1000 + name_ordinals,
    )

    data = bytearray(0x1200)
    struct.pack_into("<I", data, 0x3C, 0x80)
    data[0x80:0x84] = b"PE\0\0"
    coff = 0x84
    struct.pack_into(
        "<HHIIIHH", data, coff, 0x8664, 1, 0, 0, 0, 0xF0, 0x2022
    )
    optional = coff + 20
    struct.pack_into("<H", data, optional, 0x20B)
    struct.pack_into("<I", data, optional + 32, 0x1000)
    struct.pack_into("<I", data, optional + 36, 0x200)
    struct.pack_into("<I", data, optional + 56, 0x2000)
    struct.pack_into("<I", data, optional + 60, 0x200)
    struct.pack_into("<I", data, optional + 108, 16)
    struct.pack_into("<II", data, optional + 112, 0x1000, 0x100)
    section = optional + 0xF0
    struct.pack_into(
        "<8sIIIIIIHHI",
        data,
        section,
        b".rdata\0\0",
        0x1000,
        0x1000,
        0x1000,
        0x200,
        0,
        0,
        0,
        0,
        0x40000040,
    )
    data[0x200:0x1200] = blob
    return data, addresses


def finalize(export_names, configuration):
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        source = root / "raw.dll"
        destination = root / "final.dll"
        data, addresses = build_image(export_names)
        source.write_bytes(data)
        raw = PE(bytearray(data))
        require(
            set(raw.exports()) == set(export_names),
            f"raw export set mismatch: {sorted(raw.exports())}",
        )
        with contextlib.redirect_stdout(io.StringIO()):
            finalize_overlay.finalize(source, destination, configuration)
        return PE(bytearray(destination.read_bytes())), addresses


def expect_value_error(action, fragment):
    try:
        action()
    except ValueError as error:
        require(fragment in str(error), f"expected {fragment!r} in {error!r}")
        return
    raise AssertionError(f"expected ValueError containing {fragment!r}")


def check_command_line(configuration):
    """Exercise the exact invocation used by the build scripts."""
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        source = root / "raw.dll"
        destination = root / "final.dll"
        names = NAMES + ([DEBUG_MARKER] if configuration == "Debug" else [])
        data, addresses = build_image(sorted(names))
        source.write_bytes(data)
        result = subprocess.run(
            [
                sys.executable,
                str(Path(__file__).with_name("finalize_overlay.py")),
                str(source),
                str(destination),
                "--configuration",
                configuration,
            ],
            capture_output=True,
            text=True,
        )
        require(
            result.returncode == 0,
            f"{configuration} command line failed: {result.stdout}{result.stderr}",
        )
        check_final(
            PE(bytearray(destination.read_bytes())),
            addresses,
            removed=[DEBUG_MARKER] if configuration == "Debug" else [],
        )


def check_final(final, addresses, removed=()):
    ordinals = final.export_ordinals()
    require(not final.exports(), f"export names remained: {sorted(final.exports())}")
    require(
        set(ordinals) == set(finalize_overlay.PINNED_ORDINALS.values()),
        f"unexpected final ordinals: {sorted(ordinals)}",
    )
    for name, ordinal in finalize_overlay.PINNED_ORDINALS.items():
        require(
            ordinals.get(ordinal) == addresses[name],
            f"ordinal {ordinal} ({name}) points at the wrong body",
        )
    for name in removed:
        require(
            addresses[name] not in ordinals.values(),
            f"removed export {name} is still reachable",
        )


def main():
    check_command_line("Release")
    check_command_line("Debug")

    release, addresses = finalize(NAMES, "Release")
    check_final(release, addresses)

    # NativeAOT orders its exports by name, so the debug marker takes the
    # first ordinal and shifts the seven overlay exports by one.
    debug_names = sorted([DEBUG_MARKER] + NAMES)
    debug, addresses = finalize(debug_names, "Debug")
    check_final(debug, addresses, removed=[DEBUG_MARKER])

    # The marker is not required to be first; its removal must still leave
    # the pinned ordinal mapping intact.
    trailing, addresses = finalize(NAMES + [DEBUG_MARKER], "Debug")
    check_final(trailing, addresses, removed=[DEBUG_MARKER])

    expect_value_error(
        lambda: finalize(debug_names, "Release"),
        DEBUG_MARKER,
    )
    expect_value_error(
        lambda: finalize(sorted(NAMES + ["OverlayRuntime_Extra"]), "Debug"),
        "unexpected",
    )
    expect_value_error(
        lambda: finalize(NAMES, "Profile"),
        "Unsupported build configuration",
    )
    print("PASS: overlay PE finalizer configuration and ordinal checks")


if __name__ == "__main__":
    main()
