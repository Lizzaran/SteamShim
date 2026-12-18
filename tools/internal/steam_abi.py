"""Shared Steamworks signature and ABI model.

This module is deliberately free of generation and handler decisions. It is
used by both the generator ( which only needs the catalog signatures ) and the
evidence tools ( SDK header history and catalog import ). Keeping the parser
here makes the dependency direction one-way:

    steam_abi  <- evidence tools
    steam_abi  <- steam_sdk <- evidence tools
    steam_abi  <- generator

No evidence tool imports the generator.
"""

import re

TOLERANT_ARGUMENTS = 12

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

U32 = {
    "uint32",
    "AppId_t",
    "DepotId_t",
    "AccountID_t",
    "RTime32",
    "HAuthTicket",
}


def annotations(text):
    while match := re.search(r"STEAM_[A-Z_]+\s*\(", text):
        end, depth = (match.end(), 1)
        while depth:
            if text[end] == "(":
                depth += 1
            if text[end] == ")":
                depth -= 1
            end += 1
        text = text[: match.start()] + text[end:]
    return text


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
    """Return (return type, C# argument types, hidden CSteamID/CGameID return)."""
    signature = annotations(method["signature"])
    match = re.fullmatch(
        r"(.+?)\b" + re.escape(method["method"]) + r"\((.*)\)", signature.strip()
    )
    if not match:
        raise ValueError(signature)
    result, arguments = match.groups()
    args = []
    for argument in arguments.split(",") if arguments.strip() else []:
        argument = argument.split("=")[0].strip()
        if "(*)" in argument.replace(" ", ""):
            args.append("nint")
            continue
        argument = re.sub(r"\b[A-Za-z_]\w*\s*$", "", argument).strip()
        args.append(csharp_type(argument))
    if result.strip() in {"CSteamID", "CGameID"}:
        args.insert(0, "nint")
        return ("nint", args, True)
    return (csharp_type(result), args, False)


def abi_profile(signature, name):
    """Return the ABI profile stored in history/import metadata, or an error."""
    try:
        returns, arguments, hidden = parse({"signature": signature, "method": name})
    except ValueError as error:
        return None, str(error)
    return {
        "returns": returns,
        "arguments": arguments,
        "hiddenReturn": hidden,
    }, None


def abi_flags(returns, arguments):
    """Return conservative flags used by evidence and generation.

    ``abiStable`` is about so-far-known older versions: pointers and floats
    cannot prove older ABI compatibility from headers alone, so those stay
    gated. Newer-version policy is a separate runtime decision.
    """
    scalar = returns not in {"float", "double"} and all(
        argument not in {"nint", "float", "double"} for argument in arguments
    )
    tolerant = (
        returns not in {"float", "double"}
        and not any(argument in {"float", "double"} for argument in arguments)
        and len(arguments) <= TOLERANT_ARGUMENTS
    )
    return scalar, tolerant


def _parameter_types(signature, name):
    """Extract C++ parameter types without names/defaults for handler matching."""
    text = annotations(signature).strip()
    match = re.fullmatch(r"(.+?)\b" + re.escape(name) + r"\((.*)\)", text)
    if not match:
        raise ValueError(signature)
    result, arguments = match.groups()
    parameters = []
    for argument in arguments.split(",") if arguments.strip() else []:
        argument = argument.split("=")[0].strip()
        if not argument:
            continue
        if "(*)" in argument.replace(" ", ""):
            parameters.append("fnptr")
            continue
        argument = re.sub(r"\b[A-Za-z_]\w*\s*$", "", argument).strip()
        parameters.append(re.sub(r"\s+", "", argument.replace("const ", "")))
    return re.sub(r"\s+", "", result.replace("const ", "")), tuple(parameters)


def signature_identity(signature, name):
    """Version-independent identity of a SDK method declaration.

    Handler reuse in an imported interface version must not be decided by a
    name alone ( overloads such as GetStat( int32* ) / GetStat( float* ) differ
    only in their pointee type, which the C# ABI collapses to nint ). Comparing
    the normalized C++ return and parameter types keeps those handlers apart.
    """
    return (name, *_parameter_types(signature, name))


def signature_types(signature, name):
    """Return the normalized C++ return and parameter types of a method."""
    return _parameter_types(signature, name)


def member_identity(method):
    return signature_identity(method["signature"], method["method"])
