"""Load the curated catalog and automatically imported interface versions.

The base catalog ( build/metadata/steam-methods.json ) keeps its hand-audited
RVA/slot evidence and overload corrections. Imported versions live in a
separate, regenerable file ( build/metadata/imported-methods.json ). Neither
evidence tool has to import tools/internal/generate.py to read or update them.
"""

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
BASE_PATH = ROOT / "build/metadata/steam-methods.json"
IMPORTED_PATH = ROOT / "build/metadata/imported-methods.json"
IMPORTED_SCHEMA = "steamshim.imported-methods/1"


def family_of(interface):
    return re.sub(r"\d+$", "", interface)


def apply_base_overload_fixes(methods):
    """Reverse same-name base signatures into MSVC vtable order.

    Imported methods are already emitted in vtable order by
    tools/internal/steam_sdk.py and therefore must not go through this correction.
    """
    fixes = []
    interfaces = {}
    for method in methods:
        interfaces.setdefault(method["interface"], []).append(method)
    for interface, interface_methods in interfaces.items():
        names = {}
        for method in interface_methods:
            names.setdefault(method["method"], []).append(method)
        for group in names.values():
            if len(group) <= 1:
                continue
            signatures = [method["signature"] for method in group][::-1]
            for method, signature in zip(group, signatures):
                if method["signature"] != signature:
                    fixes.append(
                        {
                            "interface": interface,
                            "slot": method["slot"],
                            "rva": method["rva"],
                            "supplied_signature": method["signature"],
                            "msvc_signature": signature,
                        }
                    )
                method["signature"] = signature
    return fixes


def load_base_methods(path=BASE_PATH):
    methods = json.loads(path.read_text(encoding="utf-8-sig"))
    fixes = apply_base_overload_fixes(methods)
    return methods, fixes


def load_imported_document(path=IMPORTED_PATH):
    if not path.exists():
        return {
            "schema": IMPORTED_SCHEMA,
            "sources": [],
            "interfaces": {},
            "appends": {},
        }
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if data.get("schema") != IMPORTED_SCHEMA:
        raise ValueError(f"{path}: unsupported schema {data.get('schema')!r}")
    data.setdefault("appends", {})
    return data


def imported_interface_methods(interface_id, entry, source_label=None):
    methods = []
    for method in entry.get("methods", []):
        methods.append(
            {
                "interface": interface_id,
                "version_string": entry["versionString"],
                "slot": method["slot"],
                "method": method["method"],
                "signature": method["signature"],
                "rva": "imported",
                "classification": method.get("classification", "direct_forwarder"),
                "imported": True,
                "handlerReuse": bool(method.get("handlerReuse")),
                "handlerSource": method.get("handlerSource"),
                "sourceLabel": method.get("sourceLabel", source_label),
                "slotCount": entry.get("slotCount", 0),
            }
        )
    return methods


def appended_interface_methods(interface_id, entry):
    """Appended methods for a version that already exists in the base catalog."""
    methods = []
    for method in entry.get("methods", []):
        methods.append(
            {
                "interface": interface_id,
                "version_string": entry["versionString"],
                "slot": method["slot"],
                "method": method["method"],
                "signature": method["signature"],
                "rva": "imported",
                "classification": method.get("classification", "direct_forwarder"),
                "imported": True,
                "handlerReuse": bool(method.get("handlerReuse")),
                "handlerSource": method.get("handlerSource"),
                "sourceLabel": method.get("sourceLabel", entry.get("sourceLabel")),
                "appendOnly": True,
                "slotCount": entry.get("slotCount", 0),
            }
        )
    return methods


def flatten_imported(document):
    methods = []
    for interface_id, entry in document.get("interfaces", {}).items():
        methods.extend(
            imported_interface_methods(
                interface_id, entry, entry.get("sourceLabel")
            )
        )
    for interface_id, entry in document.get("appends", {}).items():
        methods.extend(appended_interface_methods(interface_id, entry))
    return methods


def load_all_methods():
    base, fixes = load_base_methods()
    imported = flatten_imported(load_imported_document())
    return base + imported, fixes
