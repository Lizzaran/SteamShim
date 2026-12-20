#!/usr/bin/env python3
"""Checks for SDK struct-layout evidence and its derived ABI gates."""

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import derive_abi_history  # noqa: E402
import steam_abi  # noqa: E402
import steam_sdk  # noqa: E402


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
        steam_id["layoutIncompatibleVersions"] == [9, 10, 11, 12, 13]
        and steam_id["derivedMinimumVersion"] == 14
        and steam_id["layoutBaseline"] == "1.65a"
        and any(
            dependency["name"] == "CSteamID" and dependency["byValue"]
            for dependency in steam_id["structDependencies"]
        ),
        steam_id,
    )
    initiate = history["catalogGates"]["ISteamUser023"]["3"]
    require(
        initiate["derivedMinimumVersion"] == 14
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
