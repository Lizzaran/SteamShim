"""SDK snapshot manifest, header hashes, history binding and atomic cache helpers.

The evidence tools share the manifest schema in build/metadata/sdk-sources.json
and the header cache under artifacts/cache/sdk-headers. A snapshot entry records the
header names it contains and the SHA-256 of each header's parsed UTF-8 text.
A cache directory also carries a small provenance record so a changed manifest
commit or a replaced header set cannot silently reuse stale files.

The same module binds ABI history sources (including explicitly marked one-off
sources) and layout evidence to the manifest, struct targets and catalog so the
generator and the history verifier reject stale evidence before generation.
"""

import hashlib
import json
import os
import re
import tempfile
from pathlib import Path

import steam_sdk


SCHEMA = "steamshim.sdk-sources/1"
CACHE_SCHEMA = "steamshim.sdk-cache/1"
SNAPSHOT_METADATA = ".snapshot.json"
STRUCT_TARGETS_SCHEMA = "steamshim.struct-targets/1"
ONE_OFF_FINGERPRINT_SCHEMA = "steamshim.one-off-source/1"
HEADER_NAME = re.compile(r"^[A-Za-z0-9_][A-Za-z0-9_.-]*$")
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$")


class SourceError(ValueError):
    """A snapshot manifest or header cache violates its integrity contract."""


def validate_header_name(name, context):
    if (
        not isinstance(name, str)
        or not name
        or not HEADER_NAME.fullmatch(name)
        or ".." in name
    ):
        raise SourceError(f"{context}: invalid header name {name!r}")


def discover_headers(directory, context):
    """Return the discovered isteam*.h names after validating each name.

    Discovery is the only place where a snapshot directory contributes names
    without a prior manifest entry, so every name is checked before it can
    reach the manifest, a history document, or a cache provenance record.
    """
    names = steam_sdk.discover_headers(directory)
    for name in names:
        validate_header_name(name, context)
    return names


def present_headers(directory, header_names):
    """Return the tracked header names that exist under a snapshot directory."""
    directory = Path(directory)
    return [
        name
        for name in header_names
        if any(path.is_file() for path in directory.rglob(name))
    ]


def load_manifest(path):
    """Load and validate an SDK sources manifest."""
    path = Path(path)
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as error:
        raise SourceError(f"{path}: invalid JSON: {error}") from error
    if not isinstance(data, dict):
        raise SourceError(f"{path}: manifest must be an object")
    if data.get("schema") != SCHEMA:
        raise SourceError(f"{path}: unsupported schema {data.get('schema')!r}")
    headers = data.get("headers")
    snapshots = data.get("snapshots")
    if (
        not isinstance(headers, list)
        or not headers
        or not all(isinstance(name, str) and name for name in headers)
    ):
        raise SourceError(f"{path}: headers must be a non-empty list of names")
    if len(set(headers)) != len(headers):
        raise SourceError(f"{path}: headers contains duplicate names")
    for name in headers:
        validate_header_name(name, path)
    if not isinstance(snapshots, list):
        raise SourceError(f"{path}: snapshots must be a list")
    labels = set()
    for snapshot in snapshots:
        if not isinstance(snapshot, dict):
            raise SourceError(f"{path}: invalid snapshot entry {snapshot!r}")
        label = snapshot.get("label")
        if not isinstance(label, str) or not label:
            raise SourceError(f"{path}: snapshot without a label")
        if label in labels:
            raise SourceError(f"{path}: duplicate snapshot label {label!r}")
        labels.add(label)
        local = snapshot.get("local")
        if local is None:
            if not isinstance(snapshot.get("commit"), str) or not snapshot["commit"]:
                raise SourceError(
                    f"{path}: archive snapshot {label!r} has no commit"
                )
        elif local is not True:
            raise SourceError(
                f"{path}: local snapshot {label!r} must have local: true"
            )
        if local is True and snapshot.get("commit") is not None:
            raise SourceError(
                f"{path}: local snapshot {label!r} must not record a commit"
            )
        entry_headers = snapshot.get("headers")
        if entry_headers is not None:
            if (
                not isinstance(entry_headers, list)
                or not entry_headers
                or not all(isinstance(name, str) and name for name in entry_headers)
            ):
                raise SourceError(
                    f"{path}: snapshot {label!r} headers must be a non-empty "
                    "list of names"
                )
            if len(set(entry_headers)) != len(entry_headers):
                raise SourceError(
                    f"{path}: snapshot {label!r} headers contains duplicate names"
                )
            for name in entry_headers:
                validate_header_name(name, f"{path}: snapshot {label!r}")
        files = snapshot.get("files")
        if files is not None:
            if not isinstance(files, dict) or not files:
                raise SourceError(
                    f"{path}: snapshot {label!r} files must be a non-empty object"
                )
            for name, digest in files.items():
                validate_header_name(name, f"{path}: snapshot {label!r}")
                if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
                    raise SourceError(
                        f"{path}: snapshot {label!r} has an invalid digest for "
                        f"{name!r}"
                    )
    return data


def find_snapshot(manifest, label):
    for snapshot in manifest.get("snapshots", []):
        if snapshot.get("label") == label:
            return snapshot
    return None


def snapshot_headers(manifest, snapshot):
    """Return the header names a snapshot promises to contain."""
    entry_headers = snapshot.get("headers")
    if entry_headers is not None:
        return list(entry_headers)
    return list(manifest["headers"])


def metadata_path(directory):
    return Path(directory) / SNAPSHOT_METADATA


def build_snapshot_metadata(label, commit, local, files):
    return {
        "schema": CACHE_SCHEMA,
        "label": label,
        "commit": commit if commit else None,
        "local": bool(local),
        "files": {name: files[name] for name in sorted(files)},
    }


def load_snapshot_metadata(directory):
    path = metadata_path(directory)
    if not path.is_file():
        return None
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError) as error:
        raise SourceError(f"{path}: unusable cache metadata: {error}") from error
    if not isinstance(data, dict) or data.get("schema") != CACHE_SCHEMA:
        raise SourceError(
            f"{path}: unsupported cache metadata schema "
            f"{data.get('schema') if isinstance(data, dict) else None!r}"
        )
    files = data.get("files")
    if not isinstance(files, dict) or not files:
        raise SourceError(f"{path}: cache metadata files must be a non-empty object")
    for name, digest in files.items():
        validate_header_name(name, path)
        if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
            raise SourceError(f"{path}: invalid digest for {name!r}")
    return data


def atomic_write_bytes(path, data):
    """Write bytes to a sibling temporary file and replace the target."""
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary_name = tempfile.mkstemp(
        prefix=f".{path.name}.", suffix=".tmp", dir=path.parent
    )
    temporary = Path(temporary_name)
    try:
        with os.fdopen(descriptor, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    except BaseException:
        try:
            temporary.unlink()
        except OSError:
            pass
        raise


def write_snapshot_metadata(directory, metadata):
    payload = (
        json.dumps(metadata, indent=2, ensure_ascii=False) + "\n"
    ).encode("utf-8")
    atomic_write_bytes(metadata_path(directory), payload)


def metadata_matches(metadata, snapshot, label):
    if metadata is None:
        return False
    if metadata.get("label") != label:
        return False
    expected_commit = snapshot.get("commit") if not snapshot.get("local") else None
    if metadata.get("commit") != expected_commit:
        return False
    if bool(metadata.get("local")) != (snapshot.get("local") is True):
        return False
    files = snapshot.get("files")
    if isinstance(files, dict) and metadata.get("files") != files:
        return False
    return True


def verify_cached_snapshot(label, directory, manifest, snapshot):
    """Verify one cached snapshot and return its effective header names.

    The effective set is the union of the snapshot's recorded headers and every
    isteam*.h file found in the cache directory. Every parsed file must match a
    recorded SHA-256 from the manifest (or from matching cache provenance when
    the manifest does not carry hashes).
    """
    directory = Path(directory)
    if not directory.is_dir():
        raise SourceError(
            f"{label}: snapshot cache directory is missing: {directory}"
        )
    manifest_files = snapshot.get("files")
    metadata = load_snapshot_metadata(directory)
    if isinstance(manifest_files, dict) and manifest_files:
        expected = dict(manifest_files)
        if metadata is not None and not metadata_matches(metadata, snapshot, label):
            if snapshot.get("local") is True:
                remediation = (
                    "the local snapshot cache is stale; re-register the snapshot "
                    "or remove its cache, then rerun the ABI history"
                )
            else:
                remediation = "rerun the download"
            raise SourceError(
                f"{label}: cached snapshot provenance does not match the manifest "
                f"commit or header hashes; {remediation}"
            )
    else:
        if metadata is None or not metadata_matches(metadata, snapshot, label):
            raise SourceError(
                f"{label}: manifest records no header hashes and the cache has no "
                "matching provenance; refusing to reuse unverified headers"
            )
        expected = dict(metadata["files"])
    discovered = discover_headers(directory, f"{label}: cached header")
    header_names = sorted(set(snapshot_headers(manifest, snapshot)) | set(discovered))
    for name in sorted(set(header_names) | set(expected)):
        path = directory / name
        if not path.is_file():
            raise SourceError(f"{label}: required header {name} is missing from cache")
        if name not in expected:
            raise SourceError(f"{label}: header {name} has no recorded hash")
        digest = steam_sdk.header_digest(path.read_bytes())
        if expected[name] != digest:
            raise SourceError(
                f"{label}: cached header {name} failed integrity verification"
            )
    return header_names


def one_off_source_fingerprint(label, headers):
    """Return the fingerprint recorded for a one-off history source.

    A one-off snapshot is deliberately not stored in sdk-sources.json, so the
    history source itself carries the label and the per-header SHA-256 map.
    The fingerprint binds those recorded values together; the generator and
    the history verifier recompute it and reject a source whose recorded
    headers were changed without a new derive run.
    """
    payload = {
        "schema": ONE_OFF_FINGERPRINT_SCHEMA,
        "label": label,
        "headers": {name: headers[name] for name in sorted(headers)},
    }
    encoded = json.dumps(
        payload, sort_keys=True, separators=(",", ":"), ensure_ascii=True
    )
    return hashlib.sha256(encoded.encode("utf-8")).hexdigest()


def load_struct_targets(path):
    """Load struct-targets.json and return its method map and ordered records."""
    path = Path(path)
    try:
        text = path.read_text(encoding="utf-8-sig")
    except FileNotFoundError as error:
        raise SourceError(f"{path}: struct layout targets are missing") from error
    except (OSError, UnicodeError) as error:
        raise SourceError(
            f"{path}: struct layout targets cannot be read: {error}"
        ) from error
    try:
        data = json.loads(text)
    except json.JSONDecodeError as error:
        raise SourceError(f"{path}: invalid JSON: {error}") from error
    if not isinstance(data, dict):
        raise SourceError(f"{path}: struct layout targets must be an object")
    if data.get("schema") != STRUCT_TARGETS_SCHEMA:
        raise SourceError(
            f"{path}: unsupported schema {data.get('schema')!r}"
        )
    raw_targets = data.get("targets")
    if not isinstance(raw_targets, list):
        raise SourceError(f"{path}: targets must be a list")
    targets = {}
    records = []
    for target in raw_targets:
        if not isinstance(target, dict):
            raise SourceError(f"{path}: invalid struct target {target!r}")
        name = target.get("name")
        methods = target.get("methods")
        reason = target.get("reason", "")
        if (
            not isinstance(name, str)
            or not name
            or not isinstance(methods, list)
            or not isinstance(reason, str)
        ):
            raise SourceError(f"{path}: incomplete struct target {target!r}")
        normalized_methods = []
        for method in methods:
            if not isinstance(method, dict):
                raise SourceError(
                    f"{path}: invalid struct target method {method!r} for {name}"
                )
            interface = method.get("interface")
            slot = method.get("slot")
            if (
                not isinstance(interface, str)
                or not interface
                or not isinstance(slot, int)
                or isinstance(slot, bool)
            ):
                raise SourceError(
                    f"{path}: incomplete struct target method {method!r} for {name}"
                )
            normalized_methods.append(dict(method))
        records.append(
            {"name": name, "reason": reason, "methods": normalized_methods}
        )
        for method in normalized_methods:
            targets.setdefault((method["interface"], method["slot"]), set()).add(
                name
            )
    return targets, records


def validate_history_struct_targets(
    history,
    catalog_methods,
    manual_targets,
    target_records,
    context="ABI history struct targets",
):
    """Bind the history's layout evidence to the current struct targets.

    A history file derived before a struct-target or catalog-classification
    change would carry stale ``manual``/``layoutSensitive`` flags, a stale
    tracked set or stale manual target records. The generator and the history
    verifier both call this so such evidence is rejected with a rerun hint.
    """
    if not isinstance(history, dict):
        raise SourceError(f"{context}: history must be an object")
    catalog_by_key = {}
    for method in catalog_methods:
        key = (method["interface"], method["slot"])
        if key in catalog_by_key:
            raise SourceError(f"{context}: duplicate catalog method slot {key}")
        catalog_by_key[key] = method

    evidence = history.get("structEvidence")
    if not isinstance(evidence, dict):
        raise SourceError(
            f"{context}: structEvidence is missing or not an object"
        )
    tracked = evidence.get("tracked")
    if (
        not isinstance(tracked, list)
        or not all(isinstance(name, str) and name for name in tracked)
        or len(set(tracked)) != len(tracked)
        or tracked != sorted(tracked)
    ):
        raise SourceError(
            f"{context}: structEvidence.tracked must be a sorted unique list of names"
        )
    manual_records = evidence.get("manualTargets")
    if not isinstance(manual_records, list):
        raise SourceError(
            f"{context}: structEvidence.manualTargets must be a list"
        )
    for record in manual_records:
        if (
            not isinstance(record, dict)
            or not isinstance(record.get("name"), str)
            or not record["name"]
            or not isinstance(record.get("reason"), str)
            or not isinstance(record.get("methods"), list)
        ):
            raise SourceError(
                f"{context}: malformed structEvidence.manualTargets record "
                f"{record!r}"
            )
        for method in record["methods"]:
            if (
                not isinstance(method, dict)
                or not isinstance(method.get("interface"), str)
                or not method["interface"]
                or not isinstance(method.get("slot"), int)
                or isinstance(method.get("slot"), bool)
            ):
                raise SourceError(
                    f"{context}: malformed struct target method {method!r} in "
                    "structEvidence.manualTargets"
                )

    problems = []
    expected_records = sorted(target_records, key=lambda record: record["name"])
    expected_names = {record["name"] for record in expected_records}
    history_names = {record["name"] for record in manual_records}
    missing_targets = sorted(expected_names - history_names)
    extra_targets = sorted(history_names - expected_names)
    if missing_targets:
        problems.append(
            "structEvidence.manualTargets is missing current target(s) "
            + ", ".join(repr(name) for name in missing_targets)
        )
    if extra_targets:
        problems.append(
            "structEvidence.manualTargets lists target(s) absent from "
            "struct-targets.json: "
            + ", ".join(repr(name) for name in extra_targets)
        )
    if (
        not missing_targets
        and not extra_targets
        and manual_records != expected_records
    ):
        changed = sorted(
            name
            for name in expected_names
            if [record for record in manual_records if record["name"] == name]
            != [record for record in expected_records if record["name"] == name]
        )
        problems.append(
            "structEvidence.manualTargets differs from struct-targets.json for "
            "target(s) " + ", ".join(repr(name) for name in changed)
        )

    gates = history.get("catalogGates", {})
    if not isinstance(gates, dict):
        raise SourceError(f"{context}: catalogGates must be an object")
    gate_keys = set()
    dependency_names = set()
    for interface, slots in gates.items():
        if not isinstance(slots, dict):
            raise SourceError(
                f"{context}: catalogGates for {interface!r} must be an object"
            )
        for slot_text, entry in slots.items():
            try:
                slot = int(slot_text)
            except (TypeError, ValueError) as error:
                raise SourceError(
                    f"{context}: invalid catalog gate slot {slot_text!r} for "
                    f"{interface!r}"
                ) from error
            key = (interface, slot)
            gate_keys.add(key)
            if not isinstance(entry, dict):
                raise SourceError(
                    f"{context}: catalog gate {key} must be an object"
                )
            dependencies = entry.get("structDependencies")
            if not isinstance(dependencies, list):
                raise SourceError(
                    f"{context}: structDependencies for {key} is not a list"
                )
            catalog_method = catalog_by_key.get(key)
            target_names = set(manual_targets.get(key, set()))
            if catalog_method is None:
                expected_manual = set()
            elif catalog_method.get("classification") == "direct_forwarder":
                expected_manual = set()
                if dependencies:
                    problems.append(
                        f"direct forwarder {key} carries struct dependencies"
                    )
            else:
                expected_manual = target_names
            seen = set()
            for dependency in dependencies:
                if (
                    not isinstance(dependency, dict)
                    or not isinstance(dependency.get("name"), str)
                    or not dependency["name"]
                    or any(
                        not isinstance(dependency.get(field), bool)
                        for field in ("byValue", "layoutSensitive", "manual")
                    )
                ):
                    raise SourceError(
                        f"{context}: malformed struct dependency for {key}: "
                        f"{dependency!r}"
                    )
                name = dependency["name"]
                if name in seen:
                    raise SourceError(
                        f"{context}: duplicate struct dependency {name!r} for {key}"
                    )
                seen.add(name)
                dependency_names.add(name)
                if dependency["manual"] != (name in expected_manual):
                    problems.append(
                        f"method {key} struct dependency {name!r} manual flag "
                        f"{dependency['manual']} does not match struct-targets.json"
                    )
                expected_sensitive = dependency["byValue"] or dependency["manual"]
                if dependency["layoutSensitive"] != expected_sensitive:
                    problems.append(
                        f"method {key} struct dependency {name!r} layoutSensitive "
                        f"flag {dependency['layoutSensitive']} does not match its "
                        "byValue/manual flags"
                    )
            if catalog_method is not None and (
                catalog_method.get("classification") != "direct_forwarder"
            ):
                missing_manual = sorted(expected_manual - seen)
                if missing_manual:
                    problems.append(
                        f"method {key} is missing structDependencies entries for "
                        "struct target(s) "
                        + ", ".join(repr(name) for name in missing_manual)
                    )

    for key, names in manual_targets.items():
        if key in catalog_by_key and key not in gate_keys:
            problems.append(
                "struct target(s) "
                + ", ".join(repr(name) for name in sorted(names))
                + f" for method {key} have no catalog gate evidence"
            )

    expected_tracked = set(dependency_names)
    for names in manual_targets.values():
        expected_tracked.update(names)
    tracked_names = set(tracked)
    missing_tracked = sorted(expected_tracked - tracked_names)
    extra_tracked = sorted(tracked_names - expected_tracked)
    if missing_tracked:
        problems.append(
            "structEvidence.tracked is missing "
            + ", ".join(repr(name) for name in missing_tracked)
        )
    if extra_tracked:
        problems.append(
            "structEvidence.tracked lists untracked struct(s) "
            + ", ".join(repr(name) for name in extra_tracked)
        )

    if problems:
        raise SourceError(f"{context}: " + "; ".join(problems))


def validate_history_sources(manifest, sources, context="ABI history sources"):
    """Bind the history ``sources`` list to the current snapshot manifest.

    Every manifest snapshot must be represented by exactly one history source
    with the same commit (archive entries) or without a commit and marked
    local (local entries), the same per-header SHA-256 digests and no missing
    or additional headers. The order is part of the evidence because the
    derived interface lists and layout baselines follow manifest order.

    A source explicitly marked ``"oneOff": true`` is an opt-in one-off
    snapshot that is deliberately absent from the manifest. It must be local,
    record no commit and carry a matching ``fingerprint`` over its label and
    header hashes. One-off sources never replace manifest binding: a manifest
    label may not be marked one-off, and unmarked extra sources are rejected.
    """
    if not isinstance(sources, list):
        raise SourceError(f"{context}: sources must be a list")
    records = {}
    order = []
    one_off_labels = set()
    for index, source in enumerate(sources):
        if not isinstance(source, dict):
            raise SourceError(
                f"{context}: invalid source entry at index {index}: {source!r}"
            )
        label = source.get("label")
        if not isinstance(label, str) or not label:
            raise SourceError(
                f"{context}: source entry at index {index} has no label"
            )
        if label in records:
            raise SourceError(f"{context}: duplicate source label {label!r}")
        headers = source.get("headers")
        if not isinstance(headers, dict) or not headers:
            raise SourceError(
                f"{context}: source {label!r} must record a non-empty header "
                "hash map"
            )
        for name, digest in headers.items():
            validate_header_name(name, f"{context}: source {label!r}")
            if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
                raise SourceError(
                    f"{context}: source {label!r} has an invalid digest for "
                    f"{name!r}"
                )
        local = source.get("local")
        if local is not None and not isinstance(local, bool):
            raise SourceError(
                f"{context}: source {label!r} local flag must be a boolean"
            )
        commit = source.get("commit")
        if commit is not None and (not isinstance(commit, str) or not commit):
            raise SourceError(
                f"{context}: source {label!r} commit must be a non-empty string"
            )
        if local is True and commit is not None:
            raise SourceError(
                f"{context}: local source {label!r} must not record a commit"
            )
        one_off = source.get("oneOff")
        if one_off is not None and one_off is not True:
            raise SourceError(
                f"{context}: source {label!r} oneOff flag must be true when present"
            )
        fingerprint = source.get("fingerprint")
        if one_off is not True:
            if fingerprint is not None:
                raise SourceError(
                    f"{context}: source {label!r} records a fingerprint without "
                    "being marked as a one-off source"
                )
        else:
            if local is not True or commit is not None:
                raise SourceError(
                    f"{context}: one-off source {label!r} must be marked local "
                    "and must not record a commit"
                )
            if (
                not isinstance(fingerprint, str)
                or not SHA256_HEX.fullmatch(fingerprint)
            ):
                raise SourceError(
                    f"{context}: one-off source {label!r} needs a SHA-256 "
                    "fingerprint"
                )
            if fingerprint != one_off_source_fingerprint(label, headers):
                raise SourceError(
                    f"{context}: one-off source {label!r} fingerprint does not "
                    "match its recorded headers"
                )
        records[label] = source
        order.append(label)
        if one_off is True:
            one_off_labels.add(label)

    manifest_entries = {
        snapshot["label"]: snapshot for snapshot in manifest["snapshots"]
    }
    manifest_order = [snapshot["label"] for snapshot in manifest["snapshots"]]
    problems = []
    for label in order:
        if label in one_off_labels and label in manifest_entries:
            raise SourceError(
                f"{context}: source {label!r} is marked as a one-off source but "
                "matches a snapshot in sdk-sources.json; manifest-backed "
                "sources keep the full commit and header binding"
            )
    missing = [label for label in manifest_order if label not in records]
    extra = [
        label
        for label in order
        if label not in manifest_entries and label not in one_off_labels
    ]
    if missing:
        problems.append(
            "manifest snapshot"
            + ("s" if len(missing) > 1 else "")
            + " "
            + ", ".join(repr(label) for label in missing)
            + (" are" if len(missing) > 1 else " is")
            + " missing from the history sources"
        )
    if extra:
        problems.append(
            "history source"
            + ("s" if len(extra) > 1 else "")
            + " "
            + ", ".join(repr(label) for label in extra)
            + (" match" if len(extra) > 1 else " matches")
            + " no snapshot in sdk-sources.json (register the snapshot, or "
            "re-derive one-off evidence with --allow-unregistered-sources)"
        )
    for label in manifest_order:
        snapshot = manifest_entries[label]
        source = records.get(label)
        if source is None:
            continue
        files = snapshot.get("files")
        if not isinstance(files, dict) or not files:
            problems.append(
                f"manifest snapshot {label!r} records no per-file header hashes"
            )
            files = {}
        declared = snapshot_headers(manifest, snapshot)
        unhashed = [name for name in declared if name not in files]
        if unhashed:
            problems.append(
                f"manifest snapshot {label!r} declares "
                + ", ".join(repr(name) for name in unhashed)
                + " without a recorded hash"
            )
        history_headers = source["headers"]
        for name in sorted(set(files) - set(history_headers)):
            problems.append(
                f"manifest snapshot {label!r} header {name!r} is missing from "
                "the history source"
            )
        for name in sorted(set(history_headers) - set(files)):
            problems.append(
                f"history source {label!r} records header {name!r} that the "
                "manifest does not list"
            )
        for name in sorted(set(files) & set(history_headers)):
            if files[name] != history_headers[name]:
                problems.append(
                    f"snapshot {label!r} header {name!r} history digest "
                    f"{history_headers[name]} does not match manifest digest "
                    f"{files[name]}"
                )
        if snapshot.get("local") is True:
            if source.get("commit") is not None:
                problems.append(
                    f"manifest snapshot {label!r} is local without a commit, "
                    "but the history source records commit "
                    f"{source['commit']!r}"
                )
            elif source.get("local") is not True:
                problems.append(
                    f"manifest snapshot {label!r} is local without a commit, "
                    "but the history source is not marked local"
                )
        else:
            manifest_commit = snapshot.get("commit")
            history_commit = source.get("commit")
            if source.get("local") is True:
                problems.append(
                    f"history source {label!r} is marked local, but the manifest "
                    f"pins commit {manifest_commit!r}"
                )
            elif history_commit is None:
                problems.append(
                    f"history source {label!r} has no commit, but the manifest "
                    f"pins commit {manifest_commit!r}"
                )
            elif history_commit != manifest_commit:
                problems.append(
                    f"history source {label!r} commit {history_commit!r} does "
                    f"not match manifest commit {manifest_commit!r}"
                )
    manifest_sequence = [label for label in order if label in manifest_entries]
    if not missing and not extra and manifest_sequence != manifest_order:
        problems.append(
            "history source order "
            + ", ".join(repr(label) for label in manifest_sequence)
            + " does not match the manifest snapshot order "
            + ", ".join(repr(label) for label in manifest_order)
        )
    if problems:
        raise SourceError(f"{context}: " + "; ".join(problems))
