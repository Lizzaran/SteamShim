namespace SteamShim;

/// <summary>Steam callback identifiers; numeric values are protocol constants.</summary>
internal static class SteamCallbackIds
{
    public const int ApiCallCompleted = 703;
    public const int UserStatsReceived = 1101;
    public const int UserStatsStored = 1102;
    public const int UserAchievementStored = 1103;
    public const int LeaderboardFound = 1104;
    public const int LeaderboardScoresDownloaded = 1105;
    public const int LeaderboardScoreUploaded = 1106;
    public const int LeaderboardUgcSet = 1111;
    public const int GlobalStatsReceived = 1112;
    public const int RemoteStorageFileShared = 1307;
    public const int RemoteStorageFileWriteCompleted = 1331;
    public const int RemoteStorageFileReadCompleted = 1332;
    public const int UgcQueryCompleted = 3401;
    public const int UgcDetailsReceived = 3402;
    public const int InventoryResultReady = 4604;
    public const int InventoryDefinitionsUpdated = 4606;
    public const int EligiblePromoItemsReceived = 4703;
    public const int InventoryPricesReceived = 4705;
    public const int TicketForWebApiResponse = 168;
}
