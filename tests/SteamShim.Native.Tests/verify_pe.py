"""Dependency-free, independent checks of final PE exports and x64 unwind data."""

import argparse
import json
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/internal"))
from pe_image import PE

# Public control exports stay callable by ordinal while their names ( product
# markers ) are hidden from the export name table. Keep in sync with
# tools/internal/finalize_pe.py, the loader, the demo checks and the native tests.
PINNED_ORDINALS = {
    "SteamShim": 8,
    "SteamShim_Attach": 50,
    "SteamShim_BootstrapWorker": 51,
    "SteamShim_Initialize": 52,
    "SteamShim_LastError": 53,
    "SteamShim_ResolveExport": 54,
    "SteamShim_WrapInterface": 55,
}
HIDDEN_EXPORTS = frozenset(PINNED_ORDINALS) | {"DotNetRuntimeContractDescriptor"}
EXPECTED_NAMED_EXPORTS = 50

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("image", type=Path, help="finalized shim image")
parser.add_argument(
    "source",
    type=Path,
    nargs="?",
    help="raw NativeAOT image the finalized image was built from",
)
parser.add_argument(
    "--configuration",
    choices=("Debug", "Release"),
    default="Release",
    help="build configuration of the raw NativeAOT image",
)
arguments = parser.parse_args()

path = arguments.image
pe = PE(bytearray(path.read_bytes()))
expected = json.loads(
    (Path(__file__).resolve().parents[2] / "build/metadata/original-exports.json").read_text()
)
exports = pe.exports()
ordinals = pe.export_ordinals()
for removed in (
    "SHIM_LoadLibraryW",
    "SHIM_LoadLibraryExW",
    "SHIM_LoadLibraryA",
    "SHIM_LoadLibraryExA",
    "SHIM_RegGetValueW",
    "SHIM_RegGetValueA",
    "SHIM_RegQueryValueExW",
    "SHIM_RegQueryValueExA",
):
    assert removed not in exports, f"Internal hook export must stay private: {removed}"
# Every shim-contract and NativeAOT marker name is ordinal-only now.
for marker in sorted(HIDDEN_EXPORTS):
    assert marker not in exports, f"Marker export name must stay hidden: {marker}"
for name in exports:
    lowered = name.lower()
    assert not (
        lowered.startswith("steamshim")
        or lowered.startswith("shim_")
        or lowered == "dotnetruntimecontractdescriptor"
    ), f"Marker export name is visible: {name}"
assert len(exports) == EXPECTED_NAMED_EXPORTS, (
    f"Expected {EXPECTED_NAMED_EXPORTS} named exports, got {len(exports)}"
)
export_rva, export_size = pe.directory(0)
for name, ordinal in PINNED_ORDINALS.items():
    address = ordinals.get(ordinal)
    assert address, f"Pinned ordinal {ordinal} ({name}) is missing from the EAT"
    assert not (export_rva <= address < export_rva + export_size), (
        f"Pinned ordinal {ordinal} ({name}) must not be a forwarder"
    )
for entry in expected:
    name = entry["name"]
    if name in HIDDEN_EXPORTS:
        # The historical SteamShim factory keeps its original ABI ordinal 8.
        assert name == "SteamShim" and entry["ordinal"] == PINNED_ORDINALS[name], entry
        assert ordinals.get(entry["ordinal"]), entry
        continue
    assert name in exports, name
    ordinal, rva = exports[name]
    assert ordinal == entry["ordinal"], entry
    assert pe.data[pe.off(rva)] != 0, entry
exception, size = pe.directory(3)
assert size % 12 == 0
last = 0
for i in range(size // 12):
    begin, end, unwind = struct.unpack_from("<III", pe.data, pe.off(exception) + i * 12)
    # NativeAOT/MSVC emit both V1 and V2 records; retain both verbatim.
    assert begin >= last and begin < end and pe.data[pe.off(unwind)] & 7 in (1, 2), (
        i,
        begin,
        end,
        unwind,
    )
    last = begin
if arguments.source is not None:
    source = PE(bytearray(arguments.source.read_bytes()))
    source_exports = source.exports()
    # The debugger contract export is a product-identifying marker. Release
    # publishes without managed-debugger support and must not carry it; Debug
    # keeps it for local diagnosis. finalize_pe hides it from the name table in
    # both configurations.
    if arguments.configuration == "Release":
        assert "DotNetRuntimeContractDescriptor" not in source_exports, (
            "NativeAOT must be published with DebuggerSupport=false ( Release )"
        )
    for name, ordinal in PINNED_ORDINALS.items():
        assert name in source_exports, name
        assert ordinals[ordinal] == source_exports[name][1], (
            f"Pinned ordinal {ordinal} does not point at the NativeAOT {name} body"
        )
    sr, ss = source.directory(3)
    before = list(struct.iter_unpack("<III", source.data[source.off(sr) : source.off(sr) + ss]))
    after = set(struct.iter_unpack("<III", pe.data[pe.off(exception) : pe.off(exception) + size]))
    assert all(entry in after for entry in before), "NativeAOT unwind entry was lost"
    # One unwind frame per forwarder thunk + exactly one bootstrap frame. The
    # forwarder count is COMPUTED from the source: original-export names the
    # raw NativeAOT DLL does not export itself. The historical hardcoded 38
    # broke when the legacy flat API began exporting the Steam_* names
    # natively - most originals need no forwarder at all anymore.
    forwarders = sum(1 for entry in expected if entry["name"] not in source_exports)
    delta = len(after) - len(before)
    assert delta == forwarders + 1, (
        f"Expected {forwarders} forwarder frames and one bootstrap frame, got {delta}"
    )
    assert pe.directory(12) == source.directory(12), "Original IAT directory must be preserved"
assert pe.directory(14) == (0, 0), "Expected native code without a CLR header"
report = {
    "configuration": arguments.configuration,
    "original_exports": len(expected),
    "total_exports": len(exports),
    "source_debugger_contract": (
        "DotNetRuntimeContractDescriptor" in source_exports
        if arguments.source is not None
        else None
    ),
    "pinned_ordinals": PINNED_ORDINALS,
    "x64_unwind_entries": size // 12,
    "passed": True,
}
print(json.dumps(report, indent=2))
