#!/usr/bin/env python3
"""Import interface versions from an SDK header directory.

Vtable slots are derived from the header declaration order ( MSVC reverses
same-name overload groups ). For every method whose normalized C++ signature
already has a curated handler in the base catalog ( or in an earlier imported
version ), that handler is reused by stable name and signature. New methods
without an audited handler are emitted as direct forwarders; they never inherit
semantics from a merely similar method name. New families are reported but not
imported by default because the runtime already passes unknown families
through unchanged. ``--include-history`` also admits older, still missing
interface versions (otherwise covered only by the runtime's dynamic tables),
so an archived SDK series can fill the historical catalog. Versions whose
declarations cannot be classified are left to the dynamic tables and reported
instead of producing an unsafe partial vtable.

The result is written to build/metadata/imported-methods.json, separate from
the hand-audited base catalog.
"""

import argparse
import json
import re
from pathlib import Path

import steam_abi
import steam_catalog
import steam_sdk
import steam_sources


def discover_headers(directory):
    return steam_sources.discover_headers(directory, f"SDK directory {directory}")


def known_handler_index(base_methods, imported_document, replaced_interfaces):
    """Index curated custom handlers by ( family, signature identity )."""
    index = {}

    def add(method, source):
        if method.get("classification") != "custom_or_adapted":
            return
        key = (
            steam_catalog.family_of(method["interface"]),
            steam_abi.signature_identity(method["signature"], method["method"]),
        )
        index.setdefault(key, source)

    for method in base_methods:
        add(
            method,
            {
                "interface": method["interface"],
                "slot": method["slot"],
                "method": method["method"],
                "classification": method["classification"],
            },
        )

    for interface_id, entry in imported_document.get("interfaces", {}).items():
        if interface_id in replaced_interfaces:
            continue
        for method in entry.get("methods", []):
            flattened = {
                "interface": interface_id,
                "classification": method.get("classification", "direct_forwarder"),
                "signature": method["signature"],
                "method": method["method"],
            }
            if not method.get("handlerReuse"):
                continue
            add(
                flattened,
                {
                    "interface": interface_id,
                    "slot": method["slot"],
                    "method": method["method"],
                    "classification": method["classification"],
                },
            )
    return index


def classify_methods(interface_id, entry, handler_index):
    """Return imported method records in vtable order."""
    methods = []
    direct = 0
    reused = 0
    for method in steam_sdk.assign_vtable_slots(entry["methods"]):
        if "parseError" in method:
            raise ValueError(
                f"{interface_id} {method['name']}: cannot classify: "
                f"{method['parseError']}"
            )
        identity = (
            steam_catalog.family_of(interface_id),
            steam_abi.signature_identity(method["signature"], method["name"]),
        )
        source = handler_index.get(identity)
        record = {
            "slot": method["slot"],
            "method": method["name"],
            "signature": method["signature"],
            "classification": "direct_forwarder",
            "handlerReuse": False,
        }
        if source is not None:
            record["classification"] = "custom_or_adapted"
            record["handlerReuse"] = True
            record["handlerSource"] = source
            reused += 1
        else:
            direct += 1
        methods.append(record)
    return methods, direct, reused


def trailing_version(interface_id):
    match = re.search(r"(\d+)$", interface_id)
    return int(match.group(1)) if match else 0


def sort_interfaces(interfaces):
    return dict(
        sorted(
            interfaces.items(),
            key=lambda item: (
                steam_catalog.family_of(item[0]),
                trailing_version(item[0]),
                item[0],
            ),
        )
    )


def merge_import(
    *,
    base_methods,
    imported_document,
    parsed,
    label,
    include_new_families=False,
    include_history=False,
):
    """Merge one parsed SDK snapshot into an imported catalog document."""
    base_ids = {method["interface"] for method in base_methods}
    base_families = {
        steam_catalog.family_of(method["interface"]) for method in base_methods
    }
    existing = imported_document.get("interfaces", {})
    existing_ids = set(existing)
    existing_families = {steam_catalog.family_of(interface) for interface in existing_ids}
    known_families = base_families | existing_families

    def highest_known(family):
        versions = [trailing_version(base_id) for base_id in base_ids if steam_catalog.family_of(base_id) == family]
        versions += [trailing_version(interface_id) for interface_id in existing_ids if steam_catalog.family_of(interface_id) == family]
        return max(versions, default=0)

    replaced_interfaces = set()
    importable = []
    observations = []
    for interface_id, entry in parsed["interfaces"].items():
        family = steam_catalog.family_of(interface_id)
        if interface_id in base_ids:
            observations.append(
                {
                    "label": label,
                    "interface": interface_id,
                    "reason": "already_in_base_catalog",
                }
            )
            continue
        if family not in known_families and not include_new_families:
            observations.append(
                {
                    "label": label,
                    "interface": interface_id,
                    "reason": "new_family_not_imported",
                }
            )
            continue
        unclassified = [
            method for method in entry["methods"] if "parseError" in method
        ]
        if unclassified and include_history:
            observations.append(
                {
                    "label": label,
                    "interface": interface_id,
                    "reason": "unclassified_methods_not_imported",
                    "methods": [method["name"] for method in unclassified],
                }
            )
            continue
        if (
            not include_history
            and interface_id not in existing_ids
            and entry["versionNumber"] <= highest_known(family)
        ):
            observations.append(
                {
                    "label": label,
                    "interface": interface_id,
                    "reason": "not_newer_than_known_catalog",
                }
            )
            continue
        importable.append((interface_id, entry))
        replaced_interfaces.add(interface_id)

    handler_index = known_handler_index(
        base_methods, imported_document, replaced_interfaces
    )
    new_interfaces = {}
    imported_methods = 0
    reused_methods = 0
    direct_methods = 0
    for interface_id, entry in importable:
        methods, direct, reused = classify_methods(interface_id, entry, handler_index)
        new_interfaces[interface_id] = {
            "family": entry["family"],
            "versionString": entry["versionString"],
            "versionNumber": entry["versionNumber"],
            "sourceLabel": label,
            "slotEvidence": "header-declaration-order+msvc-overload-reversal",
            "methods": methods,
        }
        imported_methods += len(methods)
        reused_methods += reused
        direct_methods += direct
        observations.append(
            {
                "label": label,
                "interface": interface_id,
                "reason": "imported",
                "methods": len(methods),
                "handlerReuse": reused,
                "directForwarders": direct,
            }
        )

    # A label is authoritative for the header snapshot it describes: replace
    # its old source/observations and drop interfaces it no longer contains.
    interfaces = {
        interface_id: entry
        for interface_id, entry in existing.items()
        if entry.get("sourceLabel") != label
    }
    interfaces.update(new_interfaces)
    sources = [
        source
        for source in imported_document.get("sources", [])
        if source.get("label") != label
    ]
    sources.append(
        {
            "label": label,
            "headers": parsed.get("files", {}),
            "interfaces": sorted(new_interfaces),
        }
    )
    old_observations = [
        observation
        for observation in imported_document.get("observations", [])
        if observation.get("label") != label
    ]

    document = {
        "schema": steam_catalog.IMPORTED_SCHEMA,
        "generatedBy": "tools/internal/import_catalog.py",
        "note": (
            "Generated interface versions. Kept separate from the curated base "
            "catalog; edit the importer or base evidence, not this file."
        ),
        "sources": sorted(sources, key=lambda source: source["label"]),
        "interfaces": sort_interfaces(interfaces),
        "observations": sorted(
            old_observations + observations,
            key=lambda item: (item["label"], item["interface"], item["reason"]),
        ),
    }
    summary = {
        "importedInterfaces": len(new_interfaces),
        "importedMethods": imported_methods,
        "handlerReuse": reused_methods,
        "directForwarders": direct_methods,
        "observations": len(observations),
    }
    return document, summary


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sdk", type=Path, required=True, help="SDK directory with isteam*.h headers")
    parser.add_argument("--label", default=None, help="Snapshot label (default: directory name)")
    parser.add_argument(
        "--base",
        type=Path,
        default=steam_catalog.BASE_PATH,
        help="Curated base catalog (default: build/metadata/steam-methods.json)",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=steam_catalog.IMPORTED_PATH,
        help="Imported catalog output",
    )
    parser.add_argument(
        "--include-new-families",
        action="store_true",
        help="Also emit direct-forwarder catalog entries for previously unknown families",
    )
    parser.add_argument(
        "--include-history",
        action="store_true",
        help=(
            "Also emit missing interface versions older than the newest known "
            "version of a family; versions with unclassified declarations are "
            "reported and left to the runtime's dynamic tables"
        ),
    )
    parser.add_argument(
        "--baseline-only",
        action="store_true",
        help=(
            "Parse only headers named by the tracked baseline in "
            "build/metadata/sdk-sources.json; older SDKs may omit some of them"
        ),
    )
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)

    label = args.label or args.sdk.name
    if args.baseline_only:
        manifest = steam_sources.load_manifest(
            steam_catalog.ROOT / "build/metadata/sdk-sources.json"
        )
        headers = steam_sources.present_headers(args.sdk, manifest["headers"])
    else:
        headers = discover_headers(args.sdk)
    if not headers:
        raise SystemExit(f"{args.sdk}: no isteam*.h headers found")

    base, _ = steam_catalog.load_base_methods(args.base)
    existing = steam_catalog.load_imported_document(args.output)
    warnings = []
    parsed = steam_sdk.parse_headers(label, args.sdk, headers, warnings)
    if warnings:
        for warning in warnings:
            print("WARN:", warning)

    document, summary = merge_import(
        base_methods=base,
        imported_document=existing,
        parsed=parsed,
        label=label,
        include_new_families=args.include_new_families,
        include_history=args.include_history,
    )
    if not args.dry_run:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        steam_sources.atomic_write_bytes(
            args.output,
            (
                json.dumps(document, indent=2, ensure_ascii=False) + "\n"
            ).encode("utf-8"),
        )
    print(
        f"{'Would import' if args.dry_run else 'Imported'} from {label}: "
        f"{summary['importedInterfaces']} interface versions, "
        f"{summary['importedMethods']} methods "
        f"({summary['handlerReuse']} reused handlers, "
        f"{summary['directForwarders']} direct forwarders)."
    )
    for observation in document["observations"]:
        if observation["label"] == label and observation["reason"] != "imported":
            print(
                f"NOTE: {observation['interface']}: {observation['reason']}"
            )


if __name__ == "__main__":
    main()
