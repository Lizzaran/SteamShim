using Microsoft.VisualStudio.TestTools.UnitTesting;

public abstract class IsolatedTests : IDisposable
{
    protected readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SteamShim.Tests-");
    private int checks;

    public void Dispose() => root.Delete(recursive: true);

    public static async Task RunAsync<T>()
        where T : IsolatedTests, new()
    {
        // Use the same parameterless cases as MSTest, with a fresh directory per case.
        var cases = typeof(T)
            .GetMethods()
            .Where(m =>
                m.IsDefined(typeof(TestMethodAttribute), false)
                && !m.IsDefined(typeof(IgnoreAttribute), false)
            )
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();
        if (cases.Length == 0)
            throw new InvalidOperationException($"No tests found in {typeof(T).Name}.");

        var total = 0;
        foreach (var test in cases)
        {
            using var suite = new T();
            if (test.ReturnType == typeof(void))
                test.CreateDelegate<Action>(suite)();
            else
                await test.CreateDelegate<Func<Task>>(suite)();
            total += suite.checks;
        }
        Console.WriteLine($"PASS: {total} assertions in {cases.Length} {typeof(T).Name} cases");
    }

    protected void Check(bool ok, string description)
    {
        if (!ok)
        {
            throw new InvalidOperationException(description);
        }
        checks++;
    }

    protected void Throws<T>(Action act, string description)
        where T : Exception
    {
        try
        {
            act();
        }
        catch (T)
        {
            checks++;
            return;
        }
        throw new InvalidOperationException(description);
    }
}
