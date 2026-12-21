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

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
import steam_abi  # noqa: E402
import steam_catalog  # noqa: E402
import steam_sdk  # noqa: E402
import steam_sources  # noqa: E402

MANIFEST = ROOT / "build/metadata/sdk-sources.json"
OUTPUT = ROOT / "build/metadata/abi-history.json"
CACHE = ROOT / "artifacts/cache/sdk-headers"
STRUCT_TARGETS = ROOT / "build/metadata/struct-targets.json"
SCHEMA = "steamshim.abi-history/2"
RERUN_HISTORY = (
    "rerun tools/steam-tools.ps1 abi-history --download, then "
    "tools/steam-tools.ps1 generate"
)

# Valve renamed this method in SDK 1.53a without changing its ABI or vtable
# slot. Treat the old spelling as the same signature, not as an ABI break.
METHOD_NAME_ALIASES = {
    ("ISteamUser", "InitiateGameConnection_DEPRECATED"): (
        "InitiateGameConnection",
    ),
}


def parse_snapshot(label, directory, header_names, warnings):
    return steam_sdk.parse_headers(label, directory, header_names, warnings)


def load_manifest(path):
    return steam_sources.load_manifest(path)


def validate_history_output(output, manifest):
    """Verify that an existing history output still matches the manifest."""
    output = Path(output)
    try:
        text = output.read_text(encoding="utf-8-sig")
    except FileNotFoundError as error:
        raise steam_sources.SourceError(
            f"{output}: ABI history evidence is missing; {RERUN_HISTORY}"
        ) from error
    except (OSError, UnicodeError) as error:
        raise steam_sources.SourceError(
            f"{output}: ABI history evidence cannot be read: {error}; "
            f"{RERUN_HISTORY}"
        ) from error
    try:
        history = json.loads(text)
    except json.JSONDecodeError as error:
        raise steam_sources.SourceError(
            f"{output}: ABI history evidence is not valid JSON: {error}; "
            f"{RERUN_HISTORY}"
        ) from error
    if not isinstance(history, dict) or history.get("schema") != SCHEMA:
        raise steam_sources.SourceError(
            f"{output}: ABI history evidence has unsupported schema "
            f"{history.get('schema') if isinstance(history, dict) else None!r}; "
            f"{RERUN_HISTORY}"
        )
    try:
        steam_sources.validate_history_sources(
            manifest, history.get("sources"), str(output)
        )
    except steam_sources.SourceError as error:
        raise steam_sources.SourceError(
            "ABI history evidence is stale or inconsistent with the SDK "
            f"manifest: {error}; {RERUN_HISTORY}"
        ) from error
    try:
        manual_targets, target_records = steam_sources.load_struct_targets(
            STRUCT_TARGETS
        )
    except steam_sources.SourceError as error:
        raise steam_sources.SourceError(
            "ABI history evidence cannot be bound to the struct layout targets: "
            f"{error}; {RERUN_HISTORY}"
        ) from error
    catalog_methods, _ = steam_catalog.load_all_methods()
    try:
        steam_sources.validate_history_struct_targets(
            history,
            catalog_methods,
            manual_targets,
            target_records,
            context=str(output),
        )
    except steam_sources.SourceError as error:
        raise steam_sources.SourceError(
            "ABI history evidence is stale or inconsistent with the struct "
            f"layout targets and catalog classification: {error}; {RERUN_HISTORY}"
        ) from error


def raw_header_url(manifest, snapshot, name):
    repository = manifest["repository"].removeprefix("https://github.com/").strip("/")
    return (
        f"https://raw.githubusercontent.com/{repository}/{snapshot['commit']}/"
        f"{manifest['headerDirectory'].strip('/')}/{name}"
    )


def download_headers(manifest, cache, warnings):
    cache = Path(cache)
    jobs = []
    plans = []
    for snapshot in manifest["snapshots"]:
        if snapshot.get("local"):
            continue
        label = snapshot["label"]
        directory = cache / label
        headers = steam_sources.snapshot_headers(manifest, snapshot)
        manifest_files = snapshot.get("files")
        has_manifest_files = isinstance(manifest_files, dict) and bool(manifest_files)
        if has_manifest_files:
            missing = [name for name in headers if name not in manifest_files]
            if missing:
                raise steam_sources.SourceError(
                    f"{label}: manifest records no header hash for "
                    + ", ".join(missing)
                )
            expected = dict(manifest_files)
        else:
            expected = {}
        metadata = None
        stale_provenance = False
        if directory.is_dir():
            try:
                metadata = steam_sources.load_snapshot_metadata(directory)
            except steam_sources.SourceError as error:
                warnings.append(str(error))
            if metadata is not None and not steam_sources.metadata_matches(
                metadata, snapshot, label
            ):
                metadata = None
                stale_provenance = True
        matching_metadata = metadata is not None
        if not expected and matching_metadata:
            expected = dict(metadata["files"])
        for name in headers:
            target = directory / name
            expected_digest = expected.get(name)
            if (
                not stale_provenance
                and target.is_file()
                and expected_digest is not None
            ):
                if steam_sdk.header_digest(target.read_bytes()) == expected_digest:
                    continue
            jobs.append((label, snapshot, name, target, expected_digest))
        plans.append(
            (label, snapshot, directory, headers, expected, has_manifest_files)
        )

    def fetch(job):
        label, snapshot, name, target, expected_digest = job
        url = raw_header_url(manifest, snapshot, name)
        try:
            with urllib.request.urlopen(url, timeout=60) as response:
                data = response.read()
        except urllib.error.HTTPError as error:
            if error.code == 404:
                raise steam_sources.SourceError(
                    f"{label}: required header {name} is not present at source "
                    f"commit {snapshot['commit']} ({url})"
                ) from error
            raise
        if not data.strip():
            raise steam_sources.SourceError(
                f"{label}: downloaded header {name} is empty"
            )
        if expected_digest is not None:
            actual = steam_sdk.header_digest(data)
            if actual != expected_digest:
                raise steam_sources.SourceError(
                    f"{label}: downloaded header {name} failed integrity "
                    "verification"
                )
        steam_sources.atomic_write_bytes(target, data)

    if jobs:
        with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
            for _ in pool.map(fetch, jobs):
                pass

    for (
        label,
        snapshot,
        directory,
        headers,
        expected,
        has_manifest_files,
    ) in plans:
        files = {}
        effective_headers = sorted(
            set(headers)
            | set(
                steam_sources.discover_headers(
                    directory, f"{label}: cached header"
                )
            )
        )
        for name in effective_headers:
            target = directory / name
            if not target.is_file():
                raise steam_sources.SourceError(
                    f"{label}: required header {name} is missing from cache"
                )
            digest = steam_sdk.header_digest(target.read_bytes())
            if expected.get(name) is None:
                if has_manifest_files:
                    raise steam_sources.SourceError(
                        f"{label}: header {name} has no recorded hash"
                    )
            elif digest != expected[name]:
                raise steam_sources.SourceError(
                    f"{label}: cached header {name} failed integrity verification"
                )
            files[name] = digest
        metadata = steam_sources.build_snapshot_metadata(
            label, snapshot.get("commit"), False, files
        )
        try:
            current = steam_sources.load_snapshot_metadata(directory)
        except steam_sources.SourceError:
            current = None
        if current != metadata:
            steam_sources.write_snapshot_metadata(directory, metadata)


def load_struct_targets(path, warnings):
    """Load the curated methods whose handlers read/write a struct layout."""
    path = Path(path)
    if not path.exists():
        warnings.append(f"{path}: struct layout targets are missing")
        return {}, []
    return steam_sources.load_struct_targets(path)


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


def method_layout_identity(method):
    """Normalize a declaration to its ABI identity for layout history.

    Const qualifiers, parameter names, default arguments and documentation
    macros do not change the vtable ABI. ``signature_identity`` removes them
    while still distinguishing overloads by their C++ types. Unclassified
    declarations fall back to their textual form so parser upgrades remain
    visible instead of being mistaken for an append.
    """
    try:
        return steam_abi.signature_identity(method["signature"], method["name"])
    except (KeyError, ValueError):
        return (
            method.get("name"),
            method.get("parseError"),
            method.get("signature"),
        )


def profile_from_catalog(method):
    returns, arguments, hidden = steam_abi.parse(method)
    return (returns, tuple(arguments), bool(hidden))


def history_matches(history_methods, name, profile, aliases=()):
    accepted_names = {name, *aliases}
    for method in history_methods:
        if method.get("name") not in accepted_names:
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
            if not history_matches(
                entry["methods"],
                method["method"],
                profile,
                METHOD_NAME_ALIASES.get((family, method["method"]), ()),
            ):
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
        help=(
            "Local archive: one subdirectory per SDK label containing "
            "public/steam headers. A subdirectory not listed in the manifest "
            "requires --allow-unregistered-sources and becomes a one-off source"
        ),
    )
    parser.add_argument(
        "--download",
        action="store_true",
        help="Fetch missing headers named by the manifest into --cache",
    )
    parser.add_argument(
        "--download-only",
        action="store_true",
        help=(
            "Fetch and verify the manifest snapshot headers in --cache, verify "
            "the existing history output against the manifest, then exit "
            "without writing the history"
        ),
    )
    parser.add_argument(
        "--snapshot",
        action="append",
        default=[],
        metavar="LABEL=PATH",
        help=(
            "Include a local SDK snapshot for this run only after the manifest "
            "snapshots. May be repeated; the label must be unique and requires "
            "--allow-unregistered-sources, which records it as a one-off "
            "history source. Use tools/steam-tools.ps1 register-snapshot to "
            "persist a local snapshot in the manifest and header cache."
        ),
    )
    parser.add_argument(
        "--allow-unregistered-sources",
        action="store_true",
        help=(
            "Record --snapshot entries and --headers-root labels that are not "
            "listed in sdk-sources.json as one-off history sources. Each one-off "
            "source is marked and bound to a fingerprint of its header hashes; "
            "manifest snapshots keep the full binding. Without this flag such "
            "sources are rejected."
        ),
    )
    args = parser.parse_args(argv)
    if args.download_only and (args.headers_root or args.snapshot):
        parser.error("--download-only cannot be combined with --headers-root or --snapshot")

    manifest = load_manifest(args.manifest)
    warnings = []
    snapshots = []

    if args.download_only:
        # Verify existing evidence before fetching or deriving anything; a
        # stale history needs a derive run, not a refreshed cache.
        validate_history_output(args.output, manifest)

    if args.headers_root:
        if not args.headers_root.is_dir():
            parser.error(f"--headers-root {args.headers_root} is not a directory")
        for directory in sorted(
            path for path in args.headers_root.iterdir() if path.is_dir()
        ):
            entry = steam_sources.find_snapshot(manifest, directory.name)
            if entry is None and not args.allow_unregistered_sources:
                parser.error(
                    f"--headers-root snapshot {directory.name!r} matches no entry "
                    f"in {args.manifest}; register it with tools/steam-tools.ps1 "
                    "register-snapshot, or rerun with --allow-unregistered-sources "
                    "to record it as a one-off history source"
                )
            base = (
                steam_sources.snapshot_headers(manifest, entry)
                if entry is not None
                else manifest["headers"]
            )
            discovered = steam_sources.discover_headers(
                directory, f"{directory.name}: archive header"
            )
            header_names = sorted(set(base) | set(discovered))
            snapshots.append(
                (
                    directory.name,
                    directory,
                    header_names,
                    entry.get("commit") if entry is not None else None,
                    entry is None,
                )
            )
    else:
        if args.download or args.download_only:
            download_headers(manifest, args.cache, warnings)
        verified = 0
        skipped_local = []
        for entry in manifest["snapshots"]:
            label = entry["label"]
            directory = args.cache / label
            if args.download_only:
                # Local snapshots are deliberately not versioned, so a fresh
                # checkout normally has no cache directory for them. That is
                # the only case this pass may skip: when the cache exists its
                # provenance and header hashes must match the manifest just
                # like archive evidence.
                if entry.get("local") is True and not directory.exists():
                    skipped_local.append(label)
                    continue
                steam_sources.verify_cached_snapshot(
                    label, directory, manifest, entry
                )
                verified += 1
                continue
            header_names = steam_sources.verify_cached_snapshot(
                label, directory, manifest, entry
            )
            snapshots.append(
                (label, directory, header_names, entry.get("commit"), False)
            )
        if args.download_only:
            message = f"Verified {verified} SDK snapshots in {args.cache}"
            if skipped_local:
                message += (
                    "; skipped local snapshots without a cache directory: "
                    + ", ".join(skipped_local)
                )
            print(message)
            return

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
        if not args.allow_unregistered_sources:
            parser.error(
                f"--snapshot {label}: one-off snapshots are not registered in "
                f"{args.manifest}; pass --allow-unregistered-sources to record it "
                "as a one-off history source, or persist it with "
                "tools/steam-tools.ps1 register-snapshot"
            )
        labels.append(label)
        discovered = steam_sources.discover_headers(
            directory, f"--snapshot {label}: local header"
        )
        present = steam_sources.present_headers(directory, manifest["headers"])
        header_names = sorted(set(present) | set(discovered))
        if not header_names:
            warnings.append(
                f"{label}: no tracked headers found in local snapshot {directory}"
            )
        snapshots.append((label, directory, header_names, None, True))

    if not snapshots:
        raise SystemExit("No SDK snapshots found.")

    sources = []
    interfaces = {}
    snapshot_results = {}
    last_seen_identities = {}
    for label, directory, header_names, commit, one_off in snapshots:
        if not directory.is_dir():
            raise steam_sources.SourceError(
                f"{label}: snapshot directory is missing: {directory}"
            )
        result = parse_snapshot(label, directory, header_names, warnings)
        snapshot_results[label] = result
        source = {"label": label, "headers": result["files"]}
        if one_off:
            source["local"] = True
            source["oneOff"] = True
            source["fingerprint"] = steam_sources.one_off_source_fingerprint(
                label, result["files"]
            )
        elif commit:
            source["commit"] = commit
        else:
            source["local"] = True
        sources.append(source)
        for interface_id, entry in result["interfaces"].items():
            family = entry["family"]
            key = (family, interface_id)
            current_identity = [
                method_layout_identity(method) for method in entry["methods"]
            ]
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
                previous_identity = [
                    method_layout_identity(method) for method in previous
                ]
                if current == previous:
                    pass
                elif current_identity == previous_identity:
                    # Adopt ABI-neutral declaration updates ( annotations,
                    # const, parameter names or defaults ). Later snapshots
                    # then compare against the refreshed declaration.
                    existing["methods"] = current
                elif (
                    len(current_identity) > len(previous_identity)
                    and current_identity[: len(previous_identity)]
                    == previous_identity
                ):
                    additions = current[len(previous_identity) :]
                    existing["methods"] = current
                    existing.setdefault("revisions", []).append(
                        {
                            "label": label,
                            "added": [method["name"] for method in additions],
                        }
                    )
                else:
                    # Keep the first observed layout as the history record,
                    # but report each genuinely new non-append layout only
                    # once. Identical later snapshots used to repeat the same
                    # warning for every SDK revision.
                    if last_seen_identities.get(key) != current_identity:
                        warnings.append(
                            f"{label}: {interface_id} methods changed other than by appending"
                        )
            last_seen_identities[key] = current_identity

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
        "generatedBy": "tools/internal/derive_abi_history.py",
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
    steam_sources.atomic_write_bytes(
        args.output,
        (json.dumps(output, indent=2, sort_keys=False) + "\n").encode("utf-8"),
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
    try:
        main()
    except (
        steam_sources.SourceError,
        ValueError,
        OSError,
        urllib.error.URLError,
    ) as error:
        print(f"ERROR: {error}", file=sys.stderr)
        raise SystemExit(1) from error
