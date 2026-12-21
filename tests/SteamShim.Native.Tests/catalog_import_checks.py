#!/usr/bin/env python3
"""Checks for the automatic SDK catalog import evidence tool."""

import json
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import import_catalog  # noqa: E402
import generate  # noqa: E402
import steam_abi  # noqa: E402
import steam_catalog  # noqa: E402
import steam_sdk  # noqa: E402
import steam_sources  # noqa: E402


HEADER = """
#define STEAMTEST_INTERFACE_VERSION "SteamTest002"
#define STEAMBRANDNEW_INTERFACE_VERSION "SteamBrandNew001"

class ISteamTest
{
public:
    virtual int Keep( const char *pchName ) = 0;
    virtual void ForwardAppId( AppId_t appId ) = 0;
    virtual int Overload( int32 nValue ) = 0;
    virtual int Overload( float flValue ) = 0;
    virtual int BrandNew( const char *pchText ) = 0;
};

class ISteamBrandNew
{
public:
    virtual void Fresh() = 0;
};
"""

BASE = [
    {
        "interface": "ISteamTest001",
        "version_string": "SteamTest001",
        "slot": 0,
        "method": "Keep",
        "signature": "int Keep( const char *pchName )",
        "rva": "0x1",
        "classification": "custom_or_adapted",
    },
    {
        "interface": "ISteamTest001",
        "version_string": "SteamTest001",
        "slot": 1,
        "method": "ForwardAppId",
        "signature": "void ForwardAppId( AppId_t appId )",
        "rva": "0x2",
        "classification": "direct_forwarder",
    },
    {
        "interface": "ISteamTest001",
        "version_string": "SteamTest001",
        "slot": 2,
        "method": "Overload",
        "signature": "int Overload( float flValue )",
        "rva": "0x3",
        "classification": "custom_or_adapted",
    },
    {
        "interface": "ISteamTest001",
        "version_string": "SteamTest001",
        "slot": 3,
        "method": "Overload",
        "signature": "int Overload( int32 nValue )",
        "rva": "0x4",
        "classification": "direct_forwarder",
    },
]


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def forwarded_imported_method(interface, slot, method, signature, *, reused):
    return {
        "interface": interface,
        "version_string": "SteamSynthetic999",
        "slot": slot,
        "method": method,
        "signature": signature,
        "rva": "imported",
        "classification": "custom_or_adapted" if reused else "direct_forwarder",
        "imported": True,
        "handlerReuse": reused,
    }


def parsed_base_version(methods, version_string="SteamTest001", number=1):
    return {
        "files": {},
        "interfaces": {
            "ISteamTest001": {
                "family": "ISteamTest",
                "versionString": version_string,
                "versionNumber": number,
                "methods": methods,
            }
        },
    }


def base_declarations(extra=()):
    return [
        {"name": "Keep", "signature": "int Keep( const char *pchName )"},
        {"name": "ForwardAppId", "signature": "void ForwardAppId( AppId_t appId )"},
        {"name": "Overload", "signature": "int Overload( int32 nValue )"},
        {"name": "Overload", "signature": "int Overload( float flValue )"},
        *extra,
    ]


def forward_call(method):
    returns, arguments, _ = generate.parse(method)
    types = ", ".join(["nint"] + arguments + [returns])
    values = ", ".join(["self"] + [f"p{index}" for index in range(len(arguments))])
    return f"((delegate* unmanaged[Cdecl]<{types}>)GetOriginalMethodMapped(self, {method['slot']}))({values})"


def parse_headers():
    warnings = []
    parsed = steam_sdk.parse_headers("test-sdk", TMP, ["isteamtest.h"], warnings)
    require(not warnings, f"unexpected parser warnings: {warnings}")
    return parsed


def test_vtable_slot_order():
    declared = [
        {"name": "A", "signature": "void A()"},
        {"name": "Bf", "signature": "void Bf()"},
        {"name": "A", "signature": "void A(int)"},
        {"name": "C", "signature": "void C()"},
        {"name": "A", "signature": "void A(double)"},
    ]
    ordered = steam_sdk.assign_vtable_slots(declared)
    require(
        [method["signature"] for method in ordered]
        == [
            "void A(double)",
            "void A(int)",
            "void A()",
            "void Bf()",
            "void C()",
        ],
        f"non-contiguous overload order wrong: {[m['signature'] for m in ordered]}",
    )
    require(
        [method["slot"] for method in ordered] == [0, 1, 2, 3, 4],
        [method["slot"] for method in ordered],
    )
    require(
        [method["name"] for method in declared] == ["A", "Bf", "A", "C", "A"],
        "assign_vtable_slots modified its input",
    )
    destructor_entry = {
        "methods": [
            {
                "name": "~ISteamDestructor",
                "signature": "virtual ~ISteamDestructor()",
                "destructor": True,
            },
            {"name": "Ping", "signature": "void Ping()"},
        ]
    }
    classified, _, _ = import_catalog.classify_methods(
        "ISteamDestructor001", destructor_entry, {}
    )
    require(
        [(method["slot"], method["method"]) for method in classified]
        == [(1, "Ping")],
        f"destructor must occupy slot 0 without becoming a handler: {classified}",
    )
    require(
        generate.vtable_table_shape([{"slot": 1}, {"slot": 2}]) == (3, [0])
        and generate.vtable_table_shape([{"slot": 5}])
        == (6, [0, 1, 2, 3, 4]),
        "gapped vtable slots must allocate through the highest slot and fill every gap",
    )
    require(
        generate.vtable_table_shape([{"slot": 0, "slotCount": 2}]) == (2, [1]),
        "an uncataloged trailing slot must still extend the generated table",
    )


def test_legacy_signatures_and_history_import():
    annotated = (
        "bool GetResultItems(SteamInventoryResult_t resultHandle, "
        "OUT_ARRAY_COUNT( punOutItemsArraySize,Output array) "
        "SteamItemDetails_t *pOutItemsArray, uint32 *punOutItemsArraySize)"
    )
    profile, error = steam_abi.abi_profile(annotated, "GetResultItems")
    require(error is None and profile["arguments"] == ["int", "nint", "nint"], profile)
    profile, error = steam_abi.abi_profile(
        "void Callback(uint64_t count, SteamAPI_PostAPIResultInProcess_t fn)",
        "Callback",
    )
    require(error is None and profile["arguments"] == ["ulong", "nint"], profile)
    require(
        steam_abi.signature_identity("void Count(uint64_t value)", "Count")
        == steam_abi.signature_identity("void Count(uint64 value)", "Count"),
        "C99 and SDK fixed-width integer aliases must have one handler identity",
    )
    for type_name, expected in (
        ("HHTMLBrowser", "uint"),
        ("ControllerHandle_t", "ulong"),
        ("ControllerActionSetHandle_t", "ulong"),
        ("ControllerAnalogActionHandle_t", "ulong"),
        ("ControllerDigitalActionHandle_t", "ulong"),
    ):
        profile, error = steam_abi.abi_profile(
            f"{type_name} Echo( {type_name} value )", "Echo"
        )
        require(
            error is None
            and profile["returns"] == expected
            and profile["arguments"] == [expected],
            f"handle typedef {type_name} must classify as {expected}: {profile} {error}",
        )

    def historical(methods):
        return {
            "interfaces": {
                "ISteamTest000": {
                    "family": "ISteamTest",
                    "versionString": "SteamTest000",
                    "versionNumber": 0,
                    "methods": methods,
                }
            }
        }

    old_methods = [
        {"name": "Keep", "signature": "int Keep( const char *pchName )"}
    ]
    empty = {"schema": steam_catalog.IMPORTED_SCHEMA, "sources": [], "interfaces": {}}
    trailing, trailing_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed={
            "files": {},
            "interfaces": {
                "ISteamTrailing001": {
                    "family": "ISteamTrailing",
                    "versionString": "SteamTrailing001",
                    "versionNumber": 1,
                    "methods": [
                        {"name": "Ping", "signature": "void Ping()"},
                        {
                            "name": "~ISteamTrailing",
                            "signature": "virtual ~ISteamTrailing()",
                            "destructor": True,
                        },
                    ],
                }
            },
        },
        label="trailing-sdk",
        include_new_families=True,
    )
    trailing_entry = trailing["interfaces"]["ISteamTrailing001"]
    trailing_methods = steam_catalog.flatten_imported(trailing)
    require(
        trailing_entry["slotCount"] == 2
        and generate.vtable_table_shape(trailing_methods) == (2, [1]),
        f"trailing destructor slot was lost: {trailing_entry} {trailing_methods}",
    )
    skipped, summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed=historical(old_methods),
        label="old-sdk",
    )
    require(
        summary["importedInterfaces"] == 0
        and skipped["observations"][0]["reason"] == "not_newer_than_known_catalog",
        (summary, skipped["observations"]),
    )
    imported, summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed=historical(old_methods),
        label="old-sdk",
        include_history=True,
    )
    require(
        summary["importedInterfaces"] == 1
        and summary["handlerReuse"] == 1
        and "ISteamTest000" in imported["interfaces"],
        summary,
    )
    unclassified, summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed=historical(
            [
                {
                    "name": "Broken",
                    "signature": "void Broken( Mystery_t value )",
                    "parseError": "Unrecognized type: Mystery_t",
                }
            ]
        ),
        label="broken-sdk",
        include_history=True,
    )
    require(
        summary["importedInterfaces"] == 0
        and unclassified["observations"][0]["reason"]
        == "unclassified_methods_not_imported",
        (summary, unclassified["observations"]),
    )
    frontier = generate.x86_tolerant_interfaces(
        [
            {"interface": "ISteamTest001"},
            {"interface": "ISteamTest002"},
            {"interface": "ISteamTest004"},
            {"interface": "ISteamOther002"},
        ]
    )
    require(
        frontier == {"ISteamTest002", "ISteamTest004", "ISteamOther002"},
        frontier,
    )


def test_existing_version_appends():
    empty = {
        "schema": steam_catalog.IMPORTED_SCHEMA,
        "sources": [],
        "interfaces": {},
        "appends": {},
    }
    appended, summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed=parsed_base_version(
            base_declarations(
                [{"name": "Appended", "signature": "bool Appended( const char *pchValue )"}]
            )
        ),
        label="append-sdk",
    )
    require(
        summary["importedInterfaces"] == 0
        and summary["appendedInterfaces"] == 1
        and summary["appendedMethods"] == 1,
        summary,
    )
    append_entry = appended["appends"]["ISteamTest001"]
    require(
        append_entry["versionString"] == "SteamTest001"
        and append_entry["methods"]
        == [
            {
                "slot": 4,
                "method": "Appended",
                "signature": "bool Appended( const char *pchValue )",
                "classification": "direct_forwarder",
                "handlerReuse": False,
                "sourceLabel": "append-sdk",
            }
        ],
        append_entry,
    )
    require(
        any(
            observation["reason"] == "existing_version_appended"
            and observation["methods"] == ["Appended"]
            and observation["slots"] == [4]
            for observation in appended["observations"]
        ),
        appended["observations"],
    )
    flattened = steam_catalog.flatten_imported(appended)
    appended_method = next(
        method for method in flattened if method["interface"] == "ISteamTest001"
    )
    require(
        appended_method["slot"] == 4
        and appended_method["imported"]
        and appended_method["appendOnly"]
        and appended_method["sourceLabel"] == "append-sdk",
        appended_method,
    )
    _, status = generate.rule(
        appended_method, forward_call(appended_method)
    )
    require(
        status == "direct_forward",
        f"appended method inherited a local handler: {status}",
    )
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "imported.json"
        path.write_text(json.dumps(appended), encoding="utf-8")
        loaded = steam_catalog.load_imported_document(path)
        require(
            any(
                method["interface"] == "ISteamTest001"
                and method["slot"] == 4
                and method["appendOnly"]
                for method in steam_catalog.flatten_imported(loaded)
            ),
            "appended methods survive the imported-catalog JSON round-trip",
        )

    # Re-importing the same snapshot must not duplicate the appended method.
    # The label remains authoritative, so its contribution is detected again
    # rather than being treated as pre-existing evidence from another snapshot.
    repeated, repeated_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=appended,
        parsed=parsed_base_version(
            base_declarations(
                [{"name": "Appended", "signature": "bool Appended( const char *pchValue )"}]
            )
        ),
        label="append-sdk",
    )
    require(
        repeated_summary["appendedInterfaces"] == 1
        and repeated_summary["appendedMethods"] == 1
        and len(repeated["appends"]["ISteamTest001"]["methods"]) == 1
        and any(
            observation["reason"] == "existing_version_appended"
            for observation in repeated["observations"]
        ),
        (repeated_summary, repeated["observations"]),
    )

    # A later snapshot may append another method. Earlier bytes must stay
    # untouched and each method keeps the source label that first saw it.
    cumulative, cumulative_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=repeated,
        parsed=parsed_base_version(
            base_declarations(
                [
                    {"name": "Appended", "signature": "bool Appended( const char *pchValue )"},
                    {"name": "Later", "signature": "void Later( uint32 nValue )"},
                ]
            )
        ),
        label="append-2-sdk",
    )
    methods = cumulative["appends"]["ISteamTest001"]["methods"]
    require(
        cumulative_summary["appendedMethods"] == 1
        and [(method["slot"], method["method"], method["sourceLabel"]) for method in methods]
        == [(4, "Appended", "append-sdk"), (5, "Later", "append-2-sdk")],
        (cumulative_summary, methods),
    )

    # Re-importing an older label that still has its own append must restore
    # that contribution and keep the later label's higher-slot append.
    reapplied, reapplied_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=cumulative,
        parsed=parsed_base_version(
            base_declarations(
                [{"name": "Appended", "signature": "bool Appended( const char *pchValue )"}]
            )
        ),
        label="append-sdk",
    )
    require(
        reapplied_summary["appendedMethods"] == 1
        and [
            (method["slot"], method["method"], method["sourceLabel"])
            for method in reapplied["appends"]["ISteamTest001"]["methods"]
        ]
        == [(4, "Appended", "append-sdk"), (5, "Later", "append-2-sdk")],
        f"re-importing an older label lost its append: {reapplied['appends']}",
    )

    # An older snapshot without the appended methods is still valid evidence;
    # it must not remove the union accumulated from newer snapshots.
    older, older_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=cumulative,
        parsed=parsed_base_version(base_declarations()),
        label="older-sdk",
    )
    require(
        older_summary["appendedMethods"] == 0
        and len(older["appends"]["ISteamTest001"]["methods"]) == 2
        and any(
            observation["label"] == "older-sdk"
            and observation["reason"] == "already_in_base_catalog"
            for observation in older["observations"]
        ),
        (older_summary, older["observations"]),
    )

    # A label that no longer contains the method retracts only its own append;
    # appends first observed by other labels remain in the union.
    retracted, retracted_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=cumulative,
        parsed=parsed_base_version(base_declarations()),
        label="append-sdk",
    )
    require(
        retracted_summary["appendedMethods"] == 0
        and [
            (method["slot"], method["method"], method["sourceLabel"])
            for method in retracted["appends"]["ISteamTest001"]["methods"]
        ]
        == [(5, "Later", "append-2-sdk")]
        and not any(
            source["label"] == "append-sdk" and "appends" in source
            for source in retracted["sources"]
        ),
        (retracted_summary, retracted["appends"], retracted["sources"]),
    )

    # A same-version signature change is not an append. It is reported and
    # never silently folded into the vtable.
    changed, changed_summary = import_catalog.merge_import(
        base_methods=BASE,
        imported_document=empty,
        parsed=parsed_base_version(
            [
                {"name": "Keep", "signature": "int Keep( int nValue )"},
                {"name": "ForwardAppId", "signature": "void ForwardAppId( AppId_t appId )"},
                {"name": "Overload", "signature": "int Overload( int32 nValue )"},
                {"name": "Overload", "signature": "int Overload( float flValue )"},
            ]
        ),
        label="changed-sdk",
    )
    require(
        changed_summary["appendedMethods"] == 0
        and "ISteamTest001" not in changed["appends"]
        and any(
            observation["reason"] == "existing_version_changed"
            for observation in changed["observations"]
        ),
        (changed_summary, changed["observations"]),
    )


def main():
    test_vtable_slot_order()
    test_legacy_signatures_and_history_import()
    test_existing_version_appends()
    global TMP
    with tempfile.TemporaryDirectory() as directory:
        TMP = Path(directory)
        (TMP / "isteamtest.h").write_text(HEADER, encoding="utf-8")
        parsed = parse_headers()
        require(
            sorted(parsed["interfaces"]) == ["ISteamBrandNew001", "ISteamTest002"],
            f"unexpected interfaces: {sorted(parsed['interfaces'])}",
        )

        document, summary = import_catalog.merge_import(
            base_methods=BASE,
            imported_document={
                "schema": steam_catalog.IMPORTED_SCHEMA,
                "sources": [],
                "interfaces": {},
            },
            parsed=parsed,
            label="test-sdk",
        )
        require(summary["importedInterfaces"] == 1, summary)
        require(summary["importedMethods"] == 5, summary)
        require(summary["handlerReuse"] == 2, summary)
        require(summary["directForwarders"] == 3, summary)
        require(
            "ISteamBrandNew001" not in document["interfaces"],
            "unknown family must not be imported by default",
        )
        methods = document["interfaces"]["ISteamTest002"]["methods"]
        require(
            [(m["slot"], m["method"], m["classification"], m["handlerReuse"]) for m in methods]
            == [
                (0, "Keep", "custom_or_adapted", True),
                (1, "ForwardAppId", "direct_forwarder", False),
                (2, "Overload", "custom_or_adapted", True),
                (3, "Overload", "direct_forwarder", False),
                (4, "BrandNew", "direct_forwarder", False),
            ],
            f"unexpected method classification: {methods}",
        )
        # MSVC places same-name overloads in reverse declaration order.
        require(
            methods[2]["signature"].startswith("int Overload(float")
            and methods[3]["signature"].startswith("int Overload(int32"),
            "overload order was not reversed into vtable order",
        )
        require(
            methods[0]["handlerSource"]["interface"] == "ISteamTest001"
            and methods[0]["handlerSource"]["slot"] == 0,
            methods[0],
        )

        # Re-importing the same label must replace its entries without
        # duplicating sources, observations, or interface records.
        document2, summary2 = import_catalog.merge_import(
            base_methods=BASE,
            imported_document=document,
            parsed=parsed,
            label="test-sdk",
        )
        require(summary2["importedInterfaces"] == 1, summary2)
        require(
            list(document2["interfaces"]) == ["ISteamTest002"],
            document2["interfaces"].keys(),
        )
        require(len(document2["sources"]) == 1, document2["sources"])
        require(
            len([o for o in document2["observations"] if o["reason"] == "new_family_not_imported"])
            == 1,
            document2["observations"],
        )

        # Explicit opt-in is available for callers that want catalog entries
        # for a new family; they are direct forwarders because no handler
        # source exists.
        document3, summary3 = import_catalog.merge_import(
            base_methods=BASE,
            imported_document=document,
            parsed=parsed,
            label="test-sdk",
            include_new_families=True,
        )
        require("ISteamBrandNew001" in document3["interfaces"], document3["interfaces"].keys())
        require(summary3["importedInterfaces"] == 2, summary3)
        fresh = document3["interfaces"]["ISteamBrandNew001"]["methods"]
        require(
            len(fresh) == 1
            and fresh[0]["classification"] == "direct_forwarder"
            and not fresh[0]["handlerReuse"],
            fresh,
        )

        # Generator policy: an imported method with an exact curated handler
        # reuses its behavior; an unknown method stays a direct forwarder even
        # if its family has name-based handlers for other methods.
        imported_known = forwarded_imported_method(
            "ISteamUser099",
            2,
            "GetSteamID",
            "CSteamID GetSteamID()",
            reused=True,
        )
        known_body, known_status = generate.rule(
            imported_known, forward_call(imported_known)
        )
        require(
            known_status == "adapted_forward" and "Runtime.SteamId" in known_body,
            (known_status, known_body),
        )
        imported_unknown = forwarded_imported_method(
            "ISteamUser099",
            2,
            "GetSteamID",
            "CSteamID GetSteamID()",
            reused=False,
        )
        _, unknown_status = generate.rule(
            imported_unknown, forward_call(imported_unknown)
        )
        require(
            unknown_status == "direct_forward",
            f"imported method without a curated handler was not pass-through: {unknown_status}",
        )
        imported_apps = forwarded_imported_method(
            "ISteamApps099",
            0,
            "BIsSubscribed",
            "bool BIsSubscribed()",
            reused=True,
        )
        _, apps_status = generate.rule(imported_apps, forward_call(imported_apps))
        require(
            apps_status == "recovered_constant",
            f"portable Apps constant handler changed: {apps_status}",
        )
        imported_apps_unknown = forwarded_imported_method(
            "ISteamApps099",
            30,
            "FutureOwnershipQuery",
            "bool FutureOwnershipQuery( uint32 appId )",
            reused=False,
        )
        _, apps_unknown_status = generate.rule(
            imported_apps_unknown, forward_call(imported_apps_unknown)
        )
        require(
            apps_unknown_status == "direct_forward",
            f"unknown Apps method did not stay pass-through: {apps_unknown_status}",
        )
        for method in generate.BASE_METHODS:
            if method["classification"] != "direct_forwarder":
                continue
            returns, arguments, _ = generate.parse(method)
            types = ", ".join(["nint"] + arguments + [returns])
            comma = ", " if arguments else ""
            forward = (
                f"((delegate* unmanaged[Cdecl]<{types}>)"
                f"GetOriginalMethodMapped(self, {method['slot']}))"
                f"(GetOriginalInterface(self){comma}"
                + ", ".join(f"p{index}" for index in range(len(arguments)))
                + ")"
            )
            if returns != "void":
                forward = "return " + forward
            _, status = generate.rule(method, forward)
            require(
                status in {"direct_forward", "forward_unreconstructed"},
                f"base method {method['interface']}/{method['method']} is classified "
                f"direct_forwarder but resolves to {status}",
            )

        # The checked-in base catalog must match header-derived slots. The
        # archive headers are required evidence, not an optional local cache.
        manifest = steam_sources.load_manifest(
            ROOT / "build/metadata/sdk-sources.json"
        )
        entry = steam_sources.find_snapshot(manifest, "1.65a")
        cached = ROOT / "artifacts/cache/sdk-headers/1.65a"
        if entry is None or not cached.is_dir():
            raise AssertionError(
                "archive headers for snapshot 1.65a are missing from "
                f"{cached}; run tools/steam-tools.ps1 abi-history --download-only "
                "(build/Verify.ps1 fetches them before the tool checks)"
            )
        headers = steam_sources.verify_cached_snapshot(
            "1.65a", cached, manifest, entry
        )
        warnings = []
        archived = steam_sdk.parse_headers(
            "cached-1.65a", cached, headers, warnings
        )
        require(not warnings, warnings)
        base, _ = steam_catalog.load_base_methods()
        base_interfaces = {method["interface"] for method in base}
        catalog_methods = base + steam_catalog.flatten_imported(
            steam_catalog.load_imported_document()
        )
        expected = {}
        for method in catalog_methods:
            if method["interface"] not in base_interfaces:
                continue
            expected[method["interface"]] = expected.get(method["interface"], {})
            expected[method["interface"]][
                steam_abi.signature_identity(method["signature"], method["method"])
            ] = method["slot"]
        checked = 0
        for interface_id, archived_entry in archived["interfaces"].items():
            if interface_id not in expected:
                continue
            for method in steam_sdk.assign_vtable_slots(
                archived_entry["methods"]
            ):
                identity = steam_abi.signature_identity(
                    method["signature"], method["name"]
                )
                require(
                    expected[interface_id][identity] == method["slot"],
                    f"header-derived slot mismatch for {interface_id} {method['name']}",
                )
                checked += 1
        require(
            checked == sum(len(methods) for methods in expected.values()) and checked > 0,
            f"checked {checked} header methods, base catalog has "
            f"{sum(len(methods) for methods in expected.values())}",
        )

    print("PASS: catalog import slot, overload, handler-reuse, and merge checks")


if __name__ == "__main__":
    main()
