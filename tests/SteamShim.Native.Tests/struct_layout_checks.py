#!/usr/bin/env python3
"""Checks for SDK struct-layout evidence and its derived ABI gates."""

import json
import re
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import derive_abi_history  # noqa: E402
import steam_abi  # noqa: E402
import steam_sdk  # noqa: E402


def test_parser_normalization():
    macro = """#define DEFINE_CALLBACK(callbackname, callbackid) \\
struct callbackname##_t { \\
    int value; \\
}
class ISteamTest
{
public:
    virtual void Ping() = 0;
};
"""
    code = steam_sdk.strip_preprocessor(macro)
    require("callbackname##_t" not in code, code)
    require("class ISteamTest" in code, code)

    conditional = """
#ifdef _PS3
virtual void Ps3Only() = 0;
#endif
#if defined(_WIN32) && !defined(_X360)
virtual void WindowsOnly() = 0;
#else
virtual void PosixOnly() = 0;
#endif
#if defined(_PS3) || defined(_SERVER)
virtual void ServerOnly() = 0;
#endif
#ifdef STEAMNETWORKINGSOCKETS_ENABLE_SDR
virtual void SdrOnly() = 0;
#endif
"""
    filtered = steam_sdk.strip_preprocessor(conditional)
    require("WindowsOnly" in filtered, filtered)
    require("SdrOnly" in filtered, filtered)
    for hidden in ("Ps3Only", "PosixOnly", "ServerOnly"):
        require(hidden not in filtered, f"{hidden} leaked: {filtered}")

    leading_not = """
#if !defined(_WIN32)
virtual void NotWindows() = 0;
#else
virtual void WindowsBranch() = 0;
#endif
"""
    filtered_not = steam_sdk.strip_preprocessor(leading_not)
    require(
        "WindowsBranch" in filtered_not and "NotWindows" not in filtered_not,
        f"leading ! evaluated incorrectly: {filtered_not}",
    )
    require(
        not steam_sdk._eval_condition("!defined(_WIN32)", steam_sdk.DEFAULT_MACROS),
        "a leading ! must negate the condition",
    )

    condition_warnings = []
    fallback = steam_sdk.strip_preprocessor(
        "#if __has_include(<x>)\nvirtual void Fallback();\n#endif\n",
        warnings=condition_warnings,
    )
    require(
        "Fallback" in fallback
        and any("cannot evaluate preprocessor condition" in item for item in condition_warnings),
        f"unevaluable conditions must be surfaced: {condition_warnings}",
    )
    unknown_branches = """
#if __has_include(<x>)
virtual void IfBranch();
#else
virtual void ElseBranch();
#endif
"""
    unknown_warnings = []
    filtered_unknown = steam_sdk.strip_preprocessor(
        unknown_branches, warnings=unknown_warnings
    )
    require(
        "IfBranch" in filtered_unknown
        and "ElseBranch" in filtered_unknown
        and unknown_warnings,
        "an unevaluable condition must keep both possible branches",
    )

    precedence = """
#if !1 & 0
virtual void WrongNotPrecedence() = 0;
#else
virtual void CorrectNotPrecedence() = 0;
#endif
#if 0 & 0 == 0
virtual void WrongEqualityPrecedence() = 0;
#else
virtual void CorrectEqualityPrecedence() = 0;
#endif
#if 0 && (1 ? 1 : 0)
virtual void WrongShortCircuit() = 0;
#else
virtual void CorrectShortCircuit() = 0;
#endif
#define FLAGS (1 << 3)
#if FLAGS & 8
virtual void MacroExpression() = 0;
#endif
"""
    filtered_precedence = steam_sdk.strip_preprocessor(precedence)
    for visible in (
        "CorrectNotPrecedence",
        "CorrectEqualityPrecedence",
        "CorrectShortCircuit",
        "MacroExpression",
    ):
        require(visible in filtered_precedence, filtered_precedence)
    for hidden in (
        "WrongNotPrecedence",
        "WrongEqualityPrecedence",
        "WrongShortCircuit",
    ):
        require(hidden not in filtered_precedence, filtered_precedence)
    require(
        not steam_sdk._eval_condition("!1 & 0", {}),
        "unary ! must bind tighter than bitwise &",
    )
    require(
        not steam_sdk._eval_condition("!2 == 1", {}),
        "unary ! must bind tighter than ==",
    )
    require(
        not steam_sdk._eval_condition("0 & 0 == 0", {}),
        "== must bind tighter than bitwise &",
    )
    require(
        not steam_sdk._eval_condition("0 && (1 ? 1 : 0)", {}),
        "&& must short-circuit and not evaluate the ternary",
    )
    require(
        steam_sdk._eval_condition("0 && (1 / 0)", {}) == False
        and steam_sdk._eval_condition("1 || (1 / 0)", {}) == True
        and steam_sdk._eval_condition("0 ? (1 / 0) : 1", {}) == True,
        "&&, || and ?: must short-circuit",
    )
    require(
        steam_sdk._eval_condition("FLAGS & 8", {"FLAGS": "(1 << 3)"})
        and not steam_sdk._eval_condition(
            "FLAGS & 1", {"FLAGS": "(1 << 3)"}
        ),
        "expression-valued macros must expand recursively",
    )
    require(
        not steam_sdk._eval_condition("V * 3 == 9", {"V": "1 + 2"})
        and steam_sdk._eval_condition("V * 3 == 9", {"V": "(1 + 2)"}),
        "macro replacement tokens must not gain implicit parentheses",
    )
    require(
        steam_sdk._eval_condition("defined(FLAGS) && FLAGS", {"FLAGS": "(1 << 3)"}),
        "defined() must inspect the macro table without expanding its value",
    )
    character_warnings = []
    require(
        steam_sdk._eval_condition("'A' == 65", {}, character_warnings)
        and steam_sdk._eval_condition("'\\n' == 10", {}, character_warnings)
        and steam_sdk._eval_condition("'\\x41' == 65", {}, character_warnings)
        and not steam_sdk._eval_condition("'A' == 66", {}, character_warnings)
        and not character_warnings,
        "C character constants must evaluate in preprocessor conditions",
    )
    invalid_macro_warnings = []
    require(
        steam_sdk._eval_condition(
            "BAD", {"BAD": "(1 +"}, invalid_macro_warnings
        )
        and invalid_macro_warnings,
        "an invalid macro expression must fail closed with a warning",
    )

    plain = steam_abi.signature_identity(
        "void Probe(char *value, uint32 count)", "Probe"
    )
    for annotation in (
        "OUT_STRUCT()",
        "OUT_STRING()",
        "OUT_BUFFER_COUNT(count)",
        "OUT_STRING_COUNT(count)",
        "BUFFER_COUNT(count)",
        "DESC(description)",
    ):
        annotated = steam_abi.signature_identity(
            f"void Probe({annotation} char *value, uint32 count)", "Probe"
        )
        require(
            annotated == plain,
            f"{annotation} must not affect the ABI identity",
        )

    original = {
        "name": "Probe",
        "signature": "void Probe(char *value, uint32 count)",
    }
    renamed = {
        "name": "Probe",
        "signature": (
            "void Probe(OUT_STRING() char *value_Deprecated = 0, uint32 count)"
        ),
    }
    require(
        derive_abi_history.method_layout_identity(original)
        == derive_abi_history.method_layout_identity(renamed),
        "documentation and parameter-name changes must not count as a layout change",
    )


def test_virtual_destructor_occupies_vtable_slot():
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        (root / "isteamdestructor.h").write_text(
            '#define STEAMDESTRUCTOR_INTERFACE_VERSION "SteamDestructor001"\n'
            "class ISteamDestructor {\n"
            "public:\n"
            "    virtual ~ISteamDestructor() {}\n"
            "    virtual void Ping() = 0;\n"
            "};\n",
            encoding="utf-8",
        )
        warnings = []
        parsed = steam_sdk.parse_headers(
            "destructor-fixture",
            root,
            ["isteamdestructor.h"],
            warnings,
        )
    entry = parsed["interfaces"].get("ISteamDestructor001")
    require(entry is not None, f"destructor interface was dropped: {warnings}")
    ordered = steam_sdk.assign_vtable_slots(entry["methods"])
    require(
        ordered[0].get("destructor") is True
        and ordered[0]["name"] == "~ISteamDestructor"
        and ordered[1]["name"] == "Ping"
        and ordered[1]["slot"] == 1,
        f"a virtual destructor must occupy slot 0: {ordered}",
    )


def test_htmlsurface_destructor_slots_match_flat_registry():
    header = (
        ROOT
        / "artifacts/cache/partner-sdk/extracted/1.65/isteamhtmlsurface.h"
    )
    require(header.exists(), f"cached HTMLSurface header is missing: {header}")
    warnings = []
    parsed = steam_sdk.parse_headers(
        "htmlsurface-fixture", header.parent, ["isteamhtmlsurface.h"], warnings
    )
    require(not warnings, f"HTMLSurface header has unclassified types: {warnings}")
    entry = parsed["interfaces"].get("ISteamHTMLSurface005")
    require(entry is not None, f"HTMLSurface005 was not parsed: {warnings}")
    ordered = steam_sdk.assign_vtable_slots(entry["methods"])
    destructor = next(
        (method for method in ordered if method.get("destructor")), None
    )
    require(
        destructor is not None and destructor["slot"] == 0,
        f"HTMLSurface destructor must occupy slot 0: {ordered[:2]}",
    )
    header_slots = {
        method["name"]: method["slot"]
        for method in ordered
        if not method.get("destructor")
    }
    flat_source = (
        ROOT / "src/SteamShim.Native/Generated/FlatSlotRegistry.g.cs"
    ).read_text(encoding="utf-8-sig")
    flat_slots = {
        name: int(slot)
        for name, slot in re.findall(
            r'\("SteamHTMLSurface005", "([^"]+)"\) => (\d+),',
            flat_source,
        )
    }
    require(flat_slots, "the flat table has no HTMLSurface entries")
    mismatches = {
        name: (header_slots.get(name), slot)
        for name, slot in flat_slots.items()
        if header_slots.get(name) != slot
    }
    require(
        not mismatches,
        f"header-derived HTMLSurface slots disagree with the flat table: {mismatches}",
    )


SYNTHETIC = """
#pragma pack(push, 1)
const int k_bound = 4;
enum { k_enum_bound = 3 + 1 };

struct Alpha_t
{
    int m_value;
    char m_bytes[k_enum_bound];
    unsigned int m_bits : 4;
};

#pragma pack(pop)

class Holder
{
public:
    Holder()
    {
        int local = 1;
    }
    int Method( int value )
    {
        return value;
    }
    union
    {
        uint64 m_whole;
        Alpha_t m_alpha;
    };
private:
    char m_name[k_bound];
};
"""

FUNCTION_AND_INITIALIZED = """
struct FunctionMember_t
{
    int m_a;
    void (*m_cb)(int);
    int m_b;
    void (Owner::*m_member)(int);
};

struct InitializedMember_t
{
    int m_a;
    unsigned int m_flags = {1};
    int m_b;
    int m_values[2] = {1, 2};
};

struct InitializedFunctionPointer_t
{
    int m_a;
    void (*m_cb)(int) = { nullptr };
    int m_b;
};

struct MethodsAndMembers_t
{
    void Update() { int local = 1; }
    void (*m_cb)(int);
    int m_value = {2};
};
"""


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def test_synthetic_layouts():
    layouts = steam_sdk.parse_layouts({"synthetic.h": SYNTHETIC})
    alpha = layouts["Alpha_t"]
    require(alpha["kind"] == "struct", alpha)
    require(alpha["pack"] == 1, alpha)
    require("char m_bytes[4]" in alpha["members"], alpha["members"])
    require("unsigned int m_bits : 4" in alpha["members"], alpha["members"])

    holder = layouts["Holder"]
    require(holder["kind"] == "class", holder)
    require(holder["pack"] is None, holder)
    require("char m_name[4]" in holder["members"], holder["members"])
    require(
        any("union" in member and "Alpha_t m_alpha" in member for member in holder["members"]),
        holder["members"],
    )
    require(
        not any("return" in member or "local" in member for member in holder["members"]),
        f"method bodies leaked into layout: {holder['members']}",
    )

    changed = SYNTHETIC.replace("k_enum_bound = 3 + 1", "k_enum_bound = 3 + 2")
    changed_layouts = steam_sdk.parse_layouts({"synthetic.h": changed})
    require(
        layouts["Alpha_t"]["hash"] != changed_layouts["Alpha_t"]["hash"],
        "array-bound constant change did not change the layout hash",
    )

    changed_pack = SYNTHETIC.replace("#pragma pack(push, 1)", "#pragma pack(push, 2)")
    changed_layouts = steam_sdk.parse_layouts({"synthetic.h": changed_pack})
    require(
        layouts["Alpha_t"]["pack"] != changed_layouts["Alpha_t"]["pack"],
        "packing change did not survive into the layout evidence",
    )
    require(
        layouts["Alpha_t"]["hash"] != changed_layouts["Alpha_t"]["hash"],
        "packing change did not change the layout hash",
    )


def test_function_pointer_and_initialized_members():
    layouts = steam_sdk.parse_layouts(
        {"synthetic-members.h": FUNCTION_AND_INITIALIZED}
    )
    function_member = layouts["FunctionMember_t"]
    require(
        function_member["members"]
        == [
            "int m_a",
            "void (*m_cb)(int)",
            "int m_b",
            "void (Owner::*m_member)(int)",
        ],
        function_member["members"],
    )
    initialized = layouts["InitializedMember_t"]
    require(
        initialized["members"]
        == [
            "int m_a",
            "unsigned int m_flags = {1}",
            "int m_b",
            "int m_values[2] = {1, 2}",
        ],
        initialized["members"],
    )
    initialized_function = layouts["InitializedFunctionPointer_t"]
    require(
        initialized_function["members"]
        == [
            "int m_a",
            "void (*m_cb)(int) = { nullptr }",
            "int m_b",
        ],
        initialized_function["members"],
    )
    mixed = layouts["MethodsAndMembers_t"]
    require(
        mixed["members"] == ["void (*m_cb)(int)", "int m_value = {2}"],
        mixed["members"],
    )

    changed_function = steam_sdk.parse_layouts(
        {
            "synthetic-members.h": FUNCTION_AND_INITIALIZED.replace(
                "void (*m_cb)(int)", "void (*m_cb)(float)", 1
            )
        }
    )
    require(
        changed_function["FunctionMember_t"]["hash"]
        != function_member["hash"],
        "function-pointer argument change did not change the layout hash",
    )
    removed_function = steam_sdk.parse_layouts(
        {
            "synthetic-members.h": FUNCTION_AND_INITIALIZED.replace(
                "    void (*m_cb)(int);\n", "", 1
            )
        }
    )
    require(
        removed_function["FunctionMember_t"]["members"]
        != function_member["members"]
        and removed_function["FunctionMember_t"]["hash"] != function_member["hash"],
        "removing a function-pointer member did not change the layout evidence",
    )
    changed_initialized = steam_sdk.parse_layouts(
        {
            "synthetic-members.h": FUNCTION_AND_INITIALIZED.replace(
                "unsigned int m_flags = {1}", "int m_flags = {1}"
            )
        }
    )
    require(
        changed_initialized["InitializedMember_t"]["hash"]
        != initialized["hash"],
        "initialized member type change did not change the layout hash",
    )
    changed_initializer = steam_sdk.parse_layouts(
        {
            "synthetic-members.h": FUNCTION_AND_INITIALIZED.replace(
                "unsigned int m_flags = {1}", "unsigned int m_flags = {2}"
            )
        }
    )
    require(
        changed_initializer["InitializedMember_t"]["hash"] != initialized["hash"],
        "initializer value change did not change the layout hash",
    )


def test_dependency_classification():
    method = {
        "interface": "ISteamTest002",
        "slot": 0,
        "method": "Foo",
        "signature": "void Foo( CSteamID id, CSteamID *other )",
        "classification": "custom_or_adapted",
    }
    dependencies = derive_abi_history.struct_dependencies_for_method(
        method, {"CSteamID"}, set()
    )
    require(
        dependencies
        == [
            {
                "name": "CSteamID",
                "byValue": True,
                "layoutSensitive": True,
                "manual": False,
            }
        ],
        dependencies,
    )

    pointer_method = {
        "interface": "ISteamTest002",
        "slot": 1,
        "method": "Bar",
        "signature": "void Bar( SteamNetworkingIdentity *identity )",
        "classification": "custom_or_adapted",
    }
    dependencies = derive_abi_history.struct_dependencies_for_method(
        pointer_method, {"SteamNetworkingIdentity"}, set()
    )
    require(
        dependencies[0]["byValue"] is False
        and dependencies[0]["layoutSensitive"] is False,
        dependencies,
    )
    dependencies = derive_abi_history.struct_dependencies_for_method(
        pointer_method, {"SteamNetworkingIdentity"}, {"SteamNetworkingIdentity"}
    )
    require(
        dependencies[0]["byValue"] is False
        and dependencies[0]["layoutSensitive"] is True
        and dependencies[0]["manual"] is True,
        dependencies,
    )


def test_derived_layout_gate():
    catalog_method = {
        "interface": "ISteamTest002",
        "slot": 0,
        "method": "Foo",
        "signature": "void Foo( CSteamID id )",
        "classification": "custom_or_adapted",
    }
    history_method = {
        "name": "Foo",
        "returns": "void",
        "arguments": ["ulong"],
        "hiddenReturn": False,
    }
    interfaces = {
        "ISteamTest": {
            "ISteamTest001": {
                "versionNumber": 1,
                "evidence": ["snapshot-1"],
                "methods": [history_method],
            },
            "ISteamTest002": {
                "versionNumber": 2,
                "evidence": ["snapshot-2"],
                "methods": [history_method],
            },
        }
    }
    snapshots = {
        "snapshot-1": {"layouts": {"Widget_t": {"hash": "old"}}},
        "snapshot-2": {"layouts": {"Widget_t": {"hash": "new"}}},
    }
    dependencies = {
        ("ISteamTest002", 0): [
            {
                "name": "Widget_t",
                "byValue": False,
                "layoutSensitive": True,
                "manual": True,
            }
        ]
    }
    warnings = []
    original = derive_abi_history.steam_catalog.load_all_methods
    derive_abi_history.steam_catalog.load_all_methods = lambda: ([catalog_method], [])
    try:
        derived = derive_abi_history.derive_catalog_gates(
            interfaces, warnings, snapshots, dependencies
        )
    finally:
        derive_abi_history.steam_catalog.load_all_methods = original
    entry = derived["ISteamTest002"]["0"]
    require(entry["signatureIncompatibleVersions"] == [], entry)
    require(entry["layoutIncompatibleVersions"] == [1], entry)
    require(entry["derivedMinimumVersion"] == 2, entry)
    require(entry["layoutBaseline"] == "snapshot-2", entry)
    require(
        entry["layoutChanges"][0]["struct"] == "Widget_t"
        and entry["layoutChanges"][0]["olderHash"] == "old",
        entry,
    )


def test_method_rename_alias():
    name = "InitiateGameConnection_DEPRECATED"
    profile, error = steam_abi.abi_profile(
        "int InitiateGameConnection_DEPRECATED(void *pAuthBlob, int cbMaxAuthBlob, "
        "CSteamID steamIDGameServer, uint32 unIPServer, uint16 usPortServer, bool bSecure)",
        name,
    )
    require(error is None, error)
    older = [{"name": "InitiateGameConnection", **profile}]
    abi_profile = (
        profile["returns"],
        tuple(profile["arguments"]),
        bool(profile["hiddenReturn"]),
    )
    require(
        not derive_abi_history.history_matches(older, name, abi_profile),
        "the old spelling is not an implicit name match",
    )
    aliases = derive_abi_history.METHOD_NAME_ALIASES[("ISteamUser", name)]
    require(
        derive_abi_history.history_matches(older, name, abi_profile, aliases),
        "the explicit rename alias preserves the identical ABI profile",
    )


def test_checked_in_history():
    path = ROOT / "build/metadata/abi-history.json"
    history = json.loads(path.read_text(encoding="utf-8-sig"))
    require(history["schema"] == "steamshim.abi-history/2", history.get("schema"))
    require(
        not any("has unbalanced braces" in warning for warning in history["warnings"]),
        history["warnings"],
    )
    changed = [
        warning
        for warning in history["warnings"]
        if "methods changed other than by appending" in warning
    ]
    require(
        len(changed) == len(set(changed)),
        f"repeated method-change warnings: {changed}",
    )
    expected_changed = {
        "1.37: ISteamClient017 methods changed other than by appending",
        "1.41: ISteamClient017 methods changed other than by appending",
        "1.42: ISteamClient017 methods changed other than by appending",
        "1.52: ISteamUser021 methods changed other than by appending",
    }
    unexpected = sorted(set(changed) - expected_changed)
    missing = sorted(expected_changed - set(changed))
    require(
        not unexpected and not missing,
        f"non-append method warnings changed: unexpected={unexpected}, missing={missing}",
    )
    tracked = set(history["structEvidence"]["tracked"])
    expected = {
        "CGameID",
        "CSteamID",
        "FriendGameInfo_t",
        "LeaderboardEntry_t",
        "SteamItemDetails_t",
        "SteamNetworkingIdentity",
        "SteamParamStringArray_t",
        "SteamUGCDetails_t",
    }
    require(expected <= tracked, tracked)
    require("1.65a" in history["structLayouts"], history["structLayouts"].keys())
    require(
        "SteamIDComponent_t"
        in history["structLayouts"]["1.65a"]["CSteamID"]["dependencies"],
        history["structLayouts"]["1.65a"]["CSteamID"],
    )
    ugc = history["catalogGates"]["ISteamUGC021"]["5"]
    require(ugc["layoutIncompatibleVersions"], ugc)
    require(ugc["derivedMinimumVersion"] >= 19, ugc)
    require(
        any(
            dependency["name"] == "SteamUGCDetails_t"
            and dependency["layoutSensitive"]
            for dependency in ugc["structDependencies"]
        ),
        ugc,
    )
    steam_id = history["catalogGates"]["ISteamUser023"]["2"]
    require(
        # 1.03 and later use the same little-endian CSteamID bitfield layout as
        # the baseline; only the earliest anonymous-field versions differ.
        steam_id["layoutIncompatibleVersions"] == [9, 10]
        and steam_id["derivedMinimumVersion"] == 11
        and steam_id["layoutBaseline"] == "1.65a"
        and any(
            dependency["name"] == "CSteamID" and dependency["byValue"]
            for dependency in steam_id["structDependencies"]
        ),
        steam_id,
    )
    initiate = history["catalogGates"]["ISteamUser023"]["3"]
    require(
        initiate["derivedMinimumVersion"] == 11
        and 21 not in initiate["signatureIncompatibleVersions"],
        initiate,
    )


def test_cached_headers():
    manifest_path = ROOT / "build/metadata/sdk-sources.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    cached = ROOT / "artifacts/cache/sdk-headers/1.65a"
    if not all((cached / name).exists() for name in manifest["headers"]):
        return
    warnings = []
    parsed = steam_sdk.parse_headers(
        "cached-1.65a", cached, manifest["headers"], warnings
    )
    require(not warnings, warnings)
    layouts = parsed["layouts"]
    require(
        layouts["CSteamID"]["kind"] == "class" and layouts["CSteamID"]["pack"] == 1,
        layouts["CSteamID"],
    )
    require(
        layouts["SteamUGCDetails_t"]["pack"] == 8
        and "char m_rgchTitle[129]" in layouts["SteamUGCDetails_t"]["members"],
        layouts["SteamUGCDetails_t"],
    )
    require(
        "CSteamID" in layouts["FriendGameInfo_t"]["dependencies"],
        layouts["FriendGameInfo_t"],
    )
    require(
        any(
            "char m_szGenericString[32]" in member
            for member in layouts["SteamNetworkingIdentity"]["members"]
        ),
        layouts["SteamNetworkingIdentity"],
    )


def main():
    test_parser_normalization()
    test_virtual_destructor_occupies_vtable_slot()
    test_htmlsurface_destructor_slots_match_flat_registry()
    test_synthetic_layouts()
    test_function_pointer_and_initialized_members()
    test_dependency_classification()
    test_derived_layout_gate()
    test_method_rename_alias()
    test_checked_in_history()
    test_cached_headers()
    print("PASS: struct layout extraction, dependency classification, and gate evidence checks")


if __name__ == "__main__":
    main()
