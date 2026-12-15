namespace SteamShim;

public static unsafe partial class Native
{
    // Masks apply to the high 32 bits of the packed Steam identifier.
    // Keep the API identity and RequestUserStats acceptance rules separate.
    private static class SteamIdLayout
    {
        public const int UniverseShift = 24;
        public const uint MinimumUniverse = 1;
        public const uint MaximumUniverse = 4;
        public const uint AccountTypeMask = 0x00F00000;
        public const uint InstanceMask = 0x000FFFFF;
        public const uint IndividualAccountType = 0x00100000;
        public const uint GameServerAccountType = 0x00300000;
        public const uint ClanAccountType = 0x00700000;
        public const uint ConsoleUserAccountType = 0x00900000;
        public const uint AccountTypeLimit = 0x00B00000;
    }
}
