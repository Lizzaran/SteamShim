using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalCoopAuthProbe(nint self, nint ticket, int length, ulong steamId) => 0x5A5A;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalFailureReasonProbe(nint self, ulong handle) => 57;

    static void TestCoopInterfacePassThrough()
    {
        using var scope = new NativeRegistryScope(new(), new());

        // These families carry traffic that must stay on the real Steam
        // client. None of them may acquire a local interface category.
        string[] passThroughVersions =
        [
            "SteamMatchMaking009",
            "SteamMatchMakingServers003",
            "SteamParties002",
            "SteamNetworking006",
            "SteamNetworkingMessages002",
            "SteamNetworkingSockets013",
            "SteamNetworkingUtils004",
        ];
        foreach (var version in passThroughVersions)
        {
            Check(Native.GetInterfaceCategory(version) == null, version + " is not locally emulated");
            const int slots = 64;
            var originalTable = AllocateTestVtable(slots);
            for (var slot = 0; slot < slots; ++slot)
            {
                *(nint*)(originalTable + slot * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
            }
            var original = AllocateTestInstance(originalTable);
            var wrapper = Native.Wrap(original, version);
            Check(wrapper != 0 && wrapper != original, version + " is dynamically wrapped for pass-through");
            var table = *(nint**)wrapper;
            for (var slot = 0; slot < slots; ++slot)
            {
                Check(
                    ((delegate* unmanaged[Cdecl]<nint, nint>)table[slot])(wrapper) == 0x5A5A,
                    version + " slot " + slot + " forwards to the original"
                );
            }
        }

        // Friends and User have local adapters, but the co-op-critical methods
        // in this list must stay direct forwards.
        const int friendsSlots = 64;
        var friendsTable = AllocateTestVtable(friendsSlots);
        *(nint*)(friendsTable + 6 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
        *(nint*)(friendsTable + 47 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
        var friends = Native.Wrap(AllocateTestInstance(friendsTable), "SteamFriends018");
        var friendsApi = *(nint**)friends;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, nint>)friendsApi[6])(friends, 1) == 0x5A5A,
            "GetFriendPersonaName remains a direct forward"
        );
        Check(
            ((delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)friendsApi[47])(
                friends,
                1,
                Utf8("+connect")
            ) == 0x5A,
            "InviteUserToGame remains a direct forward"
        );

        const int userSlots = 64;
        var userTable = AllocateTestVtable(userSlots);
        *(nint*)(userTable + 14 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
        *(nint*)(userTable + 15 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, int, ulong, int>)&OriginalCoopAuthProbe;
        var user = Native.Wrap(AllocateTestInstance(userTable), "SteamUser023");
        var userApi = *(nint**)user;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, uint>)userApi[14])(user, 0) == 0x5A5A,
            "GetAuthTicketForWebApi remains a direct forward"
        );
        byte ticket = 0;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, int, ulong, int>)userApi[15])(
                user,
                (nint)(&ticket),
                1,
                1
            ) == 0x5A5A,
            "BeginAuthSession remains a direct forward"
        );

        // Every imported Utils version that carries GetAPICallFailureReason must
        // use the local handler. A real client handle that merely looks like
        // the old local range must still reach the original.
        (string Version, int Slot)[] utilsVersions =
        [
            ("SteamUtils002", 12),
            ("SteamUtils004", 12),
            ("SteamUtils005", 12),
            ("SteamUtils006", 12),
            ("SteamUtils007", 12),
            ("SteamUtils008", 12),
            ("SteamUtils009", 12),
            ("SteamUtils010", 12),
            ("SteamUtils011", 11),
        ];
        var localCall = Native.Runtime.Callbacks.Complete(123, [1]);
        try
        {
            foreach (var (version, slot) in utilsVersions)
            {
                var utilsTable = AllocateTestVtable(64);
                *(nint*)(utilsTable + slot * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, ulong, int>)&OriginalFailureReasonProbe;
                var utilsInstance = AllocateTestInstance(utilsTable);
                var utils = Native.Wrap(utilsInstance, version);
                Check(utils != 0 && utils != utilsInstance, version + " is wrapped");
                var utilsApi = *(nint**)utils;
                Check(
                    ((delegate* unmanaged[Cdecl]<nint, ulong, int>)utilsApi[slot])(utils, localCall) == -1,
                    version + " local API call reports no API-call failure"
                );
                Check(
                    ((delegate* unmanaged[Cdecl]<nint, ulong, int>)utilsApi[slot])(
                        utils,
                        CallbackDispatcher.FirstOpaqueHandle
                    ) == 57,
                    version + " real-looking compact handle forwards to the original client"
                );
            }
        }
        finally
        {
            Native.Runtime.Callbacks.Forget(localCall);
        }
    }
}
