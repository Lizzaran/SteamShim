"""Hide the Overlay host-API export names and pin their ordinals.

The raw NativeAOT Overlay image exposes seven neutral ``OverlayRuntime_*``
exports. Release images keep the export address table (EAT) entries but omit
the names from the PE export name table, so consumers resolve the API by the
pinned ordinals below. ``tests/SteamShim.Overlay.Tests/verify_overlay_exports.py``
independently checks the final image.

The raw export set depends on the build configuration: Debug NativeAOT images
also export the debugger contract marker ( ``DotNetRuntimeContractDescriptor`` ).
Release images must not contain it. The marker is never exposed by the final
image in either configuration; only the pinned overlay ordinals remain.

Works for both x64 (PE32+) and x86 (PE32).
"""

import argparse
import json
import struct
from pathlib import Path

from pe_image import PE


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

DEBUG_ONLY_EXPORTS = frozenset({"DotNetRuntimeContractDescriptor"})


def finalize(source, destination, configuration="Release"):
    if configuration not in ("Debug", "Release"):
        raise ValueError(f"Unsupported build configuration {configuration!r}.")
    data = bytearray(source.read_bytes())
    p = PE(data)
    exports = p.exports()
    expected = set(PINNED_ORDINALS)
    allowed_extra = (
        set(DEBUG_ONLY_EXPORTS) if configuration == "Debug" else set()
    )
    missing = sorted(expected - set(exports))
    unexpected = sorted(set(exports) - expected - allowed_extra)
    if missing or unexpected:
        raise ValueError(
            f"Overlay export set mismatch (missing={missing}, unexpected={unexpected})."
        )
    extra_names = sorted(set(exports) - expected)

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
    exported_ordinals = {
        ordinal for ordinal, _address in exports.values()
    }
    if set(old_ordinals) != exported_ordinals:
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
        "configuration": configuration,
        "removed_exports": extra_names,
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
    parser.add_argument(
        "--configuration",
        choices=("Debug", "Release"),
        default="Release",
        help="Build configuration the source image was published with",
    )
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    finalize(args.source, args.destination, args.configuration)


if __name__ == "__main__":
    main()
