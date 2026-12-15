namespace SteamShim;

public sealed class FixRuntime
{
    public FixConfiguration Configuration { get; }
    public CallbackDispatcher Callbacks { get; } = new();
    public LocalStorage Storage { get; }
    public LocalStats Stats { get; }
    public LocalInventory Inventory { get; }
    public LocalWorkshop Workshop { get; }
    public ulong SteamId { get; set; }
    public string? PersonaName { get; set; }
    public string DataDirectory { get; }
    public LocalLeaderboards Leaderboards { get; }
    public SchemaCatalog Schema { get; }
    public TicketService Tickets { get; }

    public FixRuntime(FixConfiguration configuration, string dataDirectory)
    {
        Configuration = configuration;
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        Storage = new(Path.Combine(DataDirectory, "Saves"));
        Stats = new(Path.Combine(DataDirectory, "Stats"));
        Inventory = new(
            Path.Combine(configuration.SourceDirectory, "inventory.json"),
            Path.Combine(DataDirectory, "inventory.json")
        );
        Workshop = new(Path.Combine(configuration.SourceDirectory, "Workshop"), configuration.SourceIni);
        Leaderboards = new(Callbacks);
        Schema = new(configuration);
        Tickets = new(configuration);
    }
}
