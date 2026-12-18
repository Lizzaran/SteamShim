"""Dependency-free, independent checks of final PE exports and x64 unwind data."""

import json
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from finalize_pe import PE

path = Path(sys.argv[1])
pe = PE(bytearray(path.read_bytes()))
expected = json.loads(
    (Path(__file__).resolve().parents[2] / "build/metadata/original-exports.json").read_text()
)
exports = pe.exports()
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
for entry in expected:
    assert entry["name"] in exports, entry["name"]
    ordinal, rva = exports[entry["name"]]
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
if len(sys.argv) > 2:
    source = PE(bytearray(Path(sys.argv[2]).read_bytes()))
    sr, ss = source.directory(3)
    before = list(struct.iter_unpack("<III", source.data[source.off(sr) : source.off(sr) + ss]))
    after = set(struct.iter_unpack("<III", pe.data[pe.off(exception) : pe.off(exception) + size]))
    assert all(entry in after for entry in before), "NativeAOT unwind entry was lost"
    # One unwind frame per forwarder thunk + exactly one bootstrap frame. The
    # forwarder count is COMPUTED from the source: original-export names the
    # raw NativeAOT DLL does not export itself. The historical hardcoded 38
    # broke when the legacy flat API began exporting the Steam_* names
    # natively - most originals need no forwarder at all anymore.
    source_exports = source.exports()
    forwarders = sum(1 for entry in expected if entry["name"] not in source_exports)
    delta = len(after) - len(before)
    assert delta == forwarders + 1, (
        f"Expected {forwarders} forwarder frames and one bootstrap frame, got {delta}"
    )
    assert pe.directory(12) == source.directory(12), "Original IAT directory must be preserved"
assert pe.directory(14) == (0, 0), "Expected native code without a CLR header"
report = {
    "original_exports": len(expected),
    "total_exports": len(exports),
    "x64_unwind_entries": size // 12,
    "passed": True,
}
print(json.dumps(report, indent=2))
