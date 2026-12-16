using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

const string Usage =
    "ContractVerifier [--verify|--capture] <core.dll> <native-managed.dll> <contracts-directory>";
if (args is ["--help" or "-h"])
{
    Console.WriteLine(Usage);
    Console.WriteLine("--verify checks files without writing. --capture updates both API snapshots.");
    Console.WriteLine("Without a flag, STEAMSHIM_CAPTURE_CONTRACTS=1 selects capture for legacy callers.");
    return 0;
}

var mode = args.Length == 4 ? args[0] : null;
if (mode is "--capture" or "--verify")
{
    args = args[1..];
}

if (args.Length != 3 || args[0].StartsWith("--", StringComparison.Ordinal))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var capture =
    mode == "--capture"
    || (mode == null && Environment.GetEnvironmentVariable("STEAMSHIM_CAPTURE_CONTRACTS") == "1");
var changes = new List<FileChange>();
try
{
    var directory = Path.GetFullPath(args[2]);
    CheckAssembly(args[0], "core", directory);
    CheckAssembly(args[1], "native", directory);
    if (capture)
    {
        var written = FileChange.Commit(changes);
        Console.WriteLine($"Updated {written} of {changes.Count} API snapshots in {directory}.");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

return 0;

void CheckAssembly(string assemblyPath, string contractName, string contractsDirectory)
{
    var path = Path.GetFullPath(assemblyPath);
    var directory = Path.GetDirectoryName(path)!;
    var context = new AssemblyLoadContext("Contract-" + contractName, isCollectible: true);
    try
    {
        context.Resolving += (loader, name) =>
        {
            var dependency = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(dependency) ? loader.LoadFromAssemblyPath(dependency) : null;
        };
        var assembly = context.LoadFromAssemblyPath(path);
        var contract = PublicApi.Describe(assembly);
        var contractPath = Path.Combine(contractsDirectory, "api-" + contractName + ".json");
        var json = ApiSnapshot.Serialize(contract);
        if (capture)
        {
            changes.Add(ApiSnapshot.Prepare(contractPath, json));
            return;
        }

        ApiSnapshot.Verify(contractPath, json);
        if (contractName == "native")
        {
            VerifyLayouts(assembly);
        }

        Console.WriteLine($"PASS: {contractName} public API ({contract.Count} types)");
    }
    finally
    {
        context.Unload();
    }
}

static void VerifyLayouts(Assembly assembly)
{
    var native = assembly.GetType("SteamShim.Native", throwOnError: true)!;
    var expected = new Dictionary<string, (int Size, (string Field, int Offset)[] Fields)>
    {
        ["InterfaceWrapper"] = (24, [("Vtable", 0), ("Original", 8), ("ContextHandle", 16)]),
        ["NativeModuleRange"] = (24, [("Start", 0), ("End", 8), ("Protection", 16), ("Reserved", 20)]),
        ["NativeInventoryItem"] = (
            16,
            [("InstanceId", 0), ("DefinitionId", 8), ("Quantity", 12), ("Flags", 14)]
        ),
        ["NativeCallbackMessage"] = (
            24,
            [("User", 0), ("CallbackId", 4), ("Payload", 8), ("PayloadSize", 16), ("Reserved", 20)]
        ),
    };
    foreach (var (name, layout) in expected)
    {
        var type = native.GetNestedType(name, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(name);
        if (
            Marshal.SizeOf(type) != layout.Size
            || layout.Fields.Any(field => Marshal.OffsetOf(type, field.Field).ToInt32() != field.Offset)
        )
        {
            throw new InvalidOperationException($"Incompatible native layout: {name}");
        }
    }

    Console.WriteLine("PASS: four x64 layouts (sizes and field offsets)");
}
