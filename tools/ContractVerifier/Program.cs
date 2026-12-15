using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: ContractVerifier <core.dll> <native-managed.dll> <contracts-directory>");
    return 2;
}

var contractsDirectory = Path.GetFullPath(args[2]);
var capture = Environment.GetEnvironmentVariable("STEAMSHIM_CAPTURE_CONTRACTS") == "1";
var changes = new List<FileChange>();
try
{
    CheckAssembly(args[0], "core", contractsDirectory, capture);
    CheckAssembly(args[1], "native", contractsDirectory, capture);
    if (capture)
    {
        FileChange.Commit(changes);
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

return 0;
void CheckAssembly(string assemblyPath, string contractName, string contractsDirectory, bool capture)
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
        CheckContract(contractPath, contract, capture);
        if (!capture && contractName == "native")
        {
            VerifyLayouts(assembly);
        }

        if (!capture)
        {
            Console.WriteLine($"PASS: {contractName} public API ({contract.Count} types)");
        }
    }
    finally
    {
        context.Unload();
    }
}

void CheckContract(string path, SortedDictionary<string, object> contract, bool capture)
{
    var json = JsonSerializer.Serialize(contract, new JsonSerializerOptions { WriteIndented = true });
    if (capture)
    {
        changes.Add(
            new FileChange(
                path,
                File.Exists(path) ? File.ReadAllBytes(path) : null,
                System.Text.Encoding.UTF8.GetBytes(json + "\n")
            )
        );
        return;
    }

    var expected = JsonNode.Parse(File.ReadAllText(path));
    if (!JsonNode.DeepEquals(expected, JsonNode.Parse(json)))
    {
        throw new InvalidOperationException($"Public API differs from {path}");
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
