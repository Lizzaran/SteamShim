"""Verify a finalized Overlay image exposes its API by ordinal only."""

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/internal"))
from finalize_overlay import PINNED_ORDINALS
from pe_image import PE

path = Path(sys.argv[1])
pe = PE(bytearray(path.read_bytes()))
exports = pe.exports()
ordinals = pe.export_ordinals()
assert not exports, f"Overlay export names must stay hidden: {sorted(exports)}"
assert set(ordinals) == set(PINNED_ORDINALS.values()), (
    f"Unexpected overlay ordinals: {sorted(ordinals)}"
)
export_rva, export_size = pe.directory(0)
for name, ordinal in PINNED_ORDINALS.items():
    address = ordinals.get(ordinal)
    assert address, f"Pinned ordinal {ordinal} ({name}) is missing from the EAT"
    assert not (export_rva <= address < export_rva + export_size), (
        f"Pinned ordinal {ordinal} ({name}) must not be a forwarder"
    )
report = {
    "bits": pe.bits,
    "export_names": len(exports),
    "export_functions": len(ordinals),
    "pinned_ordinals": {
        name: ordinal
        for name, ordinal in sorted(PINNED_ORDINALS.items(), key=lambda item: item[1])
    },
    "passed": True,
}
print(json.dumps(report, indent=2))
