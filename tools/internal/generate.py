"""Generate Windows x64 ABI wrappers from the supplied per-slot signature evidence.

No original SteamShim DLL is loaded by the generated projects. Forwarders call
the real Steam interface, matching the corresponding recovered method body.
Run with Python 3.10+; no packages required.
"""

import json
import os
import re
from pathlib import Path

import steam_abi
from steam_abi import TOLERANT_ARGUMENTS, annotations, parse
from steam_catalog import flatten_imported, load_base_methods, load_imported_document
import steam_sources

ROOT = Path(__file__).resolve().parents[2]
REPORTS = Path(os.environ.get("STEAMSHIM_GENERATION_REPORTS", ROOT / "artifacts/reports/generation"))
REPORTS.mkdir(parents=True, exist_ok=True)
# The base catalog keeps the curated RVA/overload evidence. Imported versions
# are generated data from tools/internal/import_catalog.py and deliberately carry no
# historical RVA. Legacy RVA tables must never consume them.
BASE_METHODS, OVERLOAD_FIXES = load_base_methods()
METHODS = BASE_METHODS + flatten_imported(load_imported_document())
NATIVE_SOURCE = ROOT / "src/SteamShim.Native"

# These recovered operations only test whether the query exists. Their SDK
# arguments remain on the ABI entry points, but the shared implementation needs
# only the workshop context and query handle.
WORKSHOP_QUERY_CHECKS = {
    "GetQueryUGCNumTags",
    "GetQueryUGCNumAdditionalPreviews",
    "GetQueryUGCNumKeyValueTags",
    "AddRequiredTag",
    "AddRequiredTagGroup",
    "AddExcludedTag",
    "SetReturnOnlyIDs",
    "SetReturnKeyValueTags",
    "SetReturnLongDescription",
    "SetReturnMetadata",
    "SetReturnChildren",
    "SetReturnAdditionalPreviews",
    "SetReturnTotalOnly",
    "SetReturnPlaytimeStats",
    "SetLanguage",
    "SetAllowCachedResponse",
    "SetCloudFileNameFilter",
    "SetMatchAnyTag",
    "SetSearchText",
    "SetRankedByTrendDays",
    "SetTimeCreatedDateRange",
    "SetTimeUpdatedDateRange",
    "AddRequiredKeyValueTag",
}

# Keep the full SDK signature on the ABI entry point. These operations need no
# extra handwritten adapter between the entry point and the typed buffer helper.
# Bind only the arguments used by each private implementation. Context/runtime
# lookups remain in the entry point, even when their values are not forwarded.
LOCAL_OPERATION_CALLS = {
    "InventoryGetResultItems": "ReadInventoryItems(inventory, p0, p1, p2)",
    "InventoryGetAllItems": "CreateAllInventoryItems(inventory, callbacks, p0)",
    "InventoryGetItemsByID": "CreateInventoryItemsById(inventory, callbacks, p0, p1, p2)",
    "InventorySerializeResult": "SerializeInventoryResult(inventory, p0, p1, p2)",
    "InventoryDeserializeResult": "DeserializeInventoryResult(inventory, callbacks, p0, p1, p2)",
    "InventoryGrantPromoItems": "CreateAllInventoryItems(inventory, callbacks, p0)",
    "InventoryAddPromoItem": "CreateAllInventoryItemsForDefinition(inventory, callbacks, p0, p1)",
    "InventoryTriggerItemDrop": "CreateAllInventoryItemsForDefinition(inventory, callbacks, p0, p1)",
    "InventoryGetItemDefinitionIDs": "CopyInventoryDefinitionIds(inventory, p0, p1)",
    "InventoryGetItemDefinitionProperty": "CopyInventoryDefinitionProperty(inventory, p0, p1, p2, p3)",
    "InventoryGetItemsWithPrices": "CopyInventoryPrices(inventory, p0, p1, p2, p3)",
    "InventoryGetResultStatus": "InventoryGetResultStatus(inventory, p0)",
    "InventoryGetResultTimestamp": "InventoryGetResultTimestamp(inventory, p0)",
    "InventoryCheckResultSteamID": "InventoryCheckResultSteamID(inventory, p0, p1)",
    "InventoryDestroyResult": "InventoryDestroyResult(inventory, callbacks, p0)",
    "InventoryLoadItemDefinitions": "InventoryLoadItemDefinitions(callbacks)",
    "InventoryRequestEligiblePromoItemDefinitionsIDs": "InventoryRequestEligiblePromoItemDefinitionsIDs(callbacks, p0)",
    "InventoryRequestPrices": "InventoryRequestPrices(callbacks)",
    "InventoryGetNumItemsWithPrices": "InventoryGetNumItemsWithPrices(inventory)",
    "InventoryGetItemPrice": "InventoryGetItemPrice(inventory, p0, p1, p2)",
    "InventoryTradeItems": "InventoryTradeItems(inventory, callbacks, p0, p2, p3, p4, p5, p6, p7)",
    "InventoryStartUpdateProperties": "InventoryStartUpdateProperties(inventory, callbacks)",
    "InventoryRemoveProperty": "InventoryRemoveProperty(inventory, p0, p1, p2)",
    "InventorySetPropertyFloat": "InventorySetPropertyFloat(inventory, p0, p1, p2, p3)",
    "InventorySetPropertyInt64": "InventorySetPropertyInt64(inventory, p0, p1, p2, p3)",
    "InventorySetPropertyBool": "InventorySetPropertyBool(inventory, p0, p1, p2, p3)",
    "InventorySetPropertyString": "InventorySetPropertyString(inventory, p0, p1, p2, p3)",
    "WorkshopCreateQueryUGCDetailsRequest": "WorkshopCreateQueryUGCDetailsRequest(workshop, p0, p1)",
    "WorkshopSendQueryUGCRequest": "WorkshopSendQueryUGCRequest(workshop, p0)",
    "WorkshopGetQueryUGCTag": "WorkshopGetQueryUGCTag(workshop, p0, p3, p4)",
    "WorkshopGetQueryUGCTagDisplayName": "WorkshopGetQueryUGCTagDisplayName(workshop, p0, p3, p4)",
    "WorkshopGetQueryUGCMetadata": "WorkshopGetQueryUGCMetadata(workshop, p0, p2, p3)",
    "WorkshopGetQueryUGCChildren": "WorkshopGetQueryUGCChildren(workshop, p0, p2, p3)",
    "WorkshopGetQueryUGCStatistic": "WorkshopGetQueryUGCStatistic(workshop, p0, p3)",
    "WorkshopGetQueryUGCKeyValueTagByKey": "WorkshopGetQueryUGCKeyValueTagByKey(workshop, p0, p2, p3, p4)",
    "WorkshopGetQueryUGCKeyValueTagByIndex": "WorkshopGetQueryUGCKeyValueTagByIndex(workshop, p0, p3, p4, p5, p6)",
    "WorkshopReleaseQueryUGCRequest": "WorkshopReleaseQueryUGCRequest(workshop, p0)",
    "WorkshopRequestUGCDetails": "WorkshopRequestUGCDetails(workshop, config, p0)",
    "WorkshopGetNumSubscribedItems": "WorkshopGetNumSubscribedItems(workshop)",
    "WorkshopGetSubscribedItems": "WorkshopGetSubscribedItems(workshop, p0, p1)",
    "WorkshopGetItemState": "WorkshopGetItemState(workshop, p0)",
    "WorkshopGetItemInstallInfo": "WorkshopGetItemInstallInfo(workshop, p0, p1, p2, p3, p4)",
}
LOCAL_OPERATION_CONSTANTS = {
    "InventoryGetResultItemProperty": "return InventoryGetResultItemProperty(inventory, p0, p1, p2, p3, p4);",
    "InventoryGenerateItems": "return 0;",
    "InventorySendItemDropHeartbeat": "return;",
    # Local inventory has no promo definitions; report success with an empty
    # result list and honor the out-count contract (p2 is the size pointer).
    "InventoryGetEligiblePromoItemDefinitionIDs": "if (p2 == 0) return 0; *(uint*)p2 = 0; return 1;",
    "InventoryStartPurchase": "return 0;",
    "WorkshopGetItemUpdateProgress": "return 0;",
}

# Curated lower bounds for catalog adapters whose RVA, legacy-table, or
# struct-layout evidence proves an older ABI differed. This is evidence, not
# handler logic, and therefore lives in data. The archive-derived lower bounds
# in abi-history.json are merged with these values using max(): imports can
# tighten a gate but never weaken an audited one.
ABI_OVERRIDES_PATH = ROOT / "build/metadata/abi-overrides.json"
ABI_MINIMUM_VERSIONS = {}
if not ABI_OVERRIDES_PATH.exists():
    raise FileNotFoundError(
        f"{ABI_OVERRIDES_PATH}: curated ABI gate evidence is required"
    )
ABI_OVERRIDES = json.loads(ABI_OVERRIDES_PATH.read_text(encoding="utf-8-sig"))
if ABI_OVERRIDES.get("schema") != "steamshim.abi-overrides/1":
    raise ValueError(
        f"{ABI_OVERRIDES_PATH}: unsupported schema {ABI_OVERRIDES.get('schema')!r}"
    )
for _override in ABI_OVERRIDES.get("gates", []):
    _override_interface = _override.get("interface")
    _override_slot = _override.get("slot")
    _override_minimum = _override.get("minimumVersion")
    _override_method = _override.get("method")
    if (
        not isinstance(_override_interface, str)
        or not isinstance(_override_slot, int)
        or not isinstance(_override_minimum, int)
        or not isinstance(_override_method, str)
    ):
        raise ValueError(f"{ABI_OVERRIDES_PATH}: incomplete ABI override {_override!r}")
    _override_key = (_override_interface, _override_slot)
    if _override_key in ABI_MINIMUM_VERSIONS:
        raise ValueError(f"{ABI_OVERRIDES_PATH}: duplicate ABI override {_override_key}")
    ABI_MINIMUM_VERSIONS[_override_key] = _override_minimum

for (_abi_interface, _abi_slot), _abi_minimum in ABI_MINIMUM_VERSIONS.items():
    _abi_matches = [
        m for m in METHODS if m["interface"] == _abi_interface and m["slot"] == _abi_slot
    ]
    if len(_abi_matches) != 1:
        raise ValueError(
            f"ABI-gated adapter {( _abi_interface, _abi_slot )} must match exactly one catalog "
            f"method by interface and slot (matched {len(_abi_matches)})."
        )
    if _abi_matches[0]["classification"] == "direct_forwarder":
        raise ValueError(
            f"ABI-gated adapter {( _abi_interface, _abi_slot )} is a direct forwarder; "
            "the gate only applies to generated emulated/adapted adapters."
        )
    _override_method = next(
        (
            gate.get("method")
            for gate in ABI_OVERRIDES.get("gates", [])
            if (gate.get("interface"), gate.get("slot"))
            == (_abi_interface, _abi_slot)
        ),
        None,
    )
    if _override_method != _abi_matches[0]["method"]:
        raise ValueError(
            f"{ABI_OVERRIDES_PATH}: gate {(_abi_interface, _abi_slot)} names "
            f"{_override_method!r}, but the catalog method is "
            f"{_abi_matches[0]['method']!r}."
        )
    if not isinstance(_abi_minimum, int) or _abi_minimum <= 0:
        raise ValueError(
            f"ABI-gated adapter {( _abi_interface, _abi_slot )} needs a positive minimum version."
        )

# Archived SDK header history ( generated by tools/internal/derive_abi_history.py ).
# For every catalog method it records the archived interface versions that do
# not expose the catalog ABI or the required struct/class layout. The highest
# such version + 1 is a lower bound for the catalog adapter's minimum version.
# We merge that lower bound with the curated gate using max(): header evidence
# can tighten a gate but never weaken an audited one. Layout evidence is
# declaration-level ( fields, array bounds, packing, nested types ); curated
# gates remain the authority where no archived declaration is available.
ABI_HISTORY_PATH = ROOT / "build/metadata/abi-history.json"
ABI_HISTORY_GATES = {}
ABI_HISTORY = None
if ABI_HISTORY_PATH.exists():
    ABI_HISTORY = json.loads(ABI_HISTORY_PATH.read_text(encoding="utf-8-sig"))
    if ABI_HISTORY.get("schema") != "steamshim.abi-history/2":
        raise ValueError(
            f"{ABI_HISTORY_PATH}: unsupported schema {ABI_HISTORY.get('schema')!r}"
        )
    for _history_interface, _history_slots in ABI_HISTORY.get("catalogGates", {}).items():
        for _history_slot, _history_entry in _history_slots.items():
            try:
                _history_slot_number = int(_history_slot)
            except ValueError as error:
                raise ValueError(
                    f"{ABI_HISTORY_PATH}: invalid slot {_history_slot!r} "
                    f"for {_history_interface}"
                ) from error
            _history_gate = _history_entry.get("derivedMinimumVersion", 0)
            if not isinstance(_history_gate, int) or _history_gate < 0:
                raise ValueError(
                    f"{ABI_HISTORY_PATH}: invalid derived minimum version for "
                    f"{( _history_interface, _history_slot_number )}"
                )
            ABI_HISTORY_GATES[(_history_interface, _history_slot_number)] = _history_entry

# Bind the header evidence recorded in abi-history.json to the current snapshot
# manifest. A history derived from other snapshot commits, header sets or local
# snapshots must never feed gates into the generated tables.
SDK_SOURCES_PATH = ROOT / "build/metadata/sdk-sources.json"
STRUCT_TARGETS_PATH = ROOT / "build/metadata/struct-targets.json"
if ABI_HISTORY is not None:
    try:
        _sdk_sources = steam_sources.load_manifest(SDK_SOURCES_PATH)
        steam_sources.validate_history_sources(
            _sdk_sources,
            ABI_HISTORY.get("sources"),
            str(ABI_HISTORY_PATH),
        )
    except (steam_sources.SourceError, OSError, UnicodeError) as error:
        raise ValueError(
            "ABI history evidence sources are stale or inconsistent with "
            f"{SDK_SOURCES_PATH}: {error}; rerun tools/steam-tools.ps1 "
            "abi-history --download for manifest evidence, or re-derive one-off "
            "evidence with the same --snapshot/--headers-root arguments plus "
            "--allow-unregistered-sources, then tools/steam-tools.ps1 generate."
        ) from error

# Bind the layout evidence to the current struct targets and the catalog
# classification. A target added, removed or changed without a new derive run
# would leave the manual/layout-sensitive flags, the tracked set and the
# manual target records stale, so the layout gate could be too low.
if ABI_HISTORY is not None:
    try:
        _struct_targets, _struct_target_records = steam_sources.load_struct_targets(
            STRUCT_TARGETS_PATH
        )
        steam_sources.validate_history_struct_targets(
            ABI_HISTORY,
            METHODS,
            _struct_targets,
            _struct_target_records,
            context=str(ABI_HISTORY_PATH),
        )
    except (steam_sources.SourceError, OSError, UnicodeError) as error:
        raise ValueError(
            "ABI history evidence for struct targets is stale or inconsistent "
            f"with {STRUCT_TARGETS_PATH} and the catalog classification: {error}; "
            "rerun tools/steam-tools.ps1 abi-history after changing "
            "struct-targets.json and before tools/steam-tools.ps1 generate."
        ) from error

# Interface versions covered by header evidence or the audited/imported
# catalog. Strict ABI mode ( opt-in ) uses this as an upper bound: newer
# versions still go through the pass-through table, but no catalog adapter is
# mounted until evidence for them has been imported.
ABI_EVIDENCE_UPPER_BOUNDS = {}
if ABI_HISTORY is not None:
    for _family, _versions in ABI_HISTORY.get("interfaces", {}).items():
        for _entry in _versions.values():
            _version_number = _entry.get("versionNumber")
            if isinstance(_version_number, int):
                ABI_EVIDENCE_UPPER_BOUNDS[_family] = max(
                    ABI_EVIDENCE_UPPER_BOUNDS.get(_family, 0), _version_number
                )
for _method in METHODS:
    _match = re.match(r"^(.*?)(\d+)$", _method["interface"])
    if _match:
        _family = _match.group(1)
        _version_number = int(_match.group(2))
        ABI_EVIDENCE_UPPER_BOUNDS[_family] = max(
            ABI_EVIDENCE_UPPER_BOUNDS.get(_family, 0), _version_number
        )

def _normalized_signature(signature):
    return " ".join(signature.split())


def _history_evidence_error(key, detail):
    raise ValueError(
        f"ABI history evidence for catalog method {key} is stale or inconsistent "
        f"({detail}); rerun tools/steam-tools.ps1 abi-history after changing the catalog "
        "and before tools/steam-tools.ps1 generate."
    )


def _sorted_unique_nonnegative_ints(value):
    return (
        isinstance(value, list)
        and all(
            isinstance(item, int) and not isinstance(item, bool) and item >= 0
            for item in value
        )
        and value == sorted(set(value))
    )


def validate_catalog_history_evidence(method, evidence):
    """Bind one catalog method to the header-derived ABI history entry.

    A history file that was derived from a different catalog signature,
    method name, ABI flag or layout summary must never feed gates into the
    generated tables. The curated overrides in abi-overrides.json stay
    separate and are merged with max() after this validation.
    """
    key = (method["interface"], method["slot"])
    if not isinstance(evidence, dict):
        _history_evidence_error(key, "missing history entry")
    if evidence.get("method") != method["method"]:
        _history_evidence_error(
            key,
            f"method name {evidence.get('method')!r} does not match {method['method']!r}",
        )
    if evidence.get("signature") != _normalized_signature(method["signature"]):
        _history_evidence_error(key, "signature differs from the catalog signature")
    returns, arguments, _ = parse(method)
    expected_stable, expected_tolerant = steam_abi.abi_flags(returns, arguments)
    for flag, expected in (
        ("abiStable", expected_stable),
        ("tolerantEligible", expected_tolerant),
    ):
        value = evidence.get(flag)
        if not isinstance(value, bool) or value != expected:
            _history_evidence_error(key, f"{flag} is {value!r}, expected {expected}")

    signature_incompatible = evidence.get("signatureIncompatibleVersions")
    layout_incompatible = evidence.get("layoutIncompatibleVersions")
    incompatible = evidence.get("incompatibleVersions")
    if not (
        _sorted_unique_nonnegative_ints(signature_incompatible)
        and _sorted_unique_nonnegative_ints(layout_incompatible)
        and _sorted_unique_nonnegative_ints(incompatible)
    ):
        _history_evidence_error(key, "version lists are not sorted unique integers")
    if incompatible != sorted(set(signature_incompatible) | set(layout_incompatible)):
        _history_evidence_error(
            key, "incompatibleVersions does not match the signature/layout union"
        )
    derived = evidence.get("derivedMinimumVersion")
    expected_derived = (incompatible[-1] + 1) if incompatible else 0
    if (
        not isinstance(derived, int)
        or isinstance(derived, bool)
        or derived != expected_derived
    ):
        _history_evidence_error(
            key, "derivedMinimumVersion does not match incompatibleVersions"
        )
    version_match = re.match(r"^(.*?)(\d+)$", method["interface"])
    if version_match:
        catalog_version = int(version_match.group(2))
        if any(
            version >= catalog_version
            for version in signature_incompatible + layout_incompatible
        ):
            _history_evidence_error(
                key, "incompatible versions are not older than the catalog version"
            )

    dependencies = evidence.get("structDependencies")
    if not isinstance(dependencies, list):
        _history_evidence_error(key, "structDependencies is not a list")
    dependency_names = []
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
            _history_evidence_error(key, "struct dependency record is malformed")
        name = dependency["name"]
        if name in dependency_names:
            _history_evidence_error(key, f"duplicate struct dependency {name!r}")
        if not re.search(r"\b" + re.escape(name) + r"\b", method["signature"]):
            _history_evidence_error(
                key, f"struct dependency {name!r} is not referenced by the signature"
            )
        dependency_names.append(name)
    if dependency_names != sorted(dependency_names):
        _history_evidence_error(key, "struct dependencies are not sorted by name")
    if method.get("classification") == "direct_forwarder" and dependencies:
        _history_evidence_error(key, "direct forwarders must not carry layout dependencies")

    layout_sensitive_names = {
        dependency["name"]
        for dependency in dependencies
        if dependency["layoutSensitive"]
    }
    layout_baseline = evidence.get("layoutBaseline")
    layout_changes = evidence.get("layoutChanges")
    if not isinstance(layout_changes, list):
        _history_evidence_error(key, "layoutChanges is not a list")
    if layout_sensitive_names:
        if not isinstance(layout_baseline, str) or not layout_baseline:
            _history_evidence_error(
                key, "layout-sensitive dependencies need a layout baseline snapshot"
            )
    else:
        if layout_baseline is not None:
            _history_evidence_error(
                key, "layout baseline exists without a layout-sensitive dependency"
            )
        if layout_incompatible or layout_changes:
            _history_evidence_error(
                key, "layout evidence exists without a layout-sensitive dependency"
            )
    change_versions = set()
    for change in layout_changes:
        if (
            not isinstance(change, dict)
            or not isinstance(change.get("struct"), str)
            or not isinstance(change.get("version"), int)
            or isinstance(change.get("version"), bool)
            or not all(
                isinstance(change.get(field), str) and change[field]
                for field in (
                    "baselineSnapshot",
                    "olderSnapshot",
                    "baselineHash",
                    "olderHash",
                )
            )
        ):
            _history_evidence_error(key, "layout change record is malformed")
        if change["struct"] not in layout_sensitive_names:
            _history_evidence_error(
                key,
                f"layout change names untracked struct {change['struct']!r}",
            )
        if change["baselineSnapshot"] != layout_baseline:
            _history_evidence_error(
                key, "layout change baseline does not match the layout baseline"
            )
        if change["version"] not in layout_incompatible:
            _history_evidence_error(
                key, "layout change version is not listed as layout-incompatible"
            )
        change_versions.add(change["version"])
    if change_versions != set(layout_incompatible):
        _history_evidence_error(
            key, "layoutChanges do not cover layoutIncompatibleVersions exactly"
        )


# Every catalog method ( base and imported ) must bind to the history entry
# derived from its current name/signature, and the history must not carry
# entries for methods the catalog no longer has. Imported versions still
# require an entry even when no history file was supplied.
_CATALOG_METHOD_KEYS = set()
for _catalog_method in METHODS:
    _catalog_key = (_catalog_method["interface"], _catalog_method["slot"])
    if _catalog_key in _CATALOG_METHOD_KEYS:
        raise ValueError(f"duplicate catalog method slot {_catalog_key}")
    _CATALOG_METHOD_KEYS.add(_catalog_key)
    if ABI_HISTORY is not None:
        validate_catalog_history_evidence(
            _catalog_method, ABI_HISTORY_GATES.get(_catalog_key)
        )
    elif _catalog_method.get("imported"):
        _history_evidence_error(_catalog_key, "missing history entry")
if ABI_HISTORY is not None:
    _stale_history_keys = sorted(set(ABI_HISTORY_GATES) - _CATALOG_METHOD_KEYS)
    if _stale_history_keys:
        _history_evidence_error(
            _stale_history_keys[0],
            "history entry matches no current catalog method"
            + (
                f" ({len(_stale_history_keys)} stale entries)"
                if len(_stale_history_keys) > 1
                else ""
            ),
        )


def rule(m, cs_call):
    """Return the C# method body and its implementation category."""
    iface, name, rva = (m["interface"], m["method"], m["rva"])
    if m.get("imported") and not m.get("handlerReuse"):
        # An automatically imported method without an audited handler is a
        # plain forwarder. Do not let a family/name heuristic in this function
        # silently reinterpret a new overload.
        return (cs_call + ";", "direct_forward")
    c = "Runtime.Configuration"
    if iface.startswith("ISteamInventory") or (
        iface.startswith("ISteamUGC") and m["classification"] != "direct_forwarder"
    ):
        domain = "Inventory" if iface.startswith("ISteamInventory") else "Workshop"
        returns, args, _ = parse(m)
        handler = operation_name(m)
        values = ", ".join(f"p{i}" for i in range(len(args)))
        context = (
            "var inventory = GetInterfaceContext(self).Inventory; var callbacks = Runtime.Callbacks;"
            if domain == "Inventory"
            else "var workshop = GetInterfaceContext(self).Workshop; var config = Runtime.Configuration;"
        )
        prefix = "inventory, callbacks" if domain == "Inventory" else "workshop, config"
        call = LOCAL_OPERATION_CALLS.get(
            handler, f"{handler}({prefix}" + (", " + values if values else "") + ")"
        )
        if domain == "Workshop" and name in WORKSHOP_QUERY_CHECKS:
            # Retain both context lookups above, including the configuration
            # access, to preserve initialization/error behavior and lock scope.
            call = "WorkshopQueryExists(workshop, p0)"
        if domain == "Workshop" and name in {
            "CreateQueryUserUGCRequest",
            "CreateQueryAllUGCRequest",
        }:
            call = "CreateWorkshopQuery(workshop)"
        if domain == "Workshop" and name == "GetQueryUGCAdditionalPreview" and len(args) >= 8:
            call = (
                "CopyWorkshopAdditionalPreview("
                "workshop, config, p0, p1, p2, p3, p4, p5, p6, p7)"
            )
        elif domain == "Workshop" and name in {
            "GetQueryUGCPreviewURL",
            "GetQueryUGCAdditionalPreview",
        }:
            url_index = 2 if name == "GetQueryUGCPreviewURL" else 3
            call = f"CopyWorkshopPreviewUrl(workshop, config, p0, p{url_index}, p{url_index + 1})"
        body = LOCAL_OPERATION_CONSTANTS.get(handler)
        if body is None:
            body = call + "; return;" if returns == "void" else "return " + call + ";"
        return ("lock (SynchronizationRoot) { " + context + body + " }", "recovered_local")
    # Name-based versions of the historical RVA constants. The RVA checks
    # below encoded the same behavior for the curated catalog, but RVAs do not
    # exist for auto-imported interface versions. Keep the handlers portable.
    if iface.startswith("ISteamApps") and name == "BIsSubscribed":
        return ("return 1;", "recovered_constant")
    if iface.startswith("ISteamApps") and name in {
        "BIsSubscribedFromFamilySharing",
        "BIsTimedTrial",
        "GetBetaInfo",
        "SetActiveBeta",
        "GetNumBetas",
    }:
        return ("return 0;", "recovered_constant")
    if iface.startswith("ISteamRemoteStorage") and name in {
        "IsCloudEnabledForAccount",
        "IsCloudEnabledForApp",
    }:
        return ("return 1;", "recovered_constant")
    if iface.startswith("ISteamUserStats") and name == "UpdateAvgRateStat":
        return ("return 1;", "recovered_constant")
    if iface.startswith("ISteamApps"):
        if name in {
            "BIsSubscribedApp",
            "BIsDlcInstalled",
            "BIsAppInstalled",
            "SetDlcContext",
        }:
            return (f"return ToNativeBool({c}.Owns(p0));", "recovered_local")
        # steam_api probes MarkContentCorrupt during init; forwarding to the
        # real client aborts that init in a fake user context ( downstream
        # checks then fail ). Emulate the original: return 1, no effect.
        if name == "MarkContentCorrupt":
            return ("return 1;", "recovered_constant")
        # Forwarding RequestAppProofOfPurchaseKey yields a real callback handle
        # that never gets an answer in the fake context - steam_api then waits
        # and retries forever and SteamAPI_Init fails. 0 = k_uAPICallInvalid:
        # no handle, no wait loop.
        if name == "RequestAppProofOfPurchaseKey":
            return ("return 0;", "recovered_constant")
        if name == "GetCurrentGameLanguage":
            return (f"return GetUtf8Pointer({c}.Language);", "recovered_local")
        if name == "GetDLCCount":
            return (f"return {c}.Dlcs.Count;", "recovered_local")
        if name == "GetAppBuildId":
            return (f"return {c}.BuildId;", "recovered_local")
        if name == "GetInstalledDepots":
            return ("return 0;", "recovered_local")
        if name == "GetEarliestPurchaseUnixTime":
            return (
                "return unchecked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1337));",
                "recovered_local",
            )
        if name == "BGetDLCDataByIndex":
            return (
                f"if (p0 < 0 || p0 >= {c}.Dlcs.Count || p1 == 0 || p2 == 0) return 0; var dlc = {c}.Dlcs[p0]; *(uint*)p1 = dlc.Id; *(byte*)p2 = 1; CopyUtf8String(dlc.Name, p3, p4); return 1;",
                "recovered_local",
            )
        if name == "GetAppInstallDir":
            return (
                f"if(p1==0)return 0; CopyUtf8String({c}.InstallDir, p1, checked((int)p2)); return (uint)System.Text.Encoding.UTF8.GetByteCount({c}.InstallDir);",
                "recovered_local",
            )
    if iface.startswith("ISteamAppTicket"):
        return (cs_call.replace("p0,", f"{c}.FakeAppId,") + ";", "adapted_forward")
    if iface.startswith("ISteamUser0") and name == "BLoggedOn":
        return (
            f"var result = {cs_call.removeprefix('return ')}; DebugLog($\"BLoggedOn -> {{result}}\"); return result;",
            "adapted_forward",
        )
    if iface.startswith("ISteamUser0") and name == "UserHasLicenseForApp":
        return (f"return {c}.Owns(p1) ? 0 : 1;", "recovered_local")
    if iface.startswith("ISteamUser0") and name == "GetSteamID":
        return (
            f"var result = {cs_call.removeprefix('return ')}; if (p0 != 0) Runtime.SteamId = *(ulong*)p0; return result;",
            "adapted_forward",
        )
    if iface.startswith("ISteamUser0") and name == "TrackAppUsageEvent":
        returns, arguments, _ = parse(m)
        if returns != "void" or not arguments or arguments[0] != "ulong":
            raise ValueError(
                f"{iface} {name}: TrackAppUsageEvent needs the audited CGameID shape"
            )
        # CGameID has a user-defined copy constructor. On x64 MSVC therefore
        # passes it by hidden pointer ( the game -> shim parameter is a pointer
        # and the shim passes a pointer to an independent local copy ). On x86
        # the vtable method receives the 8-byte value in the argument area.
        # cs_call is the x86/value shape; the x64 branch keeps the pointer copy.
        x64_types = ", ".join(["nint", "nint"] + arguments[1:] + [returns])
        x64_values = ", ".join(
            ["GetOriginalInterface(self)", "(nint)(&gameId)"]
            + [f"p{index}" for index in range(1, len(arguments))]
        )
        x64_call = (
            f"((delegate* unmanaged[Cdecl]<{x64_types}>)"
            f"GetOriginalMethodMapped(self, {m['slot']}))({x64_values})"
        )
        return (
            "\n#if STEAMSHIM_X86\n"
            + cs_call
            + ";\n#else\n"
            + "var gameId = *(ulong*)p0; "
            + x64_call
            + ";\n#endif\n",
            "adapted_forward",
        )
    if iface.startswith("ISteamUser0") and name == "GetAuthSessionTicket":
        # The generated body calls GetOriginalMethodMapped(self, 13): newer
        # versions can remount it through the wrapper slot map, while the ABI
        # gate still protects older interface versions.
        return (
            f"var result = {cs_call.removeprefix('return ')}; if(p0 != 0 && p2 != 0 && p1 >= 0) result=Runtime.Tickets.ProcessSession(new Span<byte>((void*)p0,p1),ref *(uint*)p2,result); return result;",
            "adapted_forward",
        )
    # GetAuthTicketForWebApi still forwards to the real client: the ticket is
    # delivered asynchronously in GetTicketForWebApiResponse_t ( callback 168 ),
    # so the AppID rewrite happens when CallbackExports.GetCallback forwards
    # that callback, not inside this stub.
    if iface.startswith("ISteamClient"):
        if name.startswith("GetISteam") and m["classification"] != "direct_forwarder":
            index = 1 if name == "GetISteamUtils" else 2
            return (
                f"var result = {cs_call.removeprefix('return ')}; DebugLog($\"GetISteam* {{ReadUtf8String(p{index})}} -> 0x{{result:X}}\"); return Wrap(result, ReadUtf8String(p{index}));",
                "adapted_forward",
            )
        if name == "ConnectToGlobalUser":
            return (
                f"var result = {cs_call.removeprefix('return ')}; DebugLog($\"ConnectToGlobalUser -> {{result}}\"); LastSteamPipe = p0; LastSteamUser = result; FixConfiguration.ApplyEnvironment({c}.ConnectedEnvironment()); return result;",
                "adapted_forward",
            )
        if name == "CreateSteamPipe":
            return (
                f"var result = {cs_call.removeprefix('return ')}; DebugLog($\"CreateSteamPipe -> {{result}}\"); return result;",
                "adapted_forward",
            )
    if iface.startswith("ISteamFriends") and name == "GetPersonaName":
        # Emulation: the real client returns NULL in the fake user context,
        # which crashes Steamworks.NET's Utf8StringPointer cast. Wrap() reads
        # Runtime.PersonaName from the original ( with the account fallback );
        # the stub guards the fallback itself and logs every hit.
        return (
            'if (Runtime.PersonaName == null) { Runtime.PersonaName = ResolveSteamAccountName(); } DebugLog($"GetPersonaName -> \'{Runtime.PersonaName}\'"); return GetScratchUtf8Pointer(Runtime.PersonaName, ScratchChannel.PersonaName);',
            "recovered_local",
        )
    if iface.startswith("ISteamFriends") and name == "GetFriendGamePlayed":
        return (
            f"var result = {cs_call.removeprefix('return ')}; if (result != 0 && p1 != 0) *(ulong*)p1 = {c}.RewriteFriendGame(*(ulong*)p1); return result;",
            "adapted_forward",
        )
    if iface.startswith("ISteamUtils"):
        if name == "GetAppID":
            return (
                f'return {c}.Enabled("Utils") ? {c}.RealAppId : {c}.FakeAppId;',
                "recovered_local",
            )
        if name == "IsAPICallCompleted":
            return (
                f"if (Runtime.Callbacks.IsLocalCall(p0)) {{ if(p1==0)return 0; var done = Runtime.Callbacks.IsCompleted(p0, out var failed); if (done) *(byte*)p1 = ToNativeBool(failed); return ToNativeBool(done); }} {cs_call};",
                "adapted_forward",
            )
        if name == "GetAPICallFailureReason":
            return (
                f"if (Runtime.Callbacks.TryGetCallFailureReason(p0, out var reason)) return reason; {cs_call};",
                "adapted_forward",
            )
        if name == "GetAPICallResult":
            return (
                f"if (Runtime.Callbacks.IsLocalCall(p0)) {{ if (p2 < 0 || p1 == 0 || p4 == 0) return 0; var done = Runtime.Callbacks.TryGet(p0, p3, new Span<byte>((void*)p1, p2), out var failed); if (done) *(byte*)p4 = ToNativeBool(failed); return ToNativeBool(done); }} {cs_call};",
                "adapted_forward",
            )
    if iface.startswith("ISteamRemoteStorage"):
        if name == "FileWrite":
            return (
                "return ToNativeBool(Runtime.Storage.Write(ReadUtf8String(p0), new ReadOnlySpan<byte>((void*)p1, p2)));",
                "recovered_local",
            )
        if name == "FileRead":
            return (
                "return Runtime.Storage.Read(ReadUtf8String(p0), new Span<byte>((void*)p1, p2));",
                "recovered_local",
            )
        operations = {
            "FileExists": "Exists",
            "FilePersisted": "Exists",
            "FileForget": "Delete",
            "FileDelete": "Delete",
        }
        if name in operations:
            cc = operations[name]
            return (
                f"return ToNativeBool(Runtime.Storage.{cc}(ReadUtf8String(p0)));",
                "recovered_local",
            )
        if name in {"GetFileSize", "GetFileTimestamp"}:
            cc = "Size" if name == "GetFileSize" else "Timestamp"
            return (
                f"return Runtime.Storage.{cc}(ReadUtf8String(p0));",
                "recovered_local",
            )
        if name == "GetFileCount":
            return ("return Runtime.Storage.Files().Length;", "recovered_local")
        if name == "GetFileNameAndSize":
            return (
                'var files = Runtime.Storage.Files(); if (p0 < 0 || p0 >= files.Length) { if (p1 != 0) *(int*)p1 = 0; return GetUtf8Pointer(""); } if (p1 != 0) *(int*)p1 = Runtime.Storage.Size(files[p0]); return GetScratchUtf8Pointer(files[p0], ScratchChannel.FileName);',
                "recovered_local",
            )
        if name == "GetQuota":
            return (
                "if (p0 != 0) *(ulong*)p0 = LocalStorage.QuotaBytes; if (p1 != 0) *(ulong*)p1 = Runtime.Storage.AvailableBytes(); return ToNativeBool(p0 != 0 || p1 != 0);",
                "recovered_local",
            )
        if name == "FileWriteAsync":
            return ("return FileWriteAsync(p0, p1, p2);", "recovered_local")
        if name == "FileReadAsync":
            return ("return FileReadAsync(self,p0, p1, p2);", "recovered_local")
        if name == "FileReadAsyncComplete":
            return ("return FileReadAsyncComplete(self,p0, p1, p2);", "recovered_local")
        if name == "FileShare":
            return ("return ShareFile(p0);", "recovered_local")
        if name == "FileWriteStreamOpen":
            return (
                "return Runtime.Storage.OpenStream(ReadUtf8String(p0));",
                "recovered_local",
            )
        if name == "FileWriteStreamWriteChunk":
            return (
                "return ToNativeBool(Runtime.Storage.WriteStream(p0, new ReadOnlySpan<byte>((void*)p1,p2)));",
                "recovered_local",
            )
        if name in {"FileWriteStreamClose", "FileWriteStreamCancel"}:
            return (
                "return ToNativeBool(Runtime.Storage.CloseStream(p0));",
                "recovered_local",
            )
    if iface.startswith("ISteamUserStats"):
        integer = "int32" in m["signature"]
        cc = "Int" if integer else "Float"
        ct = "int" if integer else "float"
        if name in {"GetStat", "GetUserStat"}:
            offset = 1 if name == "GetUserStat" else 0
            return (
                f"if (p{offset + 1} == 0) return 0; *({ct}*)p{offset + 1} = Runtime.Stats.Get{cc}(ReadUtf8String(p{offset})); return 1;",
                "recovered_local",
            )
        if name == "SetStat":
            return (
                f"Runtime.Stats.Set{cc}(ReadUtf8String(p0), p1); return 1;",
                "recovered_local",
            )
        if name in {
            "GetAchievement",
            "GetAchievementAndUnlockTime",
            "GetUserAchievement",
            "GetUserAchievementAndUnlockTime",
        }:
            offset = 1 if name.startswith("GetUser") else 0
            cs = f"if (p{offset + 1} == 0) return 0; var value = Runtime.Stats.GetAchievement(ReadUtf8String(p{offset})); *(byte*)p{offset + 1} = ToNativeBool(value.Unlocked);"
            if name.endswith("UnlockTime"):
                cs = f"if (p{offset + 1} == 0 || p{offset + 2} == 0) return 0; var value = Runtime.Stats.GetAchievement(ReadUtf8String(p{offset})); *(byte*)p{offset + 1} = ToNativeBool(value.Unlocked); *(uint*)p{offset + 2} = value.Time;"
            return (cs + " return 1;", "recovered_local")
        if name in {"SetAchievement", "ClearAchievement"}:
            v = "true" if name == "SetAchievement" else "false"
            store = " StatsStored();" if name == "SetAchievement" else ""
            return (
                f"Runtime.Stats.SetAchievement(ReadUtf8String(p0), {v});{store} return 1;",
                "recovered_local",
            )
        if name in {"StoreStats", "IndicateAchievementProgress"}:
            return ("StatsStored(); return 1;", "recovered_local")
        if name == "ResetAllStats":
            return (
                "Runtime.Stats.Reset(p0 != 0); StatsStored(); return 1;",
                "recovered_local",
            )
        if name == "UploadLeaderboardScore":
            return ("return UploadScore(p0, p2);", "recovered_local")
        if name == "AttachLeaderboardUGC":
            return ("return AttachUgc(p0);", "recovered_local")
        if name == "GetLeaderboardEntryCount":
            return ("return 1;", "recovered_constant")
        if name == "RequestGlobalStats":
            return (
                f"return ResultWithId(SteamCallbackIds.GlobalStatsReceived, {c}.RealAppId);",
                "recovered_local",
            )
        if name in {"GetGlobalStat", "GetGlobalStatHistory"}:
            ct = "double" if "double" in m["signature"] else "long"
            bound = " || p2 < 8" if name.endswith("History") else ""
            return (
                f"if (p1 == 0{bound}) return 0; *({ct}*)p1 = 1337; return 1;",
                "recovered_local",
            )
        if name == "GetNumAchievements":
            return (
                "return (uint)Runtime.Schema.Achievements.Count;",
                "recovered_local",
            )
        if name == "GetAchievementName":
            # Achievement name and display attribute are distinct APIs whose
            # returned pointers are commonly held across a call to the other
            # one; they must never share a scratch channel.
            return (
                'return GetScratchUtf8Pointer(p0 < Runtime.Schema.Achievements.Count ? Runtime.Schema.Achievements[(int)p0].Name : "", ScratchChannel.AchievementName);',
                "recovered_local",
            )
        if name == "GetAchievementDisplayAttribute":
            return (
                "return GetScratchUtf8Pointer(Runtime.Schema.Attribute(ReadUtf8String(p0),ReadUtf8String(p1)), ScratchChannel.AchievementDisplayAttribute);",
                "recovered_local",
            )
        if name == "FindOrCreateLeaderboard":
            return (
                "return GetInterfaceLeaderboards(self).Create(ReadUtf8String(p0),p1,p2);",
                "recovered_local",
            )
        if name == "FindLeaderboard":
            return (
                "return GetInterfaceLeaderboards(self).Create(ReadUtf8String(p0),1,1);",
                "recovered_local",
            )
        if name == "GetLeaderboardName":
            return (
                'return GetScratchUtf8Pointer(GetInterfaceLeaderboards(self).Find(p0)?.Name ?? "", ScratchChannel.LeaderboardName);',
                "recovered_local",
            )
        if name == "GetLeaderboardSortMethod":
            return ("return GetInterfaceLeaderboards(self).Find(p0)?.Sort ?? 0;", "recovered_local")
        if name == "GetLeaderboardDisplayType":
            return (
                "return GetInterfaceLeaderboards(self).Find(p0)?.Display ?? 0;",
                "recovered_local",
            )
        if name in {"DownloadLeaderboardEntries", "DownloadLeaderboardEntriesForUsers"}:
            return ("return GetInterfaceLeaderboards(self).Download(p0);", "recovered_local")
        if name == "GetDownloadedLeaderboardEntry":
            return (
                "var bytes=GetInterfaceLeaderboards(self).Entry(p0,Runtime.SteamId); if(bytes==null||p2==0)return 0; bytes.CopyTo(new Span<byte>((void*)p2,32)); return 1;",
                "recovered_local",
            )
        if name == "RequestUserStats":
            return (
                "var local=RequestUserStats(p0); return local != 0 ? local : "
                + cs_call.removeprefix("return ")
                + ";",
                "adapted_forward",
            )
    if m["classification"] != "direct_forwarder" and (
        parse(m)[2]
        or rva in {"0x59330", "0x59360", "0x59460", "0x573a0"}
        or m.get("imported", False)
    ):
        return (cs_call + ";", "adapted_forward")
    return (
        cs_call + ";",
        "direct_forward"
        if m["classification"] == "direct_forwarder"
        else "forward_unreconstructed",
    )


def method_name(method):
    """Use SDK method names while distinguishing MSVC overloads explicitly."""
    name = method["method"]
    siblings = [m for m in METHODS if m["interface"] == method["interface"] and m["method"] == name]
    if len(siblings) > 1:
        signature = method["signature"].split("(", 1)[1]
        if name == "SetProperty":
            # Derive the overload suffix from the property value's type, not
            # from the catalog slot: an imported newer interface version may
            # move slots while keeping the same flat-export overload names.
            if re.search(r"\bfloat\b", signature):
                name += "Float"
            elif re.search(r"\bint64\b", signature):
                name += "Int64"
            elif re.search(r"\bbool\b", signature):
                name += "Bool"
            elif "*" in signature:
                name += "String"
            else:
                name += f"Variant{method['slot']}"
        elif name == "CreateQueryAllUGCRequest":
            name += "Page" if parse(method)[1][-1] == "uint" else "Cursor"
        else:
            number_type = re.search(r"\b(float|int32|double|int64)\b", signature)
            suffix = {
                "float": "Float",
                "int32": "Int32",
                "double": "Double",
                "int64": "Int64",
            }
            name += suffix[number_type[1]] if number_type else f"Variant{method['slot']}"
    return method["interface"] + "_" + name


def flat_method_name(method):
    """Method name as the flat-export / live-slot registries spell it.

    Valve's flat exports disambiguate same-name overloads with the same
    suffixes the generated stubs use ( GetStatFloat / GetStatInt32 ). Using
    the undecorated SDK name here made DynamicTables look up "GetStat" in a
    registry keyed "GetStatFloat"/"GetStatInt32" and silently skip the slot.
    """
    return method_name(method).split("_", 1)[1]


def operation_name(method):
    domain = "Inventory" if method["interface"].startswith("ISteamInventory") else "Workshop"
    name = method_name(method).split("_", 1)[1]
    if method["method"] == "GetQueryUGCKeyValueTag":
        name = (
            "GetQueryUGCKeyValueTagByKey"
            if len(parse(method)[1]) == 5
            else "GetQueryUGCKeyValueTagByIndex"
        )
    return domain + name


def argument_names(method):
    signature = annotations(method["signature"])
    arguments = re.fullmatch(
        r".+?\b" + re.escape(method["method"]) + r"\((.*)\)", signature.strip()
    )[1]
    names = ["resultBuffer"] if parse(method)[2] else []
    reserved = {
        "event",
        "object",
        "string",
        "params",
        "ref",
        "out",
        "in",
        "base",
        "internal",
        "operator",
        "namespace",
    }
    for index, argument in enumerate(arguments.split(",") if arguments.strip() else []):
        argument = argument.split("=")[0].strip()
        match = re.search(r"([A-Za-z_]\w*)\s*$", argument)
        # Two deprecated SDK declarations omit the callback parameter name.
        name = match[1] if match else "callback"
        name = re.sub(r"^(ppch|pch|psz|pun|pub|pul|p|b|e)(?=[A-Z])", "", name)
        name = name[0].lower() + name[1:]
        if name in names:
            name += str(index + 1)
        if name in reserved:
            name = "@" + name
        names.append(name)
    return names


def readable_body(method, body):
    names = argument_names(method)
    return re.sub(r"\bp(\d+)\b", lambda match: names[int(match[1])], body)


def source_header(*, imports=()):
    return [
        "// <auto-generated/>",
        "#nullable enable",
        "// Generated ABI adapters. Edit tools/internal/generate.py instead of this file.",
        *(f"using {namespace};" for namespace in imports),
        "namespace SteamShim;",
        "public static unsafe partial class Native {",
    ]


def effective_abi_minimum(interface, slot):
    """Merge the curated and header-derived minimum version for one slot."""
    manual = ABI_MINIMUM_VERSIONS.get((interface, slot), 0)
    evidence = ABI_HISTORY_GATES.get((interface, slot))
    derived = evidence.get("derivedMinimumVersion", 0) if evidence else 0
    return max(manual, derived)


def method_abi_minimum(method):
    """Minimum version for an emitted handler, including imported reuse.

    An auto-imported historical method can borrow a curated handler from a
    newer interface version. Its own header slot may be old enough to pass the
    target's gate while the borrowed handler still assumes a newer struct
    layout. Gate it with the handler source's evidence as well; otherwise the
    static table would bypass the layout protection that DynamicTables applies.
    """
    minimum = effective_abi_minimum(method["interface"], method["slot"])
    if method.get("imported") and method.get("handlerReuse"):
        source = method.get("handlerSource") or {}
        source_interface = source.get("interface")
        source_slot = source.get("slot")
        if isinstance(source_interface, str) and isinstance(source_slot, int):
            minimum = max(
                minimum, effective_abi_minimum(source_interface, source_slot)
            )
    return minimum


def write_source(path, lines):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def write_vtable_source(path, lines):
    """vtable stubs: the real 32-bit steamclient serves its vtables with
    THISCALL ( self in ECX - disassembly: "mov ecx, eax; jmp [edx]" ), while
    flat API exports stay cdecl. These files are therefore emitted twice;
    only the calling convention tokens differ."""
    cdecl_text = "\n".join(lines) + "\n"
    thiscall_text = (
        cdecl_text.replace("CallConvCdecl", "CallConvThiscall")
        .replace("unmanaged[Cdecl]", "unmanaged[Thiscall]")
    )
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        "#if STEAMSHIM_X86\n"
        + thiscall_text
        + "#else\n"
        + cdecl_text
        + "#endif\n",
        encoding="utf-8",
    )


def tolerant_call(method, returns, overrides=None):
    """Call the original with all raw x64 arguments.

    The catalog parameter list is deliberately not reproduced: extra arguments
    from a newer interface version stay in their registers and stack slots and
    reach the real implementation unchanged. On x64 a callee ignores arguments
    it does not declare, so the fixed over-arity is safe for known and future
    signatures alike.
    """
    values = [
        (overrides or {}).get(index, f"a{index}") for index in range(TOLERANT_ARGUMENTS)
    ]
    types = ", ".join(["nint"] * (TOLERANT_ARGUMENTS + 1) + [returns])
    return (
        f"((delegate* unmanaged[Cdecl]<{types}>)GetOriginalMethodMapped(self, {method['slot']}))"
        f"(GetOriginalInterface(self), {', '.join(values)})"
    )


def tolerant_body(method):
    """Behaviour of an adapted_forward method with fixed x64 arity.

    Returns ( body, reads_catalog_arguments ). Only the plain generic
    forwarder branch leaves catalogs-positional arguments untouched; every
    special handler inspects or dereferences them and is therefore not safe
    for an unproven newer interface version.
    """
    returns, _, _ = parse(method)
    iface, name = method["interface"], method["method"]
    call = tolerant_call(method, returns)

    if iface.startswith("ISteamAppTicket"):
        return (
            (
                "return "
                + tolerant_call(
                    method, returns, {0: "(nint)Runtime.Configuration.FakeAppId"}
                )
                + ";"
            ),
            True,
        )
    if iface.startswith("ISteamUser0") and name == "BLoggedOn":
        return (
            f'var result = {call}; DebugLog($"BLoggedOn -> {{result}}"); return result;',
            True,
        )
    if iface.startswith("ISteamUser0") and name == "TrackAppUsageEvent":
        # x64 only: the tolerant file is the x64 over-arity adapter. CGameID
        # arrives as a pointer ( non-trivial copy constructor ) and is copied
        # before the original call so the caller's value stays independent.
        return (
            (
                "var gameId = *(ulong*)a0; "
                + tolerant_call(method, returns, {0: "(nint)(&gameId)"})
                + ";"
            ),
            True,
        )
    if iface.startswith("ISteamUser0") and name == "GetSteamID":
        return (
            f"var result = {call}; if (a0 != 0) Runtime.SteamId = *(ulong*)a0; return result;",
            True,
        )
    if iface.startswith("ISteamUser0") and name == "GetAuthSessionTicket":
        return (
            (
                f"var result = {call}; if (a0 != 0 && a2 != 0 && (int)a1 >= 0) "
                "result = Runtime.Tickets.ProcessSession(new Span<byte>((void*)a0, (int)a1), "
                "ref *(uint*)a2, result); return result;"
            ),
            True,
        )
    if iface.startswith("ISteamClient"):
        if name.startswith("GetISteam"):
            index = 1 if name == "GetISteamUtils" else 2
            return (
                (
                    f"var result = {call}; "
                    f'DebugLog($"GetISteam* {{ReadUtf8String((nint)a{index})}} -> 0x{{result:X}}"); '
                    f"return Wrap(result, ReadUtf8String((nint)a{index}));"
                ),
                True,
            )
        if name == "ConnectToGlobalUser":
            return (
                (
                    f'var result = {call}; DebugLog($"ConnectToGlobalUser -> {{result}}"); '
                    "LastSteamPipe = (int)a0; LastSteamUser = result; "
                    "FixConfiguration.ApplyEnvironment(Runtime.Configuration.ConnectedEnvironment()); "
                    "return result;"
                ),
                True,
            )
        if name == "CreateSteamPipe":
            return (
                f'var result = {call}; DebugLog($"CreateSteamPipe -> {{result}}"); return result;',
                True,
            )
    if iface.startswith("ISteamFriends") and name == "GetFriendGamePlayed":
        return (
            (
                f"var result = {call}; if (result != 0 && a1 != 0) "
                "*(ulong*)a1 = Runtime.Configuration.RewriteFriendGame(*(ulong*)a1); return result;"
            ),
            True,
        )
    if iface.startswith("ISteamUserStats") and name == "RequestUserStats":
        return (
            (
                f"var local = RequestUserStats((ulong)a0); return local != 0 ? local : {call};"
            ),
            True,
        )
    if iface.startswith("ISteamUtils"):
        if name == "IsAPICallCompleted":
            return (
                (
                    "if (Runtime.Callbacks.IsLocalCall((ulong)a0)) { if (a1 == 0) return 0; "
                    "var done = Runtime.Callbacks.IsCompleted((ulong)a0, out var failed); "
                    "if (done) *(byte*)a1 = ToNativeBool(failed); return ToNativeBool(done); } "
                    f"return {call};"
                ),
                True,
            )
        if name == "GetAPICallFailureReason":
            return (
                (
                    "if (Runtime.Callbacks.TryGetCallFailureReason((ulong)a0, out var reason)) "
                    f"return reason; return {call};"
                ),
                True,
            )
        if name == "GetAPICallResult":
            return (
                (
                    "if (Runtime.Callbacks.IsLocalCall((ulong)a0)) { if ((int)a2 < 0 || a1 == 0 || a4 == 0) return 0; "
                    "var done = Runtime.Callbacks.TryGet((ulong)a0, (int)a3, "
                    "new Span<byte>((void*)a1, (int)a2), out var failed); "
                    "if (done) *(byte*)a4 = ToNativeBool(failed); return ToNativeBool(done); } "
                    f"return {call};"
                ),
                True,
            )
    return (f"{call};" if returns == "void" else f"return {call};"), False


def tolerant_handler_is_argument_independent(method):
    """True for generic forwarders that never inspect catalog-positional arguments."""
    _, reads_catalog_arguments = tolerant_body(method)
    return not reads_catalog_arguments


def can_generate_tolerant(method):
    returns, arguments, _ = parse(method)
    if returns in {"float", "double"} or any(
        argument in {"float", "double"} for argument in arguments
    ):
        return False
    return len(arguments) <= TOLERANT_ARGUMENTS


def write_tolerant_source(path, methods):
    """Emit x64-only fixed-arity adapters for generic-forwarder adapted methods.

    Handlers that dereference catalog-positional arguments ( strings, output
    pointers, caller structs ) are deliberately excluded: they must only be
    mounted after a runtime slot proof, never through the tolerant fast path.
    """
    selected = [
        method
        for method in methods
        if can_generate_tolerant(method) and tolerant_handler_is_argument_independent(method)
    ]
    lines = source_header(
        imports=("System.Runtime.CompilerServices", "System.Runtime.InteropServices")
    )
    lines += [
        "// Generic-forwarder classification: these handlers never read or write",
        "// catalog-positional arguments and may use the tolerant fast path.",
        "internal static bool IsEmulatedSlotTolerantForwarder(string interfaceName, int slot) =>",
        "    (interfaceName, slot) switch",
        "    {",
    ]
    for method in selected:
        lines.append(f'        ("{method["interface"]}", {method["slot"]}) => true,')
    lines += ["        _ => false,", "    };", ""]
    lines += [
        "#if STEAMSHIM_X86",
        "internal static nint GetTolerantEmulatedSlot(string interfaceName, int slot) => 0;",
        "#else",
        "internal static nint GetTolerantEmulatedSlot(string interfaceName, int slot) =>",
        "    (interfaceName, slot) switch",
        "    {",
    ]
    for method in selected:
        returns, _, _ = parse(method)
        types = ", ".join(["nint"] * (TOLERANT_ARGUMENTS + 1) + [returns])
        lines.append(
            f'        ("{method["interface"]}", {method["slot"]}) => '
            f"(nint)(delegate* unmanaged[Cdecl]<{types}>)&{method_name(method)}_Tolerant,"
        )
    lines += ["        _ => 0,", "    };", ""]
    for method in selected:
        returns, _, _ = parse(method)
        parameters = ", ".join(
            ["nint self"] + [f"nint a{index}" for index in range(TOLERANT_ARGUMENTS)]
        )
        fallback = "" if returns == "void" else " 0"
        body, _ = tolerant_body(method)
        lines += [
            "[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]",
            f"private static {returns} {method_name(method)}_Tolerant({parameters})",
            "{",
            f'TraceCall("{method_name(method)}_Tolerant");',
            f"try {{ {body} }} catch (Exception error) {{ RecordError(error); return{fallback}; }}",
            "}",
            "",
        ]
    lines += ["#endif", "}"]
    write_source(path, lines)


X86_MAX_EXTRA_SLOTS = 8


def x86_variant_eligible(method):
    """Whether an x86 stack-arity variant can be generated safely.

    Float/double arguments may be passed in x87/SSE state or in a reserved
    outgoing stack area, which the flat-thunk push count does not represent
    reliably. Pointer/scalar signatures are the audited set.
    """
    returns, arguments, _ = parse(method)
    return returns not in {"float", "double"} and not any(
        argument in {"float", "double"} for argument in arguments
    )


def x86_stack_argument_slots(arguments):
    """Number of 4-byte stack words used by the catalog C# thiscall shape."""
    return sum(2 if argument in {"long", "ulong"} else 1 for argument in arguments)


def x86_tolerant_interfaces(methods):
    """Catalog versions that can serve an unlisted newer requested version.

    DynamicTables maps an unknown family version to the closest catalog
    version at or below it. Only the newest catalog version of a family, and
    catalog versions followed by a version gap, can therefore select
    newer-version tolerant stubs. Exact historical catalog versions always
    use their own static table. Restricting the x86 fan-out to this frontier
    keeps every reachable remount while avoiding eight unused variants for
    each historical import.
    """
    versions = {}
    for method in methods:
        match = re.match(r"^(.*?)(\d+)$", method["interface"])
        if match:
            versions.setdefault(match[1], set()).add(int(match[2]))
    frontier = set()
    for family, numbers in versions.items():
        ordered = sorted(numbers)
        for index, number in enumerate(ordered):
            if index == len(ordered) - 1 or ordered[index + 1] > number + 1:
                frontier.add(f"{family}{number:03d}")
    return frontier


def write_x86_variant_source(path, coverage, frontier_interfaces=None):
    """Emit x86 stack-cleanup variants for every emulated catalog method.

    The game's flat thunk tells us how many argument words the requested
    implementation expects. The catalog stub is fixed at the catalog arity.
    Each variant below has the catalog parameters plus E raw nint parameters,
    so its own thiscall epilogue cleans exactly E additional stack words.

    Local and constant bodies delegate to the unchanged primary stub. Adapted
    bodies repeat the handler with the original call widened to forward all
    raw tail arguments; the extra words are opaque to the shim and reach the
    real implementation byte-for-byte. The primary stubs stay untouched for
    exact catalog versions and x64.
    """
    emulated = [
        entry
        for entry in coverage
        if entry["implementation"]
        in {"recovered_constant", "recovered_local", "adapted_forward"}
    ]
    eligible = [
        entry
        for entry in emulated
        if x86_variant_eligible(entry)
        and (
            frontier_interfaces is None
            or entry["interface"] in frontier_interfaces
        )
    ]
    lines = source_header(
        imports=("System.Runtime.CompilerServices", "System.Runtime.InteropServices")
    )
    lines += [
        "internal static int GetEmulatedSlotX86ArgumentSlots(string interfaceName, int slot) =>",
        "    (interfaceName, slot) switch",
        "    {",
    ]
    for entry in eligible:
        _, arguments, _ = parse(entry)
        lines.append(
            f'        ("{entry["interface"]}", {entry["slot"]}) => '
            f"{x86_stack_argument_slots(arguments)},"
        )
    lines += [
        "        _ => -1,",
        "    };",
        "",
        "#if STEAMSHIM_X86",
        f"internal const int X86MaxExtraArgumentSlots = {X86_MAX_EXTRA_SLOTS};",
        "",
        "internal static nint GetX86TolerantEmulatedSlot(",
        "    string interfaceName, int slot, int extraArguments) =>",
        "    (interfaceName, slot, extraArguments) switch",
        "    {",
    ]
    for entry in eligible:
        returns, arguments, _ = parse(entry)
        for extra in range(1, X86_MAX_EXTRA_SLOTS + 1):
            types = ", ".join(["nint"] + arguments + ["nint"] * extra + [returns])
            lines.append(
                f'        ("{entry["interface"]}", {entry["slot"]}, {extra}) => '
                f"(nint)(delegate* unmanaged[Thiscall]<{types}>)"
                f"&{method_name(entry)}_X86_{extra},"
            )
    lines += [
        "        _ => 0,",
        "    };",
        "",
    ]

    for entry in eligible:
        returns, arguments, _ = parse(entry)
        names = argument_names(entry)
        base_parameters = ["nint self"] + [
            f"{argument_type} {name}"
            for argument_type, name in zip(arguments, names)
        ]
        extra_names = [f"x86Extra{index}" for index in range(X86_MAX_EXTRA_SLOTS)]
        primary_arguments = ", ".join(
            ["self"] + [name for name in names]
        )
        primary_types = ", ".join(["nint"] + arguments + [returns])
        fallback = "" if returns == "void" else " 0"
        for extra in range(1, X86_MAX_EXTRA_SLOTS + 1):
            variant_name = f"{method_name(entry)}_X86_{extra}"
            parameters = ", ".join(
                base_parameters + [f"nint {extra_names[index]}" for index in range(extra)]
            )
            if entry["implementation"] == "adapted_forward":
                call_types = ", ".join(
                    ["nint"] + arguments + ["nint"] * extra + [returns]
                )
                call_arguments = ", ".join(
                    ["GetOriginalInterface(self)"]
                    + [f"p{index}" for index in range(len(arguments))]
                    + extra_names[:extra]
                )
                call = (
                    f"((delegate* unmanaged[Thiscall]<{call_types}>)"
                    f"GetOriginalMethodMapped(self, {entry['slot']}))"
                    f"({call_arguments})"
                )
                call = ("return " if returns != "void" else "") + call
                body, status = rule(entry, call)
                if status != entry["implementation"]:
                    raise ValueError(
                        f"{entry['interface']} {entry['method']}: x86 variant "
                        f"changed implementation from {entry['implementation']} to {status}"
                    )
                if extra_names[0] not in body:
                    raise ValueError(
                        f"{entry['interface']} {entry['method']}: adapted handler "
                        "does not forward x86 tail arguments"
                    )
                body = readable_body(entry, body)
            else:
                call = (
                    f"((delegate* unmanaged[Thiscall]<{primary_types}>)"
                    f"&{method_name(entry)})({primary_arguments})"
                )
                body = (
                    f"return {call};" if returns != "void" else f"{call};"
                )
            lines += [
                "[UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]",
                f"private static {returns} {variant_name}({parameters})",
                "{",
                f'TraceCall("{variant_name}");',
                f"try {{ {body} }} catch (Exception error) {{ RecordError(error); return{fallback}; }}",
                "}",
                "",
            ]
    lines += [
        "#else",
        "internal static nint GetX86TolerantEmulatedSlot(",
        "    string interfaceName, int slot, int extraArguments) => 0;",
        "#endif",
        "}",
    ]
    write_source(path, lines)


def vtable_table_shape(methods):
    """Return the allocated slot count and the slots that need pass-throughs."""
    highest = max((method["slot"] for method in methods), default=-1)
    declared = max((method.get("slotCount", 0) for method in methods), default=0)
    table_slots = max(highest + 1, declared)
    emitted = {method["slot"] for method in methods}
    return table_slots, [slot for slot in range(table_slots) if slot not in emitted]


def main():
    groups = {}
    coverage = []
    tolerant_methods = []
    for method in METHODS:
        groups.setdefault(method["interface"], []).append(method)
    # Catalog imports are replaceable evidence. Remove generated tables for
    # interface versions that no longer exist so a deleted/retracted import
    # cannot leave a stale static route in the build.
    for stale in (NATIVE_SOURCE / "Generated").glob("ISteam*.g.cs"):
        if stale.name[: -len(".g.cs")] not in groups:
            stale.unlink()
    for interface, methods in groups.items():
        lines = source_header(
            imports=("System.Runtime.CompilerServices", "System.Runtime.InteropServices")
        )
        direct_slots = set()
        for method in methods:
            returns, arguments, hidden = parse(method)
            names = argument_names(method)
            parameters = ", ".join(["nint self"] + [f"{t} {n}" for t, n in zip(arguments, names)])
            forwarding_arguments = ", ".join(f"p{i}" for i in range(len(arguments)))
            comma = ", " if arguments else ""
            function_types = ", ".join(["nint"] + arguments + [returns])
            forward = f"((delegate* unmanaged[Cdecl]<{function_types}>)GetOriginalMethodMapped(self, {method['slot']}))(GetOriginalInterface(self){comma}{forwarding_arguments})"
            forward = ("return " if returns != "void" else "") + forward
            body, status = rule(method, forward)
            # A body that resolves the original method is an adapted_forward
            # adapter. It must use GetOriginalMethodMapped so a newer dynamic
            # table can redirect catalog slots through the wrapper slot map;
            # a raw GetOriginalMethod call would stay bound to the catalog
            # layout and is therefore rejected below.
            if (
                status in {"recovered_local", "recovered_constant"}
                and (
                    "GetOriginalMethod(" in body
                    or "GetOriginalMethodMapped(" in body
                )
            ):
                status = "adapted_forward"
            if status == "adapted_forward" and "GetOriginalMethod(" in body:
                raise ValueError(
                    f"{interface}/{method['name']} uses raw GetOriginalMethod; "
                    "generated adapted_forward bodies must use GetOriginalMethodMapped."
                )
            if returns == "void" and body == "return 0;":
                body = "return;"
            # Newer-version adapters may only skip the runtime slot proof when
            # the handler never reads catalog-positional arguments. Constants
            # ignore their inputs; recovered locals must not mention pN;
            # adapted handlers must be plain generic forwarders.
            argument_independent = False
            if status == "recovered_constant":
                argument_independent = True
            elif status == "recovered_local":
                argument_independent = (
                    returns not in {"float", "double"}
                    and not any(argument in {"float", "double"} for argument in arguments)
                    and re.search(r"\bp\d+\b", body) is None
                )
            elif status == "adapted_forward":
                argument_independent = tolerant_handler_is_argument_independent(method)
            fallback = "" if returns == "void" else " 0"
            body = readable_body(method, body)
            lines += [
                f"// {method['signature']}; RVA {method['rva']}; {status}",
                "[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]",
                f"private static {returns} {method_name(method)}({parameters}) {{ TraceCall(\"{method_name(method)}\"); try {{ {body} }} catch (Exception error) {{ RecordError(error); return{fallback}; }} }}",
            ]
            coverage.append(
                {
                    **method,
                    "implementation": status,
                    "msvc_hidden_return": hidden,
                    "abi_minimum_version": method_abi_minimum(method),
                    "new_version_argument_independent": argument_independent,
                }
            )
            if status == "adapted_forward":
                tolerant_methods.append(method)
            elif status in {"direct_forward", "forward_unreconstructed"}:
                direct_slots.add(method["slot"])
        table_slots, gap_slots = vtable_table_shape(methods)
        lines += [
            f"private static readonly nint Table_{interface} = Create_{interface}();",
            f"private static nint Create_{interface}() {{ var table = (nint*)NativeMemory.Alloc((nuint)({table_slots} * sizeof(nint)));",
        ]
        for method in methods:
            if method["slot"] in direct_slots:
                # Direct forwarders need no generated signature: the generic
                # thunk restores the original this pointer and jumps to the
                # real slot with every argument preserved.
                lines.append(
                    f"table[{method['slot']}] = GetLegacyForwardingThunk({method['slot']});"
                )
                continue
            minimum_version = method_abi_minimum(method)
            if minimum_version > 0 and minimum_version > int(
                re.search(r"(\d+)$", interface).group(1)
            ):
                # A historical static table still describes the exact vtable
                # layout, but a handler audited for a later layout must not run
                # with these older argument/struct shapes. Keep the slot
                # pass-through; dynamic mounting has the same gate check.
                lines.append(
                    f"table[{method['slot']}] = GetLegacyForwardingThunk({method['slot']});"
                )
                continue
            returns, arguments, _ = parse(method)
            types = ", ".join(["nint"] + arguments + [returns])
            lines.append(
                f"table[{method['slot']}] = (nint)(delegate* unmanaged[Cdecl]<{types}>)&{method_name(method)};"
            )
        for slot in gap_slots:
            lines.append(f"table[{slot}] = GetLegacyForwardingThunk({slot});")
        lines += ["return (nint)table; }", "}"]
        write_vtable_source(NATIVE_SOURCE / "Generated" / f"{interface}.g.cs", lines)

    write_tolerant_source(
        NATIVE_SOURCE / "Generated" / "TolerantInterfaces.g.cs", tolerant_methods
    )
    write_x86_variant_source(
        NATIVE_SOURCE / "Generated" / "X86TolerantInterfaces.g.cs",
        coverage,
        x86_tolerant_interfaces(METHODS),
    )

    ABI_MINIMUM_VERSIONS_EFFECTIVE = dict(ABI_MINIMUM_VERSIONS)
    ABI_GATE_REPORT = []
    for _entry in coverage:
        _key = (_entry["interface"], _entry["slot"])
        _evidence = ABI_HISTORY_GATES.get(_key)
        _manual = ABI_MINIMUM_VERSIONS.get(_key, 0)
        _derived = _evidence.get("derivedMinimumVersion", 0) if _evidence else 0
        _returns, _arguments, _ = parse(_entry)
        _stable = _returns not in {"float", "double"} and all(
            _argument not in {"nint", "float", "double"} for _argument in _arguments
        )
        _tolerant = (
            _returns not in {"float", "double"}
            and not any(_argument in {"float", "double"} for _argument in _arguments)
            and len(_arguments) <= TOLERANT_ARGUMENTS
        )
        if _evidence is not None and (
            bool(_evidence.get("abiStable")) != _stable
            or bool(_evidence.get("tolerantEligible")) != _tolerant
        ):
            raise ValueError(
                f"ABI history flags for {_key} disagree with the catalog signature."
            )
        _effective = 0
        if _entry["implementation"] in {
            "recovered_constant",
            "recovered_local",
            "adapted_forward",
        }:
            _effective = method_abi_minimum(_entry)
            if _effective > 0:
                ABI_MINIMUM_VERSIONS_EFFECTIVE[_key] = _effective
        _effective = _effective or ABI_MINIMUM_VERSIONS_EFFECTIVE.get(_key)
        _entry["abi_minimum_version"] = _effective
        ABI_GATE_REPORT.append(
            {
                "interface": _entry["interface"],
                "slot": _entry["slot"],
                "method": _entry["method"],
                "implementation": _entry["implementation"],
                "manualMinimumVersion": _manual,
                "derivedMinimumVersion": _derived,
                "effectiveMinimumVersion": _effective or 0,
                "abiStable": _stable,
                "tolerantEligible": _tolerant,
                "incompatibleVersions": (
                    _evidence.get("incompatibleVersions", []) if _evidence else []
                ),
                "signatureIncompatibleVersions": (
                    _evidence.get("signatureIncompatibleVersions", [])
                    if _evidence
                    else []
                ),
                "layoutIncompatibleVersions": (
                    _evidence.get("layoutIncompatibleVersions", [])
                    if _evidence
                    else []
                ),
                "layoutBaseline": (
                    _evidence.get("layoutBaseline") if _evidence else None
                ),
                "layoutChanges": (
                    _evidence.get("layoutChanges", []) if _evidence else []
                ),
                "structDependencies": (
                    _evidence.get("structDependencies", []) if _evidence else []
                ),
            }
        )

    for _abi_key in ABI_MINIMUM_VERSIONS_EFFECTIVE:
        _covered = next(
            (c for c in coverage if (c["interface"], c["slot"]) == _abi_key), None
        )
        if _covered is None or _covered["implementation"] not in {
            "recovered_constant",
            "recovered_local",
            "adapted_forward",
        }:
            raise ValueError(
                f"ABI-gated adapter {_abi_key} is not emitted as a gated catalog adapter "
                f"(implementation={_covered['implementation'] if _covered else 'missing'})."
            )

    routing = source_header() + [
        "internal static string? GetInterfaceCategory(string version) => version switch {"
    ]
    catalog_versions = {
        version
        for interface, methods in groups.items()
        for version in (interface, methods[0]["version_string"])
    }
    for interface, methods in groups.items():
        category = re.sub(r"^ISteam|\d+$", "", interface).replace("RemoteStorage", "Storage")
        for version in sorted({interface, methods[0]["version_string"]}):
            routing.append(f'"{version}" => "{category}",')
    routing += [
        "_ => GetLegacyInterfaceCategory(version) };",
        "private static nint GetInterfaceVtable(string version) => version switch {",
    ]
    for interface, methods in groups.items():
        for version in sorted({interface, methods[0]["version_string"]}):
            routing.append(f'"{version}" => Table_{interface},')
    # Aliases: version strings whose legacy tables are proven broken are
    # served through the DYNAMIC path ( the target version's real vtable plus
    # the flat-registry-verified intercept overlay in DynamicTables.cs ) -
    # that is ABI-correct for EVERY slot position, unlike an alias table of
    # the same family with shifted layouts ( the Friends017/018 case ) or
    # the hand-reconstructed legacy tables ( Client-017/020/021: slot 31
    # mapped to Friends::SetPlayedWith instead of GetISteamGameSearch ).
    # These entries remain the fallback for builds without the header-derived
    # historical tables. Once an imported exact table exists it is the stronger
    # evidence and must not be hidden by an unconditional dynamic pin (which
    # would also make the generated switch arm unreachable).
    for pinned_version in (
        "SteamFriends017",
        "SteamClient017",
        "SteamClient020",
        "SteamClient021",
    ):
        if pinned_version not in catalog_versions:
            routing.append(f'"{pinned_version}" => 0,')

    # Dynamic is the default from now on: EVERY version string not in the
    # catalog runs through the real vtable ( Wrap -> ResolveDynamicTable )
    # with the registry-verified intercept overlay - zero per-version
    # maintenance, new versions work from day one. The overlay only mounts
    # verified slots anyway ( DynamicTables.cs ): slot positions that cannot
    # be resolved are NEVER served incorrectly, they just pass through raw.
    # The four entries above stay as proven pins ( redundant with the
    # default, but they document the surveyed paths ). The legacy RVA tables
    # remain wired in Wrap() as a last resort.
    # ONE computed exception, NO per-version maintenance: families with
    # AUTH/SESSION-CRITICAL intercept methods that are not in the flat
    # registry ( the flat API does not export them ) stay on the legacy RVA
    # tables - their raw pass-through is provably the GoldSrc killer
    # ( Half-Life: SteamUser021, GetSteamID/GetAuthSessionTicket region ).
    # Registry coverage comes from the flat export maps produced by
    # tools/internal/generate_flat_registry.py; without those exports every such method counts as uncovered -> the family
    # stays legacy ( the safe default ).
    # SUPERSEDED by pointer anchoring: DynamicTables.cs now closes registry
    # gaps by comparing the requested version's slot function pointer against
    # the real catalog-version instance obtained from the original client
    # ( GetCatalogAnchor ). A matching pointer proves the slot is the same
    # method in both versions - stronger evidence than the hand-recovered
    # RVA tables ever were. Therefore auth/session families now run the
    # standard dynamic path as well, and the legacy tables remain wired in
    # Wrap() only as the last-resort emergency.
    routing += ["_ => 0 };", "}"]
    write_source(NATIVE_SOURCE / "Generated" / "InterfaceRouting.g.cs", routing)

    # RVA directory of the self-contained emulations ( recovered_constant /
    # recovered_local / adapted_forward ) and intercept directory for dynamic
    # tables ( Bootstrap/DynamicTables.cs ): the base table is built slot by
    # slot from the REAL vtable ( pure pass-through thunks, so every version
    # is ABI-correct ), and this directory layers the emulated/adapted slots
    # of the static catalog on top. Combined that is the "thin filter":
    # everything runs for real, only the intercepted spots ( ownership,
    # AppID, DLC, PersonaName, pipe tracking, GetISteam* wrap chain ... )
    # pass through our hands.
    index = source_header()
    index += ["internal static string? GetInterfaceName(string version) => version switch {"]
    for interface, methods in groups.items():
        for version in sorted({interface, methods[0]["version_string"]}):
            index.append(f'"{version}" => "{interface}",')
    # Hand-maintained alias entries: older version strings whose legacy RVA
    # tables were provably mis-recovered ( e.g. Friends017: the global legacy
    # RVA map assigns 0x56af0 to BOTH Friends::GetPersonaName ( metadata ) and
    # Client::CreateSteamPipe ( legacy tables ) and resolves the conflict in
    # favor of CreateSteamPipe - GetPersonaName then returns a pipe handle as
    # a "string pointer" ). We serve these versions directly on the family's
    # proven static table ( append-only ABI ); the long-term goal is the
    # generated intercept registry from tools/internal/generate_flat_registry.py.
    for alias_version, alias_interface in {
        "SteamFriends017": "ISteamFriends018",
    }.items():
        if alias_version not in catalog_versions:
            index.append(f'"{alias_version}" => "{alias_interface}",')
    index += ["_ => null };"]

    family_catalog = []
    for interface, methods in groups.items():
        family = re.sub(r"\d+$", "", methods[0]["version_string"])
        number_match = re.search(r"(\d+)$", interface)
        family_catalog.append(
            (family, interface, int(number_match.group(1)) if number_match else -1)
        )
    family_catalog.sort(key=lambda item: (item[0], item[2], item[1]))
    index += [
        "internal static readonly (string Family, string Interface)[] InterfaceFamilyCatalog =",
        "[",
    ]
    for family, interface, _ in family_catalog:
        index.append(f'("{family}", "{interface}"),')
    index += [
        "];",
        "",
        "internal static string? GetInterfaceFamilyName(string version)",
        "{",
        "    var exact = GetInterfaceName(version);",
        "    if (exact != null)",
        "    {",
        "        return exact;",
        "    }",
        "",
        "    // Versions without a table of their own get the intercept slots",
        "    // of the implemented family in the same family group ( Valve",
        "    // almost always appends new slots at the end only ).",
        "    var digitStart = version.Length;",
        "    while (digitStart > 0 && char.IsAsciiDigit(version[digitStart - 1]))",
        "    {",
        "        digitStart--;",
        "    }",
        "",
        "    if (digitStart == 0 || digitStart == version.Length)",
        "    {",
        "        return null;",
        "    }",
        "",
        "    var family = version[..digitStart];",
        "    var requestedVersion = InterfaceTrailingVersion(version);",
        "    string? lower = null;",
        "    string? upper = null;",
        "    var lowerVersion = -1;",
        "    var upperVersion = int.MaxValue;",
        "    string? fallback = null;",
        "    foreach (var candidate in InterfaceFamilyCatalog)",
        "    {",
        "        if (candidate.Family.StartsWith(family, StringComparison.Ordinal))",
        "        {",
        "            fallback ??= candidate.Interface;",
        "            if (requestedVersion is int requested)",
        "            {",
        "                var candidateVersion = InterfaceTrailingVersion(candidate.Interface);",
        "                if (candidateVersion is int number)",
        "                {",
        "                    // Use the closest catalog version at or below the request.",
        "                    // A newer requested version gets the newest table (tolerant",
        "                    // upward ABI). An older request without its own table gets",
        "                    // the oldest table above it, matching the additive fallback.",
        "                    if (number <= requested)",
        "                    {",
        "                        if (number > lowerVersion)",
        "                        {",
        "                            lowerVersion = number;",
        "                            lower = candidate.Interface;",
        "                        }",
        "                    }",
        "                    else if (number < upperVersion)",
        "                    {",
        "                        upperVersion = number;",
        "                        upper = candidate.Interface;",
        "                    }",
        "                }",
        "            }",
        "        }",
        "    }",
        "",
        "    return lower ?? upper ?? fallback;",
        "}",
        "",
        "private static int? InterfaceTrailingVersion(string version)",
        "{",
        "    var digitStart = version.Length;",
        "    while (digitStart > 0 && char.IsAsciiDigit(version[digitStart - 1]))",
        "    {",
        "        digitStart--;",
        "    }",
        "",
        "    if (digitStart == 0 || digitStart == version.Length)",
        "    {",
        "        return null;",
        "    }",
        "",
        "    return int.TryParse(version.AsSpan(digitStart), out var number) ? number : null;",
        "}",
        "",
        "internal static bool IsCatalogMethod(string family, string method) => (family, method) switch {",
    ]
    known_catalog_methods = set()
    for entry in coverage:
        family = re.sub(r"\d+$", "", entry["interface"])
        method = flat_method_name(entry)
        if (family, method) in known_catalog_methods:
            continue
        known_catalog_methods.add((family, method))
        index.append(f'("{family}", "{method}") => true,')
    index += [
        "_ => false };",
        "",
        "internal static int GetAbiEvidenceUpperBound(string family) => family switch {",
    ]
    for _family, _bound in sorted(ABI_EVIDENCE_UPPER_BOUNDS.items()):
        index.append(f'"{_family}" => {_bound},')
    index += [
        "_ => 0 };",
        "",
        "internal static nint ResolveEmulatedSlot(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        returns, arguments, _ = parse(entry)
        types = ", ".join(["nint"] + arguments + [returns])
        name = method_name(entry)
        index.append(f'("{entry["interface"]}", {entry["slot"]}) => (nint)(delegate* unmanaged[Cdecl]<{types}>)&{name},')
    index += ["_ => 0 };"]

    # Slot -> method name for the verified overlay: dynamic tables adopt an
    # emulated slot N only when the flat registry confirms that N means the
    # same method in the TARGET VERSION ( layouts can shift between versions
    # - the Friends017/018 case ).
    index += [
        "internal static string? GetEmulatedSlotName(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        index.append(
            f'("{entry["interface"]}", {entry["slot"]}) => "{flat_method_name(entry)}",'
        )
    index += ["_ => null };"]

    # Raw SDK method name. DynamicTables uses it only as a fallback for LIVE
    # registry lookups when the flat-disambiguated name is absent ( some flat
    # exports keep the undecorated overload name ). Flat lookups never use it.
    index += [
        "internal static string? GetEmulatedSlotBaseName(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        index.append(f'("{entry["interface"]}", {entry["slot"]}) => "{entry["method"]}",')
    index += ["_ => null };"]

    # Slot class for position-independent mounting: recovered_constant and
    # recovered_local stubs never call the original. adapted_forward bodies
    # resolve the original through the wrapper slot map, so newer versions may
    # also remount them at their registry-verified slot ( older versions keep
    # the catalog position for conservative compatibility ).
    index += [
        "internal static string? GetEmulatedSlotClass(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        index.append(f'("{entry["interface"]}", {entry["slot"]}) => "{entry["implementation"]}",')
    index += ["_ => null };"]
    # Newer-version ABI classification: a recovered_local stub never calls
    # the original, so it is safe for an unproven newer version only when its
    # body does not read catalog-positional arguments at all. Handlers that
    # dereference pointers/strings/structs need the runtime slot proof.
    # Float/double arguments stay conservative because their register/stack
    # class is separate; the x86 runtime applies its own stack-arity gate in
    # DynamicTables ( fixed-arity local stubs cannot clean unknown extra args ).
    index += [
        "internal static bool IsEmulatedSlotNewVersionAbiStable(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] != "recovered_local":
            continue
        if not entry.get("new_version_argument_independent"):
            continue
        index.append(f'("{entry["interface"]}", {entry["slot"]}) => true,')
    index += ["_ => false };"]
    # ABI gate: a catalog adapter whose argument list/calling
    # convention only exists from a certain family interface version on must
    # never be mounted for an older requested version. 0 = no version gate
    # ( the adapter's ABI is compatible with every version it is mounted for ).
    # DynamicTables.cs consults this before mounting any emulated slot.
    index += [
        "internal static int GetEmulatedSlotMinimumVersion(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        if entry.get("abi_minimum_version") is None:
            continue
        index.append(
            f'("{entry["interface"]}", {entry["slot"]}) => {entry["abi_minimum_version"]},'
        )
    index += ["_ => 0 };", "}"]
    # The intercept slot index casts the vtable stubs via delegate* - on x86
    # those are thiscall, hence it is emitted convention-duplicated as well.
    write_vtable_source(NATIVE_SOURCE / "Generated" / "InterfaceIndex.g.cs", index)

    (REPORTS / "implementation-coverage.json").write_text(
        json.dumps(coverage, indent=2) + "\n", encoding="utf-8"
    )
    (REPORTS / "msvc-overload-corrections.json").write_text(
        json.dumps(OVERLOAD_FIXES, indent=2) + "\n", encoding="utf-8"
    )
    (REPORTS / "abi-gates.json").write_text(
        json.dumps(
            {
                "schema": "steamshim.abi-gates/1",
                "history": (
                    str(ABI_HISTORY_PATH.relative_to(ROOT))
                    if ABI_HISTORY_PATH.exists()
                    else None
                ),
                "evidenceUpperBounds": dict(sorted(ABI_EVIDENCE_UPPER_BOUNDS.items())),
                "gates": ABI_GATE_REPORT,
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )
    counts = {
        s: sum((c["implementation"] == s for c in coverage))
        for s in sorted({c["implementation"] for c in coverage})
    }
    print(json.dumps(counts, indent=2))


if __name__ == "__main__":
    main()
