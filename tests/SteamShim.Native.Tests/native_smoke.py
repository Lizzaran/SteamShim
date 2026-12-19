"""Exercise only the freshly built C# NativeAOT DLL and a local mock Steamclient.
Creates/removes one unique HKCU test key; never launches a game or contacts Steam.
"""

import argparse
import ctypes as c
import json
import uuid
import winreg
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("dll", type=Path)
parser.add_argument("--hide-module", action="store_true")
parser.add_argument("--result", type=Path)
args = parser.parse_args()
folder = args.dll.resolve().parent
app = 5472080
kernel = c.WinDLL("kernel32", use_last_error=True)


class MemoryBasicInformation(c.Structure):
    _fields_ = [
        ("BaseAddress", c.c_void_p),
        ("AllocationBase", c.c_void_p),
        ("AllocationProtect", c.c_uint32),
        ("RegionSize", c.c_size_t),
        ("State", c.c_uint32),
        ("Protect", c.c_uint32),
        ("Type", c.c_uint32),
    ]


kernel.VirtualQuery.argtypes = [c.c_void_p, c.POINTER(MemoryBasicInformation), c.c_size_t]
kernel.VirtualQuery.restype = c.c_size_t
kernel.VirtualProtect.argtypes = [c.c_void_p, c.c_size_t, c.c_uint32, c.POINTER(c.c_uint32)]
kernel.VirtualProtect.restype = c.c_int
ini = f"[Main]\nRealAppId={app}\nFakeAppId=480\n[Misc]\nHideModule={str(args.hide_module).lower()}\n[DLC]\n5473560=Supporter Pack\n[Storage]\nSchemaCache=schema.json\nDataDirectory=data\n"
boolean_cases = {
    "One": ("1", 1),
    "True": ("true", 1),
    "MixedTrue": ("TrUe", 1),
    "Yes": ("YES", 1),
    "On": ("On", 1),
    "Zero": ("0", 0),
    "False": ("false", 0),
    "No": ("no", 0),
    "Off": ("off", 0),
    "Two": ("2", 0),
    "Almost": ("trueX", 0),
    "Empty": ("", 0),
}
ini += "[BooleanCases]\n" + "".join(f"{key}={value}\n" for key, (value, _) in boolean_cases.items())
(folder / "SteamShim.ini").write_text(ini)
(folder / "schema.json").write_text('{"game":{"availableGameStats":{"achievements":[]}}}')
library = c.CDLL(str(args.dll.resolve()))
checks = 0

# The final DLL hides the shim-contract names; the pinned ordinals are the
# calling contract ( tools/internal/finalize_pe.py, verify_pe.py, Loader, Demo ).
PINNED_ORDINALS = {
    "SteamShim": 8,
    "SteamShim_Attach": 50,
    "SteamShim_BootstrapWorker": 51,
    "SteamShim_Initialize": 52,
    "SteamShim_LastError": 53,
    "SteamShim_ResolveExport": 54,
    "SteamShim_WrapInterface": 55,
}
HIDDEN_EXPORTS = (*PINNED_ORDINALS, "DotNetRuntimeContractDescriptor")


def export_ordinal(ordinal, prototype=None):
    kernel.GetProcAddress.argtypes = [c.c_void_p, c.c_void_p]
    kernel.GetProcAddress.restype = c.c_void_p
    address = kernel.GetProcAddress(c.c_void_p(library._handle), c.c_void_p(ordinal))
    assert address, f"pinned export ordinal {ordinal} missing"
    return prototype(address) if prototype is not None else address


def check(condition, label):
    global checks
    assert condition, label
    checks += 1


def in_loader_lists(module):
    ntdll = c.WinDLL("ntdll")
    query = ntdll.NtQueryInformationProcess
    query.argtypes = [c.c_void_p, c.c_int, c.c_void_p, c.c_uint32, c.c_void_p]
    info = (c.c_void_p * 6)()
    assert query(c.c_void_p(-1), 0, info, c.sizeof(info), None) == 0
    ldr = c.c_void_p.from_address(info[1] + 0x18).value
    for offset in (0x10, 0x20, 0x30):
        head = ldr + offset
        entry = c.c_void_p.from_address(head).value
        while entry != head:
            base = entry - (offset - 0x10)
            if c.c_void_p.from_address(base + 0x30).value == module:
                return True
            entry = c.c_void_p.from_address(entry).value
    return False


fix = export_ordinal(8, c.CFUNCTYPE(c.c_void_p))()
check(fix != 0, "SteamShim API object")
fix_table = c.cast(fix, c.POINTER(c.POINTER(c.c_void_p)))[0]
check(all(fix_table[i] for i in range(15)), "15 SteamShim API methods")


def api(slot, result, *types):
    return c.CFUNCTYPE(result, c.c_void_p, *types)(fix_table[slot])


crt = c.CDLL("ucrtbase")
crt.free.argtypes = [c.c_void_p]


def returned(pointer, wide=False):
    if not pointer:
        return None
    try:
        return c.wstring_at(pointer) if wide else c.string_at(pointer).decode("utf-8")
    finally:
        crt.free(pointer)


check(
    returned(api(0, c.c_void_p, c.c_char_p)(fix, "Café".encode()), True) == "Café",
    "allocated UTF-8 to UTF-16 conversion",
)
check(
    returned(api(1, c.c_void_p, c.c_char_p, c.c_char_p)(fix, b"Main", b"RealAppId")) == str(app),
    "allocated INI value",
)
check(
    api(1, c.c_void_p, c.c_char_p, c.c_char_p)(fix, b"Main", b"missing") is None,
    "missing INI value",
)
check(
    api(2, c.c_uint8, c.c_char_p, c.c_char_p)(fix, b"Misc", b"HideModule")
    == int(args.hide_module),
    "INI boolean",
)
read_flag = api(2, c.c_uint8, c.c_char_p, c.c_char_p)
for key, (_, expected) in boolean_cases.items():
    check(read_flag(fix, b"BooleanCases", key.encode("ascii")) == expected, f"INI boolean {key}")
for section, key in [
    (b"missing", b"One"),
    (b"BooleanCases", b"missing"),
    (None, b"One"),
    (b"BooleanCases", None),
    (None, None),
]:
    check(read_flag(fix, section, key) == 0, f"INI boolean missing/null {section!r}/{key!r}")
check(Path(returned(api(14, c.c_void_p)(fix))) == folder / "data", "public data path")
get_error = export_ordinal(53, c.CFUNCTYPE(c.c_char_p))
keyname = "Software\\CodexSteamShimTests\\" + str(uuid.uuid4())
key = None
try:
    key = winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, keyname, 0, winreg.KEY_ALL_ACCESS)
    mock = str(folder / "steamclient-mock.dll")
    winreg.SetValueEx(key, "SteamClientDll64", 0, winreg.REG_SZ, mock)
    # Querying still loads only the mock DLL internally, but answers with the
    # real registry value; the later LoadLibrary of that path is redirected to
    # the shim by the LoadLibrary hooks.
    actual = winreg.QueryValueEx(key, "SteamClientDll64")[0]
    check(
        actual.lower() == mock.lower(),
        "registry value is returned unchanged: " + repr(actual) + " " + repr(get_error()),
    )
    kernel.GetEnvironmentVariableW.argtypes = [c.c_wchar_p, c.c_wchar_p, c.c_uint32]
    kernel.GetEnvironmentVariableW.restype = c.c_uint32
    env_probe = c.create_unicode_buffer(2)
    check(
        kernel.GetEnvironmentVariableW("STEAMSHIM_CLIENT_PATH", env_probe, len(env_probe)) == 0,
        "the client path channel never uses the environment",
    )
    wrong_bits_name = "SteamClientDll" if c.sizeof(c.c_void_p) == 8 else "SteamClientDll64"
    wrong_bits_value = r"C:\OtherSteam\steamclient.dll"
    winreg.SetValueEx(key, wrong_bits_name, 0, winreg.REG_SZ, wrong_bits_value)
    check(
        winreg.QueryValueEx(key, wrong_bits_name)[0].lower() == wrong_bits_value.lower(),
        "the wrong-bitness client value is returned unchanged",
    )
    winreg.DeleteValue(key, wrong_bits_name)
    try:
        winreg.QueryValueEx(key, wrong_bits_name)
        check(False, "a missing SteamClientDll value must keep its original error")
    except FileNotFoundError:
        pass

    kernel.GetModuleHandleW.argtypes = [c.c_wchar_p]
    kernel.GetModuleHandleW.restype = c.c_void_p
    loaded_client = kernel.GetModuleHandleW(Path(mock).name)
    check(
        loaded_client not in (None, 0) and loaded_client != library._handle,
        "the original client is still loaded internally (thread-static bypass)",
    )

    kernel.LoadLibraryW.argtypes = [c.c_wchar_p]
    kernel.LoadLibraryW.restype = c.c_void_p
    kernel.LoadLibraryA.argtypes = [c.c_char_p]
    kernel.LoadLibraryA.restype = c.c_void_p
    kernel.LoadLibraryExW.argtypes = [c.c_wchar_p, c.c_void_p, c.c_uint32]
    kernel.LoadLibraryExW.restype = c.c_void_p
    kernel.LoadLibraryExA.argtypes = [c.c_char_p, c.c_void_p, c.c_uint32]
    kernel.LoadLibraryExA.restype = c.c_void_p
    kernel.FreeLibrary.argtypes = [c.c_void_p]
    kernel.FreeLibrary.restype = c.c_int
    shim = library._handle
    redirected = []
    for label, loaded in [
        ("W", kernel.LoadLibraryW(mock)),
        ("A", kernel.LoadLibraryA(mock.encode("mbcs"))),
        ("ExW", kernel.LoadLibraryExW(mock, None, 0)),
        ("ExA", kernel.LoadLibraryExA(mock.encode("mbcs"), None, 0)),
        ("W-extended", kernel.LoadLibraryW("\\\\?\\" + mock)),
        ("W-case", kernel.LoadLibraryW(mock.upper())),
    ]:
        check(
            loaded == shim,
            "resolved original-client path redirects via LoadLibrary" + label,
        )
        redirected.append((label, loaded))
    for label, loaded in redirected:
        check(
            kernel.FreeLibrary(loaded) != 0,
            "each redirected handle carries its own loader reference" + label,
        )
    # The permanent pin is independent of HideModule: releasing the initial
    # load reference must leave the shim mapped in both modes, so the rest of
    # this run keeps exercising the mapped image.
    check(kernel.FreeLibrary(shim) != 0, "initial shim load reference released")
    check(
        kernel.GetProcAddress(c.c_void_p(shim), c.c_void_p(8)) != 0,
        "the permanent pin keeps the shim mapped after the initial reference is released",
    )
    check(
        kernel.LoadLibraryW(str(folder / "missing" / "steamclient64.dll")) in (None, 0),
        "a non-matching steamclient path is not redirected to the shim",
    )
    kernel.GetShortPathNameW.argtypes = [c.c_wchar_p, c.c_wchar_p, c.c_uint32]
    kernel.GetShortPathNameW.restype = c.c_uint32
    short = c.create_unicode_buffer(32768)
    if kernel.GetShortPathNameW(mock, short, len(short)) and short.value.lower() != mock.lower():
        check(
            kernel.LoadLibraryW(short.value) == shim,
            "8.3 short original-client path redirects to the shim",
        )

    advapi = c.WinDLL("advapi32")
    query_w = advapi.RegQueryValueExW
    query_w.argtypes = [
        c.c_void_p,
        c.c_wchar_p,
        c.c_void_p,
        c.c_void_p,
        c.c_void_p,
        c.POINTER(c.c_uint32),
    ]
    query_w.restype = c.c_long
    query_a = advapi.RegQueryValueExA
    query_a.argtypes = [
        c.c_void_p,
        c.c_char_p,
        c.c_void_p,
        c.c_void_p,
        c.c_void_p,
        c.POINTER(c.c_uint32),
    ]
    query_a.restype = c.c_long
    length = c.c_uint32()
    check(
        query_w(int(key), "SteamClientDll64", None, None, None, c.byref(length)) == 0,
        "wide registry size query",
    )
    wide_buffer = c.create_unicode_buffer(max(length.value, 32768))
    length.value = len(wide_buffer)
    check(
        query_w(
            int(key),
            "SteamClientDll64",
            None,
            None,
            wide_buffer,
            c.byref(length),
        )
        == 0
        and wide_buffer.value.lower() == mock.lower(),
        "wide registry path is returned unchanged",
    )
    check(
        query_a(int(key), b"SteamClientDll64", None, None, None, c.byref(length)) == 0,
        "ANSI registry size query",
    )
    buffer = c.create_string_buffer(max(length.value, 32768))
    length.value = len(buffer)
    check(
        query_a(int(key), b"SteamClientDll64", None, None, buffer, c.byref(length)) == 0
        and buffer.value.decode("mbcs").lower() == mock.lower(),
        "ANSI registry path is returned unchanged",
    )
    length.value = 1
    check(
        query_a(int(key), b"SteamClientDll64", None, None, buffer, c.byref(length)) == 234,
        "small registry buffer",
    )

    reg_get_w = advapi.RegGetValueW
    reg_get_w.argtypes = [
        c.c_void_p,
        c.c_wchar_p,
        c.c_wchar_p,
        c.c_uint32,
        c.POINTER(c.c_uint32),
        c.c_void_p,
        c.POINTER(c.c_uint32),
    ]
    reg_get_w.restype = c.c_long
    reg_get_a = advapi.RegGetValueA
    reg_get_a.argtypes = [
        c.c_void_p,
        c.c_char_p,
        c.c_char_p,
        c.c_uint32,
        c.POINTER(c.c_uint32),
        c.c_void_p,
        c.POINTER(c.c_uint32),
    ]
    reg_get_a.restype = c.c_long
    # RegGetValue requires RRF_RT_REG_SZ ( 0x2 ) and a real data buffer.
    wide_value = c.create_unicode_buffer(32768)
    length.value = len(wide_value) * c.sizeof(c.c_wchar)
    check(
        reg_get_w(
            int(key), None, "SteamClientDll64", 2, None, wide_value, c.byref(length)
        )
        == 0
        and wide_value.value.lower() == mock.lower(),
        "RegGetValueW returns the real path unchanged",
    )
    ansi_value = c.create_string_buffer(32768)
    length.value = len(ansi_value)
    check(
        reg_get_a(
            int(key), None, b"SteamClientDll64", 2, None, ansi_value, c.byref(length)
        )
        == 0
        and ansi_value.value.decode("mbcs").lower() == mock.lower(),
        "RegGetValueA returns the real path unchanged",
    )

    kernel.GetProcAddress.argtypes = [c.c_void_p, c.c_char_p]
    kernel.GetProcAddress.restype = c.c_void_p
    for hidden_name in HIDDEN_EXPORTS:
        check(
            not kernel.GetProcAddress(c.c_void_p(library._handle), hidden_name.encode()),
            "marker export name hidden: " + hidden_name,
        )
    for name, ordinal in PINNED_ORDINALS.items():
        check(export_ordinal(ordinal) != 0, f"pinned control export {name} at ordinal {ordinal}")
    kernel.GetProcAddress.argtypes = [c.c_void_p, c.c_void_p]
    kernel.GetProcAddress.restype = c.c_void_p
    exports = json.loads(
        (Path(__file__).resolve().parents[2] / "build/metadata/original-exports.json").read_text()
    )
    for entry in exports:
        resolved = kernel.GetProcAddress(library._handle, entry["ordinal"])
        if entry["name"] in PINNED_ORDINALS:
            # SteamShim is the one original ABI export whose name is hidden.
            check(
                resolved == export_ordinal(PINNED_ORDINALS[entry["name"]]),
                "pinned ordinal " + entry["name"],
            )
        else:
            check(
                resolved == c.cast(getattr(library, entry["name"]), c.c_void_p).value,
                "name/ordinal " + entry["name"],
            )
    library.Steam_BConnected.argtypes = [c.c_int, c.c_int]
    library.Steam_BConnected.restype = c.c_uint8
    check(library.Steam_BConnected(17, 23) == 1, "legacy export forwarding")
    library.Breakpad_SteamMiniDumpInit.argtypes = [
        c.c_uint64,
        c.c_double,
        c.c_float,
        c.c_uint64,
        c.c_uint64,
        c.c_double,
    ]
    library.Breakpad_SteamMiniDumpInit.restype = c.c_uint64
    check(
        library.Breakpad_SteamMiniDumpInit(11, 1.25, 2.5, 17, 19, 3.75) == 797,
        "mixed register and stack export ABI",
    )
    library.CreateInterface.argtypes = [c.c_char_p, c.c_void_p]
    library.CreateInterface.restype = c.c_void_p
    apps = library.CreateInterface(b"STEAMAPPS_INTERFACE_VERSION009", None)
    check(bool(apps), "CreateInterface wrapper")
    vtable = c.cast(apps, c.POINTER(c.POINTER(c.c_void_p)))[0]
    subscribed = c.CFUNCTYPE(c.c_uint8, c.c_void_p)(vtable[0])
    check(subscribed(apps) == 1, "subscription override")
    forwarded = c.CFUNCTYPE(c.c_uint8, c.c_void_p)(vtable[1])
    check(forwarded(apps) == 1, "original method forwarding")
    owns = c.CFUNCTYPE(c.c_uint8, c.c_void_p, c.c_uint32)(vtable[6])
    check(owns(apps, 5473560) == 1 and owns(apps, 42) == 0, "DLC ownership")
    owner = c.CFUNCTYPE(c.c_void_p, c.c_void_p, c.c_void_p)(vtable[20])
    steamid = c.c_uint64()
    owner(apps, c.byref(steamid))
    check(steamid.value == 0x110000100001234, "MSVC hidden return buffer")
    if args.hide_module:
        # The first successful CreateInterface is the shim's client hand-off:
        # it hooks the real client's CreateInterface (MinHook with an original
        # trampoline) and retires the LoadLibrary/registry redirect hooks. A
        # later LoadLibrary must therefore return the already loaded real
        # client again (like GetModuleHandle), and a late lookup of
        # CreateInterface on that client handle must still reach the shim and
        # return a wrapped interface.
        check(
            kernel.LoadLibraryW(mock) == loaded_client,
            "HideModule: LoadLibrary returns the real client after hook retirement",
        )
        check(
            kernel.GetModuleHandleW(Path(mock).name) == loaded_client,
            "HideModule: LoadLibrary and GetModuleHandle agree on the real client after retirement",
        )
        kernel.GetProcAddress.argtypes = [c.c_void_p, c.c_char_p]
        kernel.GetProcAddress.restype = c.c_void_p
        late_create = kernel.GetProcAddress(loaded_client, b"CreateInterface")
        check(
            bool(late_create),
            "HideModule: late GetProcAddress(CreateInterface) on the real client resolves",
        )
        late_apps = None
        if late_create:
            late_apps = c.CFUNCTYPE(c.c_void_p, c.c_char_p, c.c_void_p)(late_create)(
                b"STEAMAPPS_INTERFACE_VERSION009", None
            )
        late_subscribed = False
        if late_apps:
            late_vtable = c.cast(late_apps, c.POINTER(c.POINTER(c.c_void_p)))[0]
            late_subscribed = (
                c.CFUNCTYPE(c.c_uint8, c.c_void_p)(late_vtable[0])(late_apps) == 1
            )
        check(
            late_subscribed,
            "HideModule: late GetProcAddress(CreateInterface) on the client reaches the shim and wraps",
        )
    user = library.CreateInterface(b"SteamUser023", None)
    ut = c.cast(user, c.POINTER(c.POINTER(c.c_void_p)))[0]
    c.CFUNCTYPE(c.c_void_p, c.c_void_p, c.c_void_p)(ut[2])(user, c.byref(steamid))
    check(api(3, c.c_uint64)(fix) == steamid.value, "SteamShim Steam ID")
    check(
        returned(api(4, c.c_void_p)(fix)) == str(steamid.value),
        "SteamShim Steam ID string",
    )
    library.CreateInterface(b"SteamFriends018", None)
    check(returned(api(5, c.c_void_p)(fix)) == "Local mock user", "captured persona name")
    game = c.c_uint64(12345)
    c.CFUNCTYPE(None, c.c_void_p, c.c_void_p, c.c_int, c.c_char_p)(ut[5])(
        user, c.byref(game), 7, b"hello"
    )
    # A fresh LoadLibrary of the resolved original-client path now redirects
    # to the shim. Attach to the already-loaded real mock module by handle.
    mock_lib = c.CDLL(mock, handle=int(loaded_client))
    mock_lib.MockTrackedValue.restype = c.c_uint64
    check(
        game.value == 12345 and mock_lib.MockTrackedValue() == 12345,
        "CGameID passed as independent copy",
    )
    check(
        bool(api(13, c.c_void_p, c.c_char_p, c.c_uint8)(fix, b"STEAMAPPS_INTERFACE_VERSION009", 0)),
        "generic wrapped interface",
    )
    check(
        bool(api(13, c.c_void_p, c.c_char_p, c.c_uint8)(fix, b"STEAMAPPS_INTERFACE_VERSION009", 1)),
        "generic original interface",
    )
    module_range = api(7, c.c_void_p, c.c_char_p)(fix, b"steamclient-mock.dll")
    check(bool(module_range), "module range discovery")
    ranges = c.cast(module_range, c.POINTER(c.c_void_p))
    check(ranges[0] == mock_lib._handle and ranges[1] > ranges[0], "module base and end")
    # Use owned native memory for scanning/patching, never another process.
    kernel.VirtualAlloc.argtypes = [c.c_void_p, c.c_size_t, c.c_uint32, c.c_uint32]
    kernel.VirtualAlloc.restype = c.c_void_p
    kernel.VirtualFree.argtypes = [c.c_void_p, c.c_size_t, c.c_uint32]
    memory = kernel.VirtualAlloc(None, 4096, 0x3000, 4)
    try:
        c.memmove(memory, b"ABCD1234", 8)
        limits = (c.c_size_t * 3)(memory, memory + 8, 0)
        check(
            api(8, c.c_void_p, c.c_void_p, c.c_char_p, c.c_char_p)(fix, limits, b"BC", b"xx")
            == memory + 1,
            "pattern scan",
        )
        check(
            api(15, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t, c.c_char_p)(
                fix, limits, b"BCD12", 5, b"xxxxx"
            )
            == memory + 1,
            "length-bounded pattern scan",
        )
        check(
            api(15, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t, c.c_char_p)(
                fix, limits, b"BCD12", 4, b"xxxxx"
            )
            is None,
            "bounded pattern scan rejects a short pattern buffer",
        )
        check(
            api(8, c.c_void_p, c.c_void_p, c.c_char_p, c.c_char_p)(
                fix, limits, b"BCDEFGH", b"xxxxxxx"
            )
            is None,
            "pattern scan ignores a pattern extending past the range",
        )
        gap = kernel.VirtualAlloc(None, 8192, 0x3000, 4)
        try:
            c.memmove(gap, b"ABCD1234", 8)
            c.memmove(gap + 4094, b"WXYZ", 4)
            glimits = (c.c_size_t * 3)(gap, gap + 8192, 0)
            check(
                api(15, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t, c.c_char_p)(
                    fix, glimits, b"WXYZ", 4, b"xxxx"
                )
                == gap + 4094,
                "bounded pattern scan crosses adjacent readable pages",
            )
            kernel.VirtualFree(gap + 4096, 4096, 0x4000)
            check(
                api(15, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t, c.c_char_p)(
                    fix, glimits, b"WXYZ", 4, b"xxxx"
                )
                is None
                and api(15, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t, c.c_char_p)(
                    fix, glimits, b"BCD", 3, b"xxx"
                )
                == gap + 1,
                "pattern scan skips an unmapped page gap without faulting",
            )
        finally:
            kernel.VirtualFree(gap, 0, 0x8000)
        check(
            api(9, c.c_uint8, c.c_void_p, c.c_void_p, c.c_uint8, c.c_size_t)(
                fix, limits, memory, 65, 2
            )
            == 1
            and c.string_at(memory, 2) == b"AA",
            "protected fill",
        )
        check(
            api(10, c.c_uint8, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t)(
                fix, limits, memory, b"ZZ", 2
            )
            == 1
            and c.string_at(memory, 2) == b"ZZ",
            "protected copy",
        )
        # Code pages must keep execute permission while the protected write
        # happens; after the write the original PAGE_EXECUTE_READ returns.
        executable = kernel.VirtualAlloc(None, 4096, 0x3000, 0x40)
        try:
            c.memmove(executable, b"\xB8\x2A\x00\x00\x00\xC3", 6)  # mov eax,42; ret
            previous = c.c_uint32()
            check(
                kernel.VirtualProtect(executable, 4096, 0x20, c.byref(previous)) != 0,
                "executable page narrowed to PAGE_EXECUTE_READ",
            )
            elimits = (c.c_size_t * 3)(executable, executable + 4096, 0)
            check(
                api(10, c.c_uint8, c.c_void_p, c.c_void_p, c.c_char_p, c.c_size_t)(
                    fix, elimits, executable + 1, b"\x2B", 1
                )
                == 1
                and c.CFUNCTYPE(c.c_int)(executable)() == 43,
                "protected copy on an executable page keeps it executable",
            )
            info = MemoryBasicInformation()
            check(
                kernel.VirtualQuery(executable, c.byref(info), c.sizeof(info)) != 0
                and (info.Protect & 0xFF) == 0x20,
                "executable page protection restored",
            )
        finally:
            kernel.VirtualFree(executable, 0, 0x8000)
    finally:
        kernel.VirtualFree(memory, 0, 0x8000)
        crt.free(module_range)
    target = mock_lib.MockHookTarget
    target.argtypes = [c.c_int]
    target.restype = c.c_int
    replacement = c.CFUNCTYPE(c.c_int, c.c_int)(lambda value: value + 100)
    trampoline = c.c_void_p()
    check(
        target(4) == 25
        and api(11, c.c_uint8, c.c_void_p, c.c_void_p, c.c_void_p)(
            fix,
            c.cast(target, c.c_void_p),
            c.cast(replacement, c.c_void_p),
            c.byref(trampoline),
        )
        == 1,
        "hook creation and activation",
    )
    check(
        target(4) == 104 and c.CFUNCTYPE(c.c_int, c.c_int)(trampoline.value)(4) == 25,
        "detour and original trampoline",
    )
    check(
        api(12, c.c_uint8, c.c_void_p)(fix, c.cast(target, c.c_void_p)) == 1 and target(4) == 25,
        "hook removal",
    )
    # Modern Windows also has loader indexes. GetModuleHandle is therefore
    # not a valid test - the loader lists themselves must be clean. Run the
    # same two checks in both modes: normal proves the negative control,
    # --hide-module proves the unlink.
    check(
        (not in_loader_lists(library._handle)) == args.hide_module,
        "HideModule loader-list state matches configuration",
    )
    check(
        in_loader_lists(mock_lib._handle)
        and api(6, c.c_uint8, c.c_void_p)(fix, mock_lib._handle) == 1
        and not in_loader_lists(mock_lib._handle),
        "SteamShim hide-module method",
    )
    report = {
        "native_smoke_checks": checks,
        "passed": True,
        "hide_module": args.hide_module,
        "last_error": get_error().decode(),
    }
    if args.result:
        args.result.write_text(json.dumps(report, indent=2) + "\n")
    print(json.dumps(report, indent=2))
finally:
    if key is not None:
        key.Close()
    winreg.DeleteKey(winreg.HKEY_CURRENT_USER, keyname)
