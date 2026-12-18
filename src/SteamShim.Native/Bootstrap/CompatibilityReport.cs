using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SteamShim;

public static unsafe partial class Native
{
    // Opt-in machine-readable compatibility report. The directory is read
    // from SHIM_COMPAT_REPORT_DIR; every process writes its own JSON file at
    // <directory>/steamshim-compat-<pid>.json. Without the variable the hooks
    // return before taking a lock or allocating anything.
    private const string CompatibilityReportDirectoryVariable = "SHIM_COMPAT_REPORT_DIR";
    private const string CompatibilityReportSchema = "steamshim.compatibility/1";

    private static readonly object CompatibilityReportGate = new();
    private static readonly Dictionary<string, CompatibilityInterfaceSnapshot> CompatibilityInterfaces = new(
        StringComparer.Ordinal
    );
    private static CompatibilityLiveRegistrySnapshot CompatibilityLiveRegistry = new();

    internal static void ResetCompatibilityReportForTests()
    {
        lock (CompatibilityReportGate)
        {
            CompatibilityInterfaces.Clear();
            CompatibilityLiveRegistry = new();
        }
    }

    /// <summary>
    /// Derive the live-registry family name from an interface version string
    /// ( "SteamUser024" -> "ISteamUser" ). This also gives unknown families a
    /// usable report identity before a catalog candidate exists.
    /// </summary>
    internal static string? CompatibilityFamilyFromVersion(string version)
    {
        var digitStart = version.Length;
        while (digitStart > 0 && char.IsAsciiDigit(version[digitStart - 1]))
        {
            digitStart--;
        }

        if (digitStart == 0 || digitStart == version.Length)
        {
            return null;
        }

        var prefix = version[..digitStart];
        if (prefix.StartsWith("ISteam", StringComparison.Ordinal))
        {
            return prefix;
        }

        if (prefix.StartsWith("Steam", StringComparison.Ordinal))
        {
            return "I" + prefix;
        }

        return null;
    }

    private static string? CompatibilityReportDirectory()
    {
        var directory = Environment.GetEnvironmentVariable(CompatibilityReportDirectoryVariable);
        return string.IsNullOrWhiteSpace(directory) ? null : directory;
    }

    internal static CompatibilityInterfaceBuilder? BeginCompatibilityInterface(
        string version,
        string? catalogInterface,
        int? requestedVersion,
        int? catalogVersion,
        bool versionMatchesCatalog,
        bool newerThanCatalog
    )
    {
        if (CompatibilityReportDirectory() is null)
        {
            return null;
        }

        return new CompatibilityInterfaceBuilder(
            version,
            catalogInterface,
            requestedVersion,
            catalogVersion,
            versionMatchesCatalog,
            newerThanCatalog
        );
    }

    internal static void RecordLiveRegistryNoModule(string discovery)
    {
        if (CompatibilityReportDirectory() is null)
        {
            return;
        }

        UpdateCompatibilityLiveRegistry(
            new CompatibilityLiveRegistrySnapshot { Status = "no_module", Discovery = discovery }
        );
    }

    internal static void RecordLiveRegistryNoThunks(nint module, string discovery)
    {
        if (CompatibilityReportDirectory() is null)
        {
            return;
        }

        UpdateCompatibilityLiveRegistry(
            new CompatibilityLiveRegistrySnapshot
            {
                Status = "no_thunks",
                ModulePath = CompatibilityReportModulePath(module),
                Discovery = discovery,
            }
        );
    }

    internal static void RecordLiveRegistryError(nint module, string discovery, string error)
    {
        if (CompatibilityReportDirectory() is null)
        {
            return;
        }

        UpdateCompatibilityLiveRegistry(
            new CompatibilityLiveRegistrySnapshot
            {
                Status = "error",
                ModulePath = CompatibilityReportModulePath(module),
                Discovery = discovery,
                Error = error,
            }
        );
    }

    internal static void RecordLiveRegistryReady(
        nint module,
        string discovery,
        int families,
        int slots,
        Dictionary<string, string> pins
    )
    {
        if (CompatibilityReportDirectory() is null)
        {
            return;
        }

        var snapshot = new CompatibilityLiveRegistrySnapshot
        {
            Status = "ready",
            ModulePath = CompatibilityReportModulePath(module),
            Discovery = discovery,
            Families = families,
            Slots = slots,
            Pins = pins.Count,
        };
        foreach (var pair in pins)
        {
            snapshot.PinnedVersions[pair.Key] = pair.Value;
        }

        UpdateCompatibilityLiveRegistry(snapshot);
    }

    internal static void RecordUnknownFamilyPassThrough(string version)
    {
        if (CompatibilityReportDirectory() is null)
        {
            return;
        }

        var report = new CompatibilityInterfaceBuilder(version, null, null, null, false, false);
        report.BlockAdapters("dynamic_table_unavailable");
        report.Complete(0, 0, 0, DynamicTableSlots);
    }

    private static void UpdateCompatibilityLiveRegistry(CompatibilityLiveRegistrySnapshot snapshot)
    {
        lock (CompatibilityReportGate)
        {
            var current = CompatibilityLiveRegistry;
            if (
                current.Status == snapshot.Status
                && current.ModulePath == snapshot.ModulePath
                && current.Discovery == snapshot.Discovery
                && current.Error == snapshot.Error
                && current.Families == snapshot.Families
                && current.Slots == snapshot.Slots
                && current.Pins == snapshot.Pins
            )
            {
                return;
            }

            CompatibilityLiveRegistry = snapshot;
            WriteCompatibilityReportLocked();
        }
    }

    private static string? CompatibilityReportModulePath(nint module)
    {
        if (module == 0)
        {
            return null;
        }

        var buffer = new StringBuilder(1024);
        var length = (int)GetModuleFileNameW(module, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : null;
    }

    private static void WriteCompatibilityReportLocked()
    {
        var directory = CompatibilityReportDirectory();
        if (directory is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"steamshim-compat-{Environment.ProcessId}.json");
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CompatibilityReportSchema);
                writer.WriteNumber("processId", Environment.ProcessId);
                writer.WriteString(
                    "generatedAtUtc",
                    DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                );
                writer.WritePropertyName("liveRegistry");
                WriteCompatibilityLiveRegistry(writer);
                writer.WritePropertyName("interfaces");
                writer.WriteStartArray();
                foreach (
                    var snapshot in CompatibilityInterfaces.Values.OrderBy(
                        static item => item.Version,
                        StringComparer.Ordinal
                    )
                )
                {
                    WriteCompatibilityInterface(writer, snapshot);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, stream.ToArray());
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error)
        {
            DebugLog($"Compatibility report write failed: {error.Message}");
        }
    }

    private static void WriteCompatibilityLiveRegistry(Utf8JsonWriter writer)
    {
        var snapshot = CompatibilityLiveRegistry;
        writer.WriteStartObject();
        writer.WriteString("status", snapshot.Status);
        WriteNullableString(writer, "modulePath", snapshot.ModulePath);
        WriteNullableString(writer, "discovery", snapshot.Discovery);
        writer.WriteNumber("families", snapshot.Families);
        writer.WriteNumber("slots", snapshot.Slots);
        writer.WriteNumber("pins", snapshot.Pins);
        writer.WritePropertyName("pinnedVersions");
        writer.WriteStartObject();
        foreach (var pair in snapshot.PinnedVersions.OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            writer.WriteString(pair.Key, pair.Value);
        }
        writer.WriteEndObject();
        WriteNullableString(writer, "error", snapshot.Error);
        writer.WriteEndObject();
    }

    private static void WriteCompatibilityInterface(
        Utf8JsonWriter writer,
        CompatibilityInterfaceSnapshot snapshot
    )
    {
        writer.WriteStartObject();
        writer.WriteString("version", snapshot.Version);
        WriteNullableString(writer, "catalogInterface", snapshot.CatalogInterface);
        WriteNullableString(writer, "family", snapshot.Family);
        WriteNullableNumber(writer, "requestedVersion", snapshot.RequestedVersion);
        WriteNullableNumber(writer, "catalogVersion", snapshot.CatalogVersion);
        writer.WriteString("mode", snapshot.Mode);
        WriteNullableString(writer, "livePin", snapshot.LivePin);
        WriteNullableString(writer, "usablePin", snapshot.UsablePin);
        writer.WriteBoolean("useLiveSlots", snapshot.UseLiveSlots);
        writer.WriteBoolean("pinMatchesRequested", snapshot.PinMatchesRequested);
        writer.WriteBoolean("adaptersAllowed", snapshot.AdaptersAllowed);
        WriteNullableString(writer, "adapterBlockReason", snapshot.AdapterBlockReason);
        writer.WriteBoolean("versionMatchesCatalog", snapshot.VersionMatchesCatalog);
        writer.WriteBoolean("newerThanCatalog", snapshot.NewerThanCatalog);
        WriteNullableNumber(writer, "abiEvidenceUpperBound", snapshot.AbiEvidenceUpperBound);
        writer.WriteBoolean("liveCrossVersion", snapshot.LiveCrossVersion);
        writer.WriteNumber("liveMethodCount", snapshot.LiveMethodCount);
        writer.WritePropertyName("unrecognizedLiveMethods");
        writer.WriteStartArray();
        foreach (var method in snapshot.UnrecognizedLiveMethods)
        {
            writer.WriteStringValue(method);
        }
        writer.WriteEndArray();
        writer.WritePropertyName("counts");
        writer.WriteStartObject();
        writer.WriteNumber("intercepts", snapshot.InterceptCount);
        writer.WriteNumber("pointerAnchored", snapshot.PointerAnchoredCount);
        writer.WriteNumber("skipped", snapshot.SkippedCount);
        writer.WriteNumber("passThrough", snapshot.PassThroughCount);
        writer.WriteEndObject();
        writer.WritePropertyName("slots");
        writer.WriteStartArray();
        foreach (var slot in snapshot.Slots.OrderBy(static item => item.Slot))
        {
            WriteCompatibilitySlot(writer, slot);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteCompatibilitySlot(Utf8JsonWriter writer, CompatibilitySlotSnapshot slot)
    {
        writer.WriteStartObject();
        writer.WriteNumber("slot", slot.Slot);
        WriteNullableNumber(writer, "destinationSlot", slot.DestinationSlot);
        WriteNullableString(writer, "method", slot.Method);
        WriteNullableString(writer, "class", slot.SlotClass);
        writer.WriteString("outcome", slot.Outcome);
        WriteNullableString(writer, "reason", slot.Reason);
        writer.WriteBoolean("tolerant", slot.Tolerant);
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is int number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    internal sealed class CompatibilityInterfaceBuilder
    {
        private readonly CompatibilityInterfaceSnapshot snapshot;
        private bool completed;

        internal CompatibilityInterfaceBuilder(
            string version,
            string? catalogInterface,
            int? requestedVersion,
            int? catalogVersion,
            bool versionMatchesCatalog,
            bool newerThanCatalog
        )
        {
            snapshot = new CompatibilityInterfaceSnapshot
            {
                Version = version,
                CatalogInterface = catalogInterface,
                Family = CompatibilityFamilyFromVersion(version),
                RequestedVersion = requestedVersion,
                CatalogVersion = catalogVersion,
                VersionMatchesCatalog = versionMatchesCatalog,
                NewerThanCatalog = newerThanCatalog,
                Mode = catalogInterface == null ? "unknown-family" : "dynamic",
                AdapterBlockReason = catalogInterface == null ? "unknown_family" : null,
            };
        }

        internal void SetRegistry(
            string family,
            string? livePin,
            string? usablePin,
            bool useLiveSlots,
            bool liveCrossVersion,
            bool pinMatchesRequested
        )
        {
            snapshot.Family = family;
            snapshot.LivePin = livePin;
            snapshot.UsablePin = usablePin;
            snapshot.UseLiveSlots = useLiveSlots;
            snapshot.LiveCrossVersion = liveCrossVersion;
            snapshot.PinMatchesRequested = pinMatchesRequested;
        }

        internal void AllowAdapters() => snapshot.AdaptersAllowed = true;

        internal void SetEvidenceUpperBound(int? upperBound) => snapshot.AbiEvidenceUpperBound = upperBound;

        internal void BlockAdapters(string reason)
        {
            snapshot.AdaptersAllowed = false;
            snapshot.AdapterBlockReason = reason;
        }

        internal void RecordSlot(
            int slot,
            int? destinationSlot,
            string? method,
            string? slotClass,
            string outcome,
            string? reason,
            bool tolerant
        )
        {
            snapshot.Slots.Add(
                new CompatibilitySlotSnapshot
                {
                    Slot = slot,
                    DestinationSlot = destinationSlot,
                    Method = method,
                    SlotClass = slotClass,
                    Outcome = outcome,
                    Reason = reason,
                    Tolerant = tolerant,
                }
            );
        }

        internal void Complete(int intercepts, int anchored, int skipped, int totalSlots)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            snapshot.InterceptCount = intercepts;
            snapshot.PointerAnchoredCount = anchored;
            snapshot.SkippedCount = skipped;
            snapshot.PassThroughCount = totalSlots - intercepts - skipped;
            if (snapshot.Family is { } family)
            {
                var liveMethods = GetLiveMethodNames(family);
                snapshot.LiveMethodCount = liveMethods.Length;
                foreach (var method in liveMethods)
                {
                    if (!IsCatalogMethod(family, method))
                    {
                        snapshot.UnrecognizedLiveMethods.Add(method);
                    }
                }
            }

            lock (CompatibilityReportGate)
            {
                if (CompatibilityReportDirectory() is null)
                {
                    return;
                }

                CompatibilityInterfaces[snapshot.Version] = snapshot;
                WriteCompatibilityReportLocked();
            }
        }
    }

    private sealed class CompatibilityLiveRegistrySnapshot
    {
        public string Status { get; set; } = "not_scanned";
        public string? ModulePath { get; set; }
        public string? Discovery { get; set; }
        public int Families { get; set; }
        public int Slots { get; set; }
        public int Pins { get; set; }
        public string? Error { get; set; }
        public SortedDictionary<string, string> PinnedVersions { get; } = new(StringComparer.Ordinal);
    }

    private sealed class CompatibilityInterfaceSnapshot
    {
        public string Version { get; set; } = string.Empty;
        public string? CatalogInterface { get; set; }
        public string? Family { get; set; }
        public int? RequestedVersion { get; set; }
        public int? CatalogVersion { get; set; }
        public string Mode { get; set; } = "dynamic";
        public string? LivePin { get; set; }
        public string? UsablePin { get; set; }
        public bool UseLiveSlots { get; set; }
        public bool PinMatchesRequested { get; set; }
        public bool AdaptersAllowed { get; set; }
        public string? AdapterBlockReason { get; set; }
        public bool VersionMatchesCatalog { get; set; }
        public bool NewerThanCatalog { get; set; }
        public int? AbiEvidenceUpperBound { get; set; }
        public bool LiveCrossVersion { get; set; }
        public int LiveMethodCount { get; set; }
        public List<string> UnrecognizedLiveMethods { get; } = [];
        public int InterceptCount { get; set; }
        public int PointerAnchoredCount { get; set; }
        public int SkippedCount { get; set; }
        public int PassThroughCount { get; set; }
        public List<CompatibilitySlotSnapshot> Slots { get; } = [];
    }

    private sealed class CompatibilitySlotSnapshot
    {
        public int Slot { get; set; }
        public int? DestinationSlot { get; set; }
        public string? Method { get; set; }
        public string? SlotClass { get; set; }
        public string Outcome { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public bool Tolerant { get; set; }
    }
}
