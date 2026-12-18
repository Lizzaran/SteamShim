"""Generate Windows x64 ABI wrappers from the supplied per-slot signature evidence.

No original SteamShim DLL is loaded by the generated projects. Forwarders call
the real Steam interface, matching the corresponding recovered method body.
Run with Python 3.10+; no packages required.
"""

import json
import os
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REPORTS = Path(os.environ.get("STEAMSHIM_GENERATION_REPORTS", ROOT / "artifacts/reports/generation"))
REPORTS.mkdir(parents=True, exist_ok=True)
METHODS = json.loads((ROOT / "build/metadata/steam-methods.json").read_text(encoding="utf-8-sig"))
# MSVC groups same-name overloads in reverse header order.
# Keep the recovered slot/RVA and correct only its signature.
OVERLOAD_FIXES = []
for _interface in dict.fromkeys((m["interface"] for m in METHODS)):
    _methods = [m for m in METHODS if m["interface"] == _interface]
    for _name in dict.fromkeys((m["method"] for m in _methods)):
        _group = [m for m in _methods if m["method"] == _name]
        if len(_group) <= 1:
            continue
        _signatures = [m["signature"] for m in _group][::-1]
        for _method, _signature in zip(_group, _signatures):
            if _method["signature"] != _signature:
                OVERLOAD_FIXES.append(
                    {
                        "interface": _interface,
                        "slot": _method["slot"],
                        "rva": _method["rva"],
                        "supplied_signature": _method["signature"],
                        "msvc_signature": _signature,
                    }
                )
            _method["signature"] = _signature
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
    "InventoryCheckResultSteamID": "InventoryHasResult(inventory, p0)",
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
    "InventoryGetResultItemProperty": "return 0;",
    "InventoryGenerateItems": "return 0;",
    "InventorySendItemDropHeartbeat": "return;",
    "InventoryGetEligiblePromoItemDefinitionIDs": "return 1;",
    "InventoryStartPurchase": "return 0;",
    "WorkshopGetItemUpdateProgress": "return 0;",
}

# Catalog adapters whose ABI is tied to the interface version they were
# recovered from. The generated stub carries the CATALOG version's argument
# list and calling convention ( and, for recovered adapters, the catalog
# struct layouts ); mounting it for an older requested version with a
# different signature is an ABI bug. The gate is keyed by the catalog
# ( interface, slot ) pair because overloads share a method name but can have
# different argument lists ( e.g. the two CreateQueryAllUGCRequest overloads ).
# DynamicTables consults GetEmulatedSlotMinimumVersion before mounting or
# remounting an adapter, and the additive fallback refuses a whole catalog
# table if any gated adapter in it is newer than the requested version.
#
# AUDIT ( R4-N-01 ): every generated recovered_local / recovered_constant /
# adapted_forward adapter was checked against the repository's version
# evidence: build/metadata/interface-tables.json ( per-version RVAs ),
# tools/generate_legacy.py's special RVA map and Interfaces/Legacy/*.cs ( the
# old ABI shapes ), and the tests that exercise them. A gate below means the
# catalog stub's ABI first exists at that family version; older versions used
# a different argument list/structure and must keep their own pass-through or
# legacy table. The gate is a minimum, so newer dynamic versions still get it.
#
#   RemoteStorage016 GetQuota slot 20 -> 14
#       RS001-013 slot 20 is RVA 0x5a8a0 ( LegacyGetQuotaUInt32, writes
#       uint32* ); RS014/016 use 0x5ab00 ( the catalog uint64* function ).
#       The 64-bit ABI therefore starts at 014, not at the catalog 016.
#   User023 GetAuthSessionTicket slot 13 -> 23
#       User015-021 slot 13 is the 3-argument legacy stub ( no
#       SteamNetworkingIdentity ); 023 is the 4-argument catalog signature
#       ( R3-N-03 ).
#   User023 GetVoice slot 10 -> 13
#       User009-012 use a different implementation; the catalog function RVA
#       0x59460 first appears in User013.
#   User023 InitiateGameConnection_DEPRECATED slot 3 -> 10
#       User009 slot 3 is RVA 0x592e0 ( LegacyInitiateGameConnection, extra
#       CGameID pointer ); User010+ use the catalog 0x59360 shape.
#   Friends018 GetFriendGamePlayed slot 7 -> 5
#       Friends003/004 use LegacyFriendSeparateOutputs ( ip/port/query port
#       pointers ); Friends005+ use the two-argument FriendGameInfo_t form
#       ( slots 9/8/7 depending on version ).
#   Inventory003 GetItemsWithPrices slot 28 / GetItemPrice slot 29 -> 3
#       Inventory002 has 0x54ba0 / 0x54bb0 legacy stubs with one price array
#       / no base price; the catalog two-price and three-argument shapes start
#       at 003.
#   UserStats013 stat/achievement adapters -> 3 ( GetStat 0/1, SetStat 2/3,
#       UpdateAvgRateStat 4, GetAchievement 5, SetAchievement 6,
#       ClearAchievement 7, GetAchievementDisplayAttribute 11,
#       IndicateAchievementProgress 12 )
#       UserStats001/002 use the legacy CGameID-carrying stubs
#       ( LegacyStatCount/StatName/AchievementName/SetStat*/SetAchievement/
#       ClearAchievement/AchDisplayAttribute ); the catalog shapes first
#       appear in 003. GetAchievementAndUnlockTime slot 8 -> 7 ( catalog RVA
#       0x58940 first appears in 007 ). GetNumAchievements slot 13 and
#       GetAchievementName slot 14 -> 11 ( the 001/002 CGameID-era entries
#       differ and the no-CGameID catalog shapes reappear in 011 ).
#       UploadLeaderboardScore slot 30 -> 6 ( UserStats005 has
#       LegacyUploadLeaderboardScore without the upload-method enum; the
#       catalog RVA 0x58930 first appears in 006 ).
#   UGC021 GetItemInstallInfo slot 77 -> 4 ( UGC002/003 use the old install
#       info / WithUpdate stubs with a different last argument ),
#       GetItemUpdateProgress slot 67 -> 4 ( UGC002/003 use the old
#       update-info stub with two extra bool outputs ),
#       CreateQueryAllUGCRequest slot 2 -> 12 ( the cursor overload; the old
#       page signature at slot 1 stays ABI-compatible and is not gated ),
#       GetNumSubscribedItems slot 74 / GetSubscribedItems slot 75 -> 21
#       ( UGC021 added the bIncludeLocallyDisabled bool ),
#       GetQueryUGCResult slot 5 -> 21 ( the caller-owned SteamUGCDetails_t
#       layout only matches the catalog from 021; UGC is already excluded
#       from pin-based mounting for the same reason, this closes the
#       additive-fallback path too ).
#
# Audited and intentionally NOT gated ( the catalog RVA/signature is present
# from the earliest supported family version or the method only exists from
# the catalog version on, so no older ABI exists to mismatch ):
#   Apps009, AppTicket001, Client023, Utils011 ( all adapters ), Friends018
#   other than GetFriendGamePlayed, User023 GetSteamID / TrackAppUsageEvent /
#   UserHasLicenseForApp / GetAuthTicketForWebApi, RemoteStorage016 other
#   than GetQuota, Inventory003 other than the two price adapters, UserStats013
#   leaderboard/global-stat adapters other than UploadLeaderboardScore, and
#   the remaining UGC021 adapters. Struct-layout-only risks that the RVA
#   evidence cannot prove ( e.g. old Inventory item structs ) remain a
#   documented residual risk.
ABI_MINIMUM_VERSIONS = {
    ("ISteamRemoteStorage016", 20): 14,  # GetQuota
    ("ISteamUser023", 3): 10,  # InitiateGameConnection_DEPRECATED
    ("ISteamUser023", 10): 13,  # GetVoice
    ("ISteamUser023", 13): 23,  # GetAuthSessionTicket
    ("ISteamFriends018", 7): 5,  # GetFriendGamePlayed
    ("ISteamInventory003", 28): 3,  # GetItemsWithPrices
    ("ISteamInventory003", 29): 3,  # GetItemPrice
    ("ISteamUserStats013", 0): 3,  # GetStat ( int32 )
    ("ISteamUserStats013", 1): 3,  # GetStat ( float )
    ("ISteamUserStats013", 2): 3,  # SetStat ( int32 )
    ("ISteamUserStats013", 3): 3,  # SetStat ( float )
    ("ISteamUserStats013", 4): 3,  # UpdateAvgRateStat
    ("ISteamUserStats013", 5): 3,  # GetAchievement
    ("ISteamUserStats013", 6): 3,  # SetAchievement
    ("ISteamUserStats013", 7): 3,  # ClearAchievement
    ("ISteamUserStats013", 8): 7,  # GetAchievementAndUnlockTime
    ("ISteamUserStats013", 11): 3,  # GetAchievementDisplayAttribute
    ("ISteamUserStats013", 12): 3,  # IndicateAchievementProgress
    ("ISteamUserStats013", 13): 11,  # GetNumAchievements
    ("ISteamUserStats013", 14): 11,  # GetAchievementName
    ("ISteamUserStats013", 30): 6,  # UploadLeaderboardScore
    ("ISteamUGC021", 2): 12,  # CreateQueryAllUGCRequest ( cursor overload )
    ("ISteamUGC021", 5): 21,  # GetQueryUGCResult ( SteamUGCDetails_t layout )
    ("ISteamUGC021", 67): 4,  # GetItemUpdateProgress
    ("ISteamUGC021", 74): 21,  # GetNumSubscribedItems ( bIncludeLocallyDisabled )
    ("ISteamUGC021", 75): 21,  # GetSubscribedItems ( bIncludeLocallyDisabled )
    ("ISteamUGC021", 77): 4,  # GetItemInstallInfo ( timestamp output )
}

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
    if not isinstance(_abi_minimum, int) or _abi_minimum <= 0:
        raise ValueError(
            f"ABI-gated adapter {( _abi_interface, _abi_slot )} needs a positive minimum version."
        )


def annotations(text):
    while m := re.search("STEAM_[A-Z_]+\\s*\\(", text):
        end, depth = (m.end(), 1)
        while depth:
            if text[end] == "(":
                depth += 1
            if text[end] == ")":
                depth -= 1
            end += 1
        text = text[: m.start()] + text[end:]
    return text


U64 = {
    "uint64",
    "SteamAPICall_t",
    "SteamLeaderboard_t",
    "SteamLeaderboardEntries_t",
    "UGCHandle_t",
    "UGCFileWriteStreamHandle_t",
    "UGCQueryHandle_t",
    "UGCUpdateHandle_t",
    "PublishedFileId_t",
    "SteamItemInstanceID_t",
    "SteamInventoryUpdateHandle_t",
    "PublishedFileUpdateHandle_t",
    "CSteamID",
    "CGameID",
}
U32 = {"uint32", "AppId_t", "DepotId_t", "AccountID_t", "RTime32", "HAuthTicket"}


def csharp_type(text):
    text = text.strip()
    if "*" in text or "&" in text or text.startswith("ISteam"):
        return "nint"
    text = text.replace("const ", "").strip()
    types = {
        "void": "void",
        "bool": "byte",
        "float": "float",
        "double": "double",
        "int64": "long",
        "uint16": "ushort",
        "int16": "short",
        "uint8": "byte",
        "int8": "sbyte",
        "char": "byte",
        "FriendsGroupID_t": "short",
    }
    if text in types:
        return types[text]
    if text in U64:
        return "ulong"
    if text in U32:
        return "uint"
    if text in {
        "int",
        "int32",
        "HSteamPipe",
        "HSteamUser",
        "SteamInventoryResult_t",
        "SteamItemDef_t",
    } or text.startswith("E"):
        return "int"
    if text in {"SteamAPIWarningMessageHook_t", "SteamAPI_CheckCallbackRegistered_t"}:
        return "nint"
    raise ValueError(f"Unrecognized type: {text}")


def parse(method):
    signature = annotations(method["signature"])
    match = re.fullmatch("(.+?)\\b" + re.escape(method["method"]) + "\\((.*)\\)", signature.strip())
    if not match:
        raise ValueError(signature)
    result, arguments = match.groups()
    args = []
    for argument in arguments.split(",") if arguments.strip() else []:
        argument = argument.split("=")[0].strip()
        if "(*)" in argument.replace(" ", ""):
            args.append("nint")
            continue
        argument = re.sub("\\b[A-Za-z_]\\w*\\s*$", "", argument).strip()
        args.append(csharp_type(argument))
    if result.strip() in {"CSteamID", "CGameID"}:
        args.insert(0, "nint")
        return ("nint", args, True)
    return (csharp_type(result), args, False)


def rule(m, cs_call):
    """Return the C# method body and its implementation category."""
    iface, name, rva = (m["interface"], m["method"], m["rva"])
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
        if domain == "Workshop" and name in {
            "GetQueryUGCPreviewURL",
            "GetQueryUGCAdditionalPreview",
        }:
            url_index = 2 if name == "GetQueryUGCPreviewURL" else 3
            call = f"CopyWorkshopPreviewUrl(workshop, config, p0, p{url_index}, p{url_index + 1})"
        body = LOCAL_OPERATION_CONSTANTS.get(handler)
        if body is None:
            body = call + "; return;" if returns == "void" else "return " + call + ";"
        return ("lock (SynchronizationRoot) { " + context + body + " }", "recovered_local")
    if rva == "0x54b10":
        return ("return 1;", "recovered_constant")
    if rva in {"0x54980", "0x4a780"}:
        return ("return 0;", "recovered_constant")
    if rva == "0x54a50":
        return ("return;", "recovered_constant")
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
    if iface.startswith("ISteamUser0") and name == "TrackAppUsageEvent":
        return (
            "var gameId=*(ulong*)p0; ((delegate* unmanaged[Cdecl]<nint,nint,int,nint,void>)GetOriginalMethod(self,5))(GetOriginalInterface(self),(nint)(&gameId),p1,p2);",
            "adapted_forward",
        )
    if iface.startswith("ISteamUser0") and name == "GetSteamID":
        return (
            f"var result = {cs_call.removeprefix('return ')}; if (p0 != 0) Runtime.SteamId = *(ulong*)p0; return result;",
            "adapted_forward",
        )
    if iface.startswith("ISteamUser0") and name == "GetAuthSessionTicket":
        # The generated body calls GetOriginalMethod(self, 13): the adapter is
        # bound to its catalog slot and must never be remounted at a different
        # slot of an older interface version.
        return (
            f"var result = {cs_call.removeprefix('return ')}; if(p0 != 0 && p2 != 0 && p1 >= 0) result=Runtime.Tickets.ProcessSession(new Span<byte>((void*)p0,p1),ref *(uint*)p2,result); return result;",
            "adapted_forward",
        )
    # GetAuthTicketForWebApi previously routed into the server-backed ticket
    # emulation ( removed - no server exists ); it now simply forwards to the
    # real client through the default classification path.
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
                f"if (CallbackDispatcher.IsLocal(p0)) {{ if(p1==0)return 0; var done = Runtime.Callbacks.IsCompleted(p0, out var failed); if (done) *(byte*)p1 = ToNativeBool(failed); return ToNativeBool(done); }} {cs_call};",
                "adapted_forward",
            )
        if name == "GetAPICallResult":
            return (
                f"if (CallbackDispatcher.IsLocal(p0)) {{ if (p2 < 0 || p1 == 0 || p4 == 0) return 0; var done = Runtime.Callbacks.TryGet(p0, p3, new Span<byte>((void*)p1, p2), out var failed); if (done) *(byte*)p4 = ToNativeBool(failed); return ToNativeBool(done); }} {cs_call};",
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
            # one; they must never share a scratch channel ( R3-N-04 ).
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
        parse(m)[2] or rva in {"0x59330", "0x59360", "0x59460", "0x573a0"}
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
            name += {32: "Float", 33: "Int64", 34: "Bool", 35: "String"}[method["slot"]]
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
        "// Generated ABI adapters. Edit tools/generate.py instead of this file.",
        *(f"using {namespace};" for namespace in imports),
        "namespace SteamShim;",
        "public static unsafe partial class Native {",
    ]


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


def main():
    groups = {}
    coverage = []
    for method in METHODS:
        groups.setdefault(method["interface"], []).append(method)
    for interface, methods in groups.items():
        lines = source_header(
            imports=("System.Runtime.CompilerServices", "System.Runtime.InteropServices")
        )
        for method in methods:
            returns, arguments, hidden = parse(method)
            names = argument_names(method)
            parameters = ", ".join(["nint self"] + [f"{t} {n}" for t, n in zip(arguments, names)])
            forwarding_arguments = ", ".join(f"p{i}" for i in range(len(arguments)))
            comma = ", " if arguments else ""
            function_types = ", ".join(["nint"] + arguments + [returns])
            forward = f"((delegate* unmanaged[Cdecl]<{function_types}>)GetOriginalMethod(self, {method['slot']}))(GetOriginalInterface(self){comma}{forwarding_arguments})"
            forward = ("return " if returns != "void" else "") + forward
            body, status = rule(method, forward)
            # A generated body that calls GetOriginalMethod(self, catalogSlot)
            # is position-bound to the catalog layout. Never let it be
            # remounted at a different verified slot of another version: that
            # would call an unrelated original method.
            if (
                status in {"recovered_local", "recovered_constant"}
                and "GetOriginalMethod(" in body
            ):
                status = "adapted_forward"
            if returns == "void" and body == "return 0;":
                body = "return;"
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
                    "abi_minimum_version": ABI_MINIMUM_VERSIONS.get((interface, method["slot"])),
                }
            )
        lines += [
            f"private static readonly nint Table_{interface} = Create_{interface}();",
            f"private static nint Create_{interface}() {{ var table = (nint*)NativeMemory.Alloc((nuint)({len(methods)} * sizeof(nint)));",
        ]
        for method in methods:
            returns, arguments, _ = parse(method)
            types = ", ".join(["nint"] + arguments + [returns])
            lines.append(
                f"table[{method['slot']}] = (nint)(delegate* unmanaged[Cdecl]<{types}>)&{method_name(method)};"
            )
        lines += ["return (nint)table; }", "}"]
        write_vtable_source(NATIVE_SOURCE / "Generated" / f"{interface}.g.cs", lines)

    for _abi_key in ABI_MINIMUM_VERSIONS:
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
    # These four entries are guaranteed to stay - they are the proven paths.
    routing.append('"SteamFriends017" => 0,')
    routing.append('"SteamClient017" => 0,')
    routing.append('"SteamClient020" => 0,')
    routing.append('"SteamClient021" => 0,')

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
    # Registry coverage comes from the JSONs of tools/generate_flat_registry.py;
    # without the JSONs every such method counts as uncovered -> the family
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
    # generated intercept registry from tools/generate_flat_registry.py.
    for alias_version, alias_interface in {
        "SteamFriends017": "ISteamFriends018",
    }.items():
        index.append(f'"{alias_version}" => "{alias_interface}",')
    index += ["_ => null };"]

    family_catalog = {}
    for interface, methods in groups.items():
        family_catalog.setdefault(re.sub(r"\d+$", "", methods[0]["version_string"]), interface)
    index += [
        "internal static readonly (string Family, string Interface)[] InterfaceFamilyCatalog =",
        "[",
    ]
    for family, interface in family_catalog.items():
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
        "    foreach (var candidate in InterfaceFamilyCatalog)",
        "    {",
        "        if (candidate.Family.StartsWith(family, StringComparison.Ordinal))",
        "        {",
        "            return candidate.Interface;",
        "        }",
        "    }",
        "",
        "    return null;",
        "}",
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
    # recovered_local stubs never call the original, so their semantics are
    # independent of the catalog position - the overlay may mount them at the
    # registry-verified slot of the REQUESTED version even when the layout
    # diverges from the catalog ( e.g. SteamUtils010 vs 011 GetAppID ).
    # adapted_forward stubs call the original at the catalog slot and stay
    # position-locked.
    index += [
        "internal static string? GetEmulatedSlotClass(string interfaceName, int slot) => (interfaceName, slot) switch {",
    ]
    for entry in coverage:
        if entry["implementation"] not in {"recovered_constant", "recovered_local", "adapted_forward"}:
            continue
        index.append(f'("{entry["interface"]}", {entry["slot"]}) => "{entry["implementation"]}",')
    index += ["_ => null };"]
    # ABI gate ( R3-N-03 ): a catalog adapter whose argument list/calling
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
    counts = {
        s: sum((c["implementation"] == s for c in coverage))
        for s in sorted({c["implementation"] for c in coverage})
    }
    print(json.dumps(counts, indent=2))


if __name__ == "__main__":
    main()
