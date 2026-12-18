#!/usr/bin/env python3
"""Derive ABI evidence from archived Steamworks SDK headers.

The archive is expected to contain one directory per SDK snapshot with the
public Steam headers ( or, with --download, the snapshots named in
build/metadata/sdk-sources.json are fetched from their recorded commits ).

The output records the method signatures of every interface version found in
those headers, the data layout fingerprint of the Steam structs/classes used
by catalog adapters, and a lower bound for each catalog ABI gate: any archived
older interface version that lacks the catalog ABI or the required struct
layout makes the gate at least that version + 1. The generator merges these
bounds with its curated gates using max(), so an import can only tighten a
gate, never weaken it. The curated gates and RVA evidence remain the authority
where the header archive has no declaration-level evidence.
"""

import argparse
import concurrent.futures
import json
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import steam_abi  # noqa: E402
import steam_catalog  # noqa: E402
import steam_sdk  # noqa: E402

MANIFEST = ROOT / "build/metadata/sdk-sources.json"
OUTPUT = ROOT / "build/metadata/abi-history.json"
CACHE = ROOT / "artifacts/sdk-headers"
STRUCT_TARGETS = ROOT / "build/metadata/struct-targets.json"
SCHEMA = "steamshim.abi-history/2"


def parse_snapshot(label, directory, header_names, warnings):
    return steam_sdk.parse_headers(label, directory, header_names, warnings)


def load_manifest(path):
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if data.get("schema") != "steamshim.sdk-sources/1":
        raise ValueError(f"{path}: unsupported schema {data.get('schema')!r}")
    for snapshot in data.get("snapshots", []):
        if not isinstance(snapshot.get("label"), str) or not snapshot["label"]:
            raise ValueError(f"{path}: snapshot without a label: {snapshot!r}")
        if snapshot.get("local"):
            if snapshot.get("local") is not True:
                raise ValueError(
                    f"{path}: local snapshot {snapshot['label']!r} has an invalid flag"
                )
        elif not isinstance(snapshot.get("commit"), str) or not snapshot["commit"]:
            raise ValueError(
                f"{path}: archive snapshot {snapshot['label']!r} has no commit"
            )
    return data


def raw_header_url(manifest, snapshot, name):
    repository = manifest["repository"].removeprefix("https://github.com/").strip("/")
    return (
        f"https://raw.githubusercontent.com/{repository}/{snapshot['commit']}/"
        f"{manifest['headerDirectory'].strip('/')}/{name}"
    )


def download_headers(manifest, cache, warnings):
    jobs = []
    for snapshot in manifest["snapshots"]:
        if snapshot.get("local"):
            continue
        label = snapshot["label"]
        for name in manifest["headers"]:
            target = cache / label / name
            if target.exists() and target.stat().st_size > 0:
                continue
            jobs.append((snapshot, name, target))

    def fetch(job):
        snapshot, name, target = job
        url = raw_header_url(manifest, snapshot, name)
        try:
            with urllib.request.urlopen(url, timeout=60) as response:
                data = response.read()
        except urllib.error.HTTPError as error:
            if error.code == 404:
                return f"{snapshot['label']}: {name} not present at source commit"
            raise
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        return None

    if not jobs:
        return
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        for message in pool.map(fetch, jobs):
            if message:
                warnings.append(message)


def find_header(directory, name):
    return next(
        (path for path in directory.rglob(name) if path.is_file()),
        None,
    )


def load_struct_targets(path, warnings):
    """Load the curated methods whose handlers read/write a struct layout."""
    targets = {}
    records = []
    if not path.exists():
        warnings.append(f"{path}: struct layout targets are missing")
        return targets, records
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if data.get("schema") != "steamshim.struct-targets/1":
        raise ValueError(f"{path}: unsupported schema {data.get('schema')!r}")
    for target in data.get("targets", []):
        name = target.get("name")
        methods = target.get("methods", [])
        reason = target.get("reason", "")
        if not isinstance(name, str) or not isinstance(methods, list):
            raise ValueError(f"{path}: incomplete struct target {target!r}")
        records.append({"name": name, "reason": reason, "methods": methods})
        for method in methods:
            interface = method.get("interface")
            slot = method.get("slot")
            if not isinstance(interface, str) or not isinstance(slot, int):
                raise ValueError(
                    f"{path}: incomplete struct target method {method!r} for {name}"
                )
            targets.setdefault((interface, slot), set()).add(name)
    return targets, records


def latest_snapshot_label(interfaces, family, interface_id):
    entry = interfaces.get(family, {}).get(interface_id)
    if entry is None or not entry.get("evidence"):
        return None
    return entry["evidence"][-1]


def layout_closure_names(layouts, names):
    """Return the requested layout types plus their transitive named fields."""
    pending = list(names)
    found = set()
    while pending:
        name = pending.pop()
        if name in found or name not in layouts:
            continue
        found.add(name)
        record = layouts[name]
        for dependency in record.get("dependencies", []):
            if dependency in layouts and dependency not in found:
                pending.append(dependency)
    return found


def struct_dependencies_for_method(
    method, layout_types, manual_targets
):
    """Describe the layout types referenced by an adapter method.

    By-value structs affect the calling convention. Pointer-only structs are
    recorded as evidence, and become gating dependencies only when a curated
    target marks that handler as reading or writing the pointed-to layout.
    """
    if method.get("classification") == "direct_forwarder":
        return []
    return_type, parameter_types = steam_abi.signature_types(
        method["signature"], method["method"]
    )
    dependencies = {}
    for type_text in (return_type, *parameter_types):
        for struct in layout_types:
            if not re.search(r"\b" + re.escape(struct) + r"\b", type_text):
                continue
            by_value = "*" not in type_text and "&" not in type_text
            dependency = dependencies.setdefault(
                struct,
                {
                    "name": struct,
                    "byValue": False,
                    "layoutSensitive": False,
                    "manual": False,
                },
            )
            dependency["byValue"] = dependency["byValue"] or by_value
    for struct in manual_targets:
        dependency = dependencies.setdefault(
            struct,
            {
                "name": struct,
                "byValue": False,
                "layoutSensitive": False,
                "manual": False,
            },
        )
        dependency["manual"] = True
    result = []
    for name in sorted(dependencies):
        dependency = dependencies[name]
        dependency["layoutSensitive"] = dependency["byValue"] or dependency["manual"]
        result.append(dependency)
    return result


def write_layout_evidence(snapshot_results, tracked):
    output = {}
    for label, result in snapshot_results.items():
        selected = {}
        layouts = result.get("layouts", {})
        for name in sorted(layout_closure_names(layouts, tracked)):
            if name not in layouts:
                continue
            record = layouts[name]
            selected[name] = {
                "kind": record["kind"],
                "header": record["header"],
                "pack": record["pack"],
                "members": record["members"],
                "dependencies": record["dependencies"],
                "hash": record["hash"],
            }
        if selected:
            output[label] = selected
    return output


def profile_key(method):
    if "returns" not in method:
        return None
    return (
        method["returns"],
        tuple(method["arguments"]),
        bool(method["hiddenReturn"]),
    )


def profile_from_catalog(method):
    returns, arguments, hidden = steam_abi.parse(method)
    return (returns, tuple(arguments), bool(hidden))


def history_matches(history_methods, name, profile):
    for method in history_methods:
        if method.get("name") != name:
            continue
        if profile_key(method) == profile:
            return True
    return False


def derive_catalog_gates(interfaces, warnings, snapshot_results, struct_dependencies):
    derived = {}
    catalog_methods, _ = steam_catalog.load_all_methods()
    emitted_warnings = set(warnings)

    def warn(message):
        if message not in emitted_warnings:
            emitted_warnings.add(message)
            warnings.append(message)

    for method in catalog_methods:
        interface = method["interface"]
        family_match = re.match(r"^(.*?)(\d+)$", interface)
        if not family_match:
            warnings.append(f"catalog interface {interface} has no trailing version")
            continue
        family = family_match.group(1)
        catalog_version = int(family_match.group(2))
        profile = profile_from_catalog(method)
        signature_incompatible = []
        for interface_id, entry in interfaces.get(family, {}).items():
            if entry["versionNumber"] >= catalog_version:
                continue
            if not history_matches(entry["methods"], method["method"], profile):
                signature_incompatible.append(entry["versionNumber"])
        signature_incompatible.sort()
        dependencies = struct_dependencies.get((interface, method["slot"]), [])
        layout_sensitive = [
            dependency for dependency in dependencies if dependency.get("layoutSensitive")
        ]
        baseline_label = None
        layout_incompatible = []
        layout_changes = []
        if layout_sensitive:
            baseline_label = latest_snapshot_label(interfaces, family, interface)
            if baseline_label is None:
                warn(
                    f"{interface}: no archived header snapshot for catalog version; "
                    "struct layout bounds unavailable"
                )
            else:
                baseline_layouts = snapshot_results.get(baseline_label, {}).get(
                    "layouts", {}
                )
                for interface_id, entry in interfaces.get(family, {}).items():
                    if entry["versionNumber"] >= catalog_version:
                        continue
                    label = entry["evidence"][-1] if entry.get("evidence") else None
                    older_layouts = (
                        snapshot_results.get(label, {}).get("layouts", {})
                        if label is not None
                        else {}
                    )
                    for dependency in layout_sensitive:
                        name = dependency["name"]
                        baseline = baseline_layouts.get(name)
                        older = older_layouts.get(name)
                        if baseline is None or older is None:
                            warn(
                                f"{label or family}: {interface_id} lacks {name} "
                                "layout evidence"
                            )
                            continue
                        if baseline["hash"] != older["hash"]:
                            layout_incompatible.append(entry["versionNumber"])
                            layout_changes.append(
                                {
                                    "struct": name,
                                    "version": entry["versionNumber"],
                                    "baselineSnapshot": baseline_label,
                                    "olderSnapshot": label,
                                    "baselineHash": baseline["hash"],
                                    "olderHash": older["hash"],
                                }
                            )
        layout_incompatible = sorted(set(layout_incompatible))
        incompatible = sorted(
            set(signature_incompatible) | set(layout_incompatible)
        )
        abi_stable, tolerant_eligible = steam_abi.abi_flags(profile[0], profile[1])
        derived.setdefault(interface, {})[str(method["slot"])] = {
            "method": method["method"],
            "signature": steam_sdk.clean_whitespace(method["signature"]),
            "derivedMinimumVersion": (incompatible[-1] + 1) if incompatible else 0,
            "incompatibleVersions": incompatible,
            "signatureIncompatibleVersions": signature_incompatible,
            "layoutIncompatibleVersions": layout_incompatible,
            "layoutBaseline": baseline_label,
            "layoutChanges": layout_changes,
            "structDependencies": dependencies,
            "abiStable": abi_stable,
            "tolerantEligible": tolerant_eligible,
        }
    return derived


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=MANIFEST)
    parser.add_argument("--cache", type=Path, default=CACHE)
    parser.add_argument("--output", type=Path, default=OUTPUT)
    parser.add_argument(
        "--headers-root",
        type=Path,
        help="Local archive: one subdirectory per SDK label containing public/steam headers",
    )
    parser.add_argument(
        "--download",
        action="store_true",
        help="Fetch missing headers named by the manifest into --cache",
    )
    parser.add_argument(
        "--snapshot",
        action="append",
        default=[],
        metavar="LABEL=PATH",
        help=(
            "Include a local SDK snapshot for this run only after the manifest "
            "snapshots. May be repeated; the label must be unique. Use "
            "tools/register_snapshot.py to persist a local snapshot in the "
            "manifest and header cache."
        ),
    )
    args = parser.parse_args(argv)

    manifest = load_manifest(args.manifest)
    warnings = []
    snapshots = []

    if args.headers_root:
        for directory in sorted(
            path for path in args.headers_root.iterdir() if path.is_dir()
        ):
            discovered = sorted(
                {path.name for path in directory.rglob("isteam*.h")}
            )
            manifest_headers = [
                name
                for name in manifest["headers"]
                if find_header(directory, name) is not None
            ]
            header_names = sorted(set(discovered) | set(manifest_headers))
            snapshots.append((directory.name, directory, header_names, None))
    else:
        if args.download:
            download_headers(manifest, args.cache, warnings)
        for entry in manifest["snapshots"]:
            label = entry["label"]
            directory = args.cache / label
            if entry.get("local") and not directory.is_dir():
                warnings.append(
                    f"{label}: registered local snapshot is not cached; "
                    "rerun tools/register_snapshot.py or build-release.ps1 Import"
                )
            snapshots.append(
                (label, directory, manifest["headers"], entry.get("commit"))
            )

    labels = [snapshot[0] for snapshot in snapshots]
    for specification in args.snapshot:
        label, separator, path_text = specification.partition("=")
        if not separator or not label or not path_text:
            parser.error(f"--snapshot expects LABEL=PATH, got {specification!r}")
        directory = Path(path_text).resolve()
        if not directory.is_dir():
            parser.error(f"--snapshot {label}: {directory} is not a directory")
        if label in labels:
            parser.error(f"--snapshot {label}: label is already used")
        labels.append(label)
        header_names = [
            name
            for name in manifest["headers"]
            if find_header(directory, name) is not None
        ]
        if not header_names:
            header_names = sorted(
                {path.name for path in directory.rglob("isteam*.h")}
            )
        if not header_names:
            warnings.append(
                f"{label}: no tracked headers found in local snapshot {directory}"
            )
        snapshots.append((label, directory, header_names, None))

    if not snapshots:
        raise SystemExit("No SDK snapshots found.")

    sources = []
    interfaces = {}
    snapshot_results = {}
    for label, directory, header_names, commit in snapshots:
        if not directory.exists():
            warnings.append(f"{label}: directory {directory} is missing")
            continue
        result = parse_snapshot(label, directory, header_names, warnings)
        snapshot_results[label] = result
        source = {"label": label, "headers": result["files"]}
        if commit:
            source["commit"] = commit
        sources.append(source)
        for interface_id, entry in result["interfaces"].items():
            family = entry["family"]
            existing = interfaces.setdefault(family, {}).get(interface_id)
            if existing is None:
                interfaces[family][interface_id] = {
                    **entry,
                    "evidence": [label],
                }
            else:
                existing["evidence"].append(label)
                previous = existing["methods"]
                current = entry["methods"]
                if current == previous:
                    continue
                if len(current) > len(previous) and current[: len(previous)] == previous:
                    additions = current[len(previous) :]
                    existing["methods"].extend(additions)
                    existing.setdefault("revisions", []).append(
                        {
                            "label": label,
                            "added": [method["name"] for method in additions],
                        }
                    )
                else:
                    warnings.append(
                        f"{label}: {interface_id} methods changed other than by appending"
                    )

    layout_type_names = {
        name
        for result in snapshot_results.values()
        for name in result.get("layouts", {})
    }
    manual_targets, target_records = load_struct_targets(STRUCT_TARGETS, warnings)
    catalog_methods, _ = steam_catalog.load_all_methods()
    catalog_by_key = {
        (method["interface"], method["slot"]): method for method in catalog_methods
    }
    struct_dependencies = {}
    tracked_structs = set()
    for method in catalog_methods:
        key = (method["interface"], method["slot"])
        dependencies = struct_dependencies_for_method(
            method, layout_type_names, manual_targets.get(key, set())
        )
        struct_dependencies[key] = dependencies
        tracked_structs.update(dependency["name"] for dependency in dependencies)
    for key, names in manual_targets.items():
        method = catalog_by_key.get(key)
        if method is None:
            warnings.append(f"struct target {key} does not name a catalog method")
        elif method.get("classification") == "direct_forwarder":
            warnings.append(f"struct target {key} names a direct forwarder")
        for name in names:
            if name not in layout_type_names:
                warnings.append(
                    f"struct target {key} names unknown layout type {name}"
                )
            tracked_structs.add(name)

    derived = derive_catalog_gates(
        interfaces, warnings, snapshot_results, struct_dependencies
    )

    output = {
        "schema": SCHEMA,
        "generatedBy": "tools/derive_abi_history.py",
        "catalogSource": "build/metadata/steam-methods.json",
        "importedCatalogSource": "build/metadata/imported-methods.json",
        "sources": sources,
        "interfaces": {
            family: {
                interface_id: entry
                for interface_id, entry in sorted(versions.items())
            }
            for family, versions in sorted(interfaces.items())
        },
        "catalogGates": {
            interface: {
                slot: entry for slot, entry in sorted(slots.items(), key=lambda item: int(item[0]))
            }
            for interface, slots in sorted(derived.items())
        },
        "structEvidence": {
            "tracked": sorted(tracked_structs),
            "manualTargets": sorted(
                target_records, key=lambda target: target["name"]
            ),
        },
        "structLayouts": write_layout_evidence(snapshot_results, tracked_structs),
        "warnings": warnings,
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(
        json.dumps(output, indent=2, sort_keys=False) + "\n", encoding="utf-8"
    )

    raised = sum(
        1
        for slots in derived.values()
        for entry in slots.values()
        if entry["derivedMinimumVersion"] > 0
    )
    layout_raised = sum(
        1
        for slots in derived.values()
        for entry in slots.values()
        if entry.get("layoutIncompatibleVersions")
    )
    print(
        f"Wrote {args.output}: {len(sources)} SDK snapshots, "
        f"{sum(len(versions) for versions in interfaces.values())} interface versions, "
        f"{raised} catalog methods with an archive-derived lower bound, "
        f"{layout_raised} with a struct-layout-derived lower bound, "
        f"{len(tracked_structs)} tracked structs, "
        f"{len(warnings)} warnings."
    )
    for warning in warnings[:20]:
        print("WARN:", warning)


if __name__ == "__main__":
    main()
