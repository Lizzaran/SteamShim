"""Characterize the typed inventory/workshop ABI using only local test fixtures.

Use a fresh directory containing the built DLLs and steamclient-mock.dll.
This writes a test INI and data beneath that directory; never use a game folder.
"""

import argparse
import ctypes as c
import hashlib
import json
import os
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/internal"))
import generate

parser = argparse.ArgumentParser()
parser.add_argument("folder", type=Path)
parser.add_argument("output", type=Path)
parser.add_argument("--expected", type=Path)
args = parser.parse_args()
folder = args.folder.resolve()
folder.mkdir(parents=True, exist_ok=True)
kernel = c.WinDLL("kernel32")
kernel.FindResourceW.argtypes = [c.c_void_p, c.c_void_p, c.c_void_p]
kernel.FindResourceW.restype = c.c_void_p
kernel.SizeofResource.argtypes = [c.c_void_p, c.c_void_p]
kernel.SizeofResource.restype = c.c_uint
size = kernel.SizeofResource(None, kernel.FindResourceW(None, 1, 3))
app = 70


def encoded(text):
    return bytes(((b ^ 0x13) + 0x37) & 255 for b in hashlib.sha3_512(text.encode()).digest()).hex()


(folder / "SteamShim.ini").write_text(
    f"[Main]\nRealAppId={app}\nFakeAppId=480\n[Storage]\nSchemaCache=schema.json\nDataDirectory=data\n[Hashes]\n0={encoded(str(app + size + 0x5600))}\n1={encoded(str(app + 0x2065))}\n"
)
(folder / "schema.json").write_text('{"game":{"availableGameStats":{"achievements":[]}}}')
(folder / "inventory.json").write_text(
    '{"item_definition_ids":[100,200],"items_count":2,"100":{"name":"Alpha","available_properties":"name"},"200":{"name":"Beta","available_properties":"name"}}'
)
(folder / "Workshop/42").mkdir(parents=True, exist_ok=True)
(folder / "Workshop/42/content.bin").write_bytes(b"123")
dll = c.CDLL(str(folder / "SteamShim.dll"))
# The final DLL hides the shim-contract names; pinned ordinals are the ABI
# ( tools/internal/finalize_pe.py, verify_pe.py ). 8 factory, 53 LastError, 55 Wrap.
kernel.GetProcAddress.argtypes = [c.c_void_p, c.c_void_p]
kernel.GetProcAddress.restype = c.c_void_p


def ordinal_function(ordinal, *argument_types, result_type=c.c_int):
    address = kernel.GetProcAddress(c.c_void_p(dll._handle), c.c_void_p(ordinal))
    assert address, f"pinned export ordinal {ordinal} missing"
    return c.CFUNCTYPE(result_type, *argument_types)(address)


fix = ordinal_function(8, result_type=c.c_void_p)
assert fix()
mock = c.CDLL(str(folder / "steamclient-mock.dll"))
mock.CreateInterface.argtypes = [c.c_char_p, c.c_void_p]
mock.CreateInterface.restype = c.c_void_p
original = mock.CreateInterface(b"STEAMAPPS_INTERFACE_VERSION009", None)
wrap_interface = ordinal_function(55, c.c_void_p, c.c_char_p, result_type=c.c_void_p)
last_error = ordinal_function(53, result_type=c.c_char_p)
types = {
    "void": None,
    "nint": c.c_void_p,
    "int": c.c_int32,
    "uint": c.c_uint32,
    "ulong": c.c_uint64,
    "long": c.c_int64,
    "byte": c.c_uint8,
    "float": c.c_float,
}
operations = []
# The protocol snapshot pins the current audited Inventory003/UGC021 surface.
# Historical catalog versions share slot numbers with different signatures and
# must not be invoked against these instances.
for method in generate.BASE_METHODS:
    domain = (
        "Inventory"
        if method["interface"].startswith("ISteamInventory")
        else "Workshop"
        if method["interface"].startswith("ISteamUGC")
        and method["classification"] != "direct_forwarder"
        else None
    )
    if domain is None:
        continue
    returned, arguments, _ = generate.parse(method)
    operations.append(
        dict(
            domain=domain,
            slot=method["slot"],
            returnType=returned,
            types=arguments,
            names=generate.argument_names(method),
        )
    )
instances = {
    d: wrap_interface(original, v)
    for d, v in [
        ("Inventory", b"STEAMINVENTORY_INTERFACE_V003"),
        ("Workshop", b"STEAMUGC_INTERFACE_VERSION021"),
    ]
}
assert all(instances.values())
tables = {d: c.cast(p, c.POINTER(c.POINTER(c.c_void_p)))[0] for d, p in instances.items()}


def call(method, values):
    function = c.CFUNCTYPE(
        types[method["returnType"]], c.c_void_p, *[types[t] for t in method["types"]]
    )(tables[method["domain"]][method["slot"]])
    return function(instances[method["domain"]], *values)


def op(domain, slot):
    return next(m for m in operations if m["domain"] == domain and m["slot"] == slot)


primary = c.c_int()
auxiliary = c.c_int()
call(op("Inventory", 6), [c.byref(primary)])
call(op("Inventory", 6), [c.byref(auxiliary)])
serialized = c.create_string_buffer(0x3000)
serialized_size = c.c_uint(len(serialized))
call(op("Inventory", 8), [primary.value, serialized, c.byref(serialized_size)])
query = call(op("Workshop", 0), [1, 0, 0, 0, app, app, 1])
results = {}


def snapshot(method, overrides=None):
    overrides = overrides or {}
    buffers = {}
    values = []
    for kind, name in zip(method["types"], method["names"]):
        if name in overrides:
            values.append(overrides[name])
            continue
        if kind == "nint":
            buffer = c.create_string_buffer(0x3000)
            if name in {
                "outItemsArraySize",
                "outBufferSize",
                "valueBufferSizeOut",
                "itemDefIDsArraySize",
            }:
                struct.pack_into("<I", buffer, 0, 0x3000)
            elif name in {
                "propertyName",
                "key",
                "propertyValue",
                "itemToken",
                "cursor",
                "tagName",
                "language",
                "matchCloudFileName",
                "searchText",
            }:
                buffer.value = b"name"
            elif name == "instanceIDs":
                struct.pack_into("<QQ", buffer, 0, 100, 200)
            elif name == "pvecPublishedFileID":
                struct.pack_into("<QQ", buffer, 0, 42, 42)
            elif name.startswith("array"):
                struct.pack_into("<II", buffer, 0, 100, 200)
            if method["domain"] == "Inventory" and method["slot"] == 9 and name == "buffer":
                c.memmove(buffer, serialized, len(serialized))
            buffers[name] = buffer
            values.append(buffer)
        elif kind == "float":
            values.append(1.25)
        elif method["domain"] == "Inventory":
            values.append(
                auxiliary.value
                if method["slot"] == 5
                else primary.value
                if name in {"resultHandle", "handle"}
                else 100
                if name
                in {
                    "iDefinition",
                    "itemDef",
                    "dropListDefinition",
                    "nItemID",
                    "itemConsume",
                    "itemIdSource",
                    "itemIdDest",
                }
                else serialized_size.value
                if name == "unBufferSize"
                else 0
                if name in {"unItemIndex", "rESERVED_MUST_BE_FALSE"}
                else 1
            )
        else:
            values.append(
                42
                if name == "nPublishedFileID"
                else query
                if name == "handle"
                else 256
                if name.startswith(("cch", "cMax"))
                else 0
                if name in {"index", "indexTag", "previewIndex", "keyValueTagIndex"}
                else 1
            )
    returned = call(method, values)
    if method["domain"] == "Workshop" and method["slot"] == 3:
        globals()["query"] = returned
    observed = {}
    for name, buffer in buffers.items():
        data = bytearray(buffer.raw)
        if data[:4] == b"SSHM":
            data[4:8] = bytes(4)
        if name == "timeStamp":
            observed[name] = {
                "matches_directory_attributes": struct.unpack_from("<I", data)[0]
                == os.stat(folder / "Workshop/42").st_file_attributes,
                "remaining_bytes_zero": not any(data[4:]),
            }
        elif name == "folder":
            observed[name] = buffer.value.decode().replace(str(folder), "$ROOT")
        else:
            observed[name] = hashlib.sha256(data).hexdigest()
    return {
        "return": bool(returned)
        if method["domain"] == "Inventory" and method["slot"] == 3
        else returned,
        "buffers": observed,
        "error": last_error().decode(),
    }


for method in operations:
    if method["domain"] == "Workshop" and method["slot"] == 21:
        continue
    results[method["domain"] + "/" + str(method["slot"])] = snapshot(method)
results["Workshop/21"] = snapshot(op("Workshop", 21))
results["Inventory/promo-null-size"] = snapshot(
    op("Inventory", 24), {"itemDefIDsArraySize": 0}
)
# Boundary values specifically exercise the old unsigned word normalization.
for value in [0x80000000, 0xFFFFFFFF]:
    results["Inventory/count/" + str(value)] = snapshot(
        op("Inventory", 7), {"unCountInstanceIDs": value}
    )
for index, value in enumerate([-0.0, float("nan"), float("inf"), float("-inf"), 1.401298464e-45]):
    results["Inventory/float/" + str(index)] = snapshot(op("Inventory", 32), {"flValue": value})
    size = c.c_uint(0x3000)
    data = c.create_string_buffer(size.value)
    call(op("Inventory", 8), [primary.value, data, c.byref(size)])
    body = bytearray(data.raw)
    body[4:8] = bytes(4)
    results["Inventory/float-json/" + str(index)] = hashlib.sha256(body).hexdigest()

# Exercise absent queries at each consolidated ABI entry point independently.
query_check_slots = [6, 13, 15, *range(22, 35), *range(36, 43)]
for slot in query_check_slots:
    for missing in [0, 0xFFFFFFFFFFFFFFFF]:
        results[f"Workshop/missing-query/{slot}/{missing}"] = snapshot(
            op("Workshop", slot), {"handle": missing}
        )

# Both checked uint-to-int conversions must keep rejecting oversized values.
for value in [0x80000000, 0xFFFFFFFF]:
    results[f"Workshop/query-count/{value}"] = snapshot(
        op("Workshop", 3), {"unNumPublishedFileIDs": value}
    )
    results[f"Workshop/folder-capacity/{value}"] = snapshot(
        op("Workshop", 77), {"cchFolderSize": value}
    )

query = call(op("Workshop", 0), [1, 0, 0, 0, app, app, 1])
results["Workshop/null-result-buffer"] = snapshot(op("Workshop", 5), {"details": 0})

if args.expected:
    expected = json.loads(args.expected.read_text())
    differences = [key for key in expected if expected[key] != results.get(key)]
    assert set(expected) == set(results) and not differences, differences
args.output.write_text(json.dumps(results, indent=2) + "\n")
print(
    "Captured",
    len(results),
    "native protocol observations across all",
    len(operations),
    "typed operations.",
)
