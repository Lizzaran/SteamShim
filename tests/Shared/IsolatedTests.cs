using Microsoft.VisualStudio.TestTools.UnitTesting;

public abstract class IsolatedTests : IDisposable
{
    protected readonly DirectoryInfo root = Directory.CreateTempSubdirectory("SteamShim.Tests-");
    private int checks;

    public void Dispose() => root.Delete(recursive: true);

    public static async Task<int> RunAsync<T>()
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
        var failures = 0;
        foreach (var test in cases)
        {
            try
            {
                using var suite = new T();
                if (test.ReturnType == typeof(void))
                    test.CreateDelegate<Action>(suite)();
                else
                    await test.CreateDelegate<Func<Task>>(suite)();
                total += suite.checks;
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL: {typeof(T).Name}.{test.Name}{Environment.NewLine}{error}");
            }
        }

        if (failures != 0)
        {
            Console.Error.WriteLine($"FAIL: {failures} of {cases.Length} {typeof(T).Name} cases");
            return 1;
        }

        Console.WriteLine($"PASS: {total} assertions in {cases.Length} {typeof(T).Name} cases");
        return 0;
    }

    // Both synchronous writers must be ready before either can attempt the change.
    // Dedicated workers keep a busy thread pool from starving a blocked participant.
    protected async Task<bool> FirstWriterWonAsync(Action first, Action second)
    {
        using var start = new Barrier(2);
        IOException? Attempt(Action write)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Concurrent writers did not start.");
            try
            {
                write();
                return null;
            }
            catch (IOException conflict)
            {
                return conflict;
            }
        }

        Task<IOException?> Start(Action write) =>
            Task.Factory.StartNew(
                () => Attempt(write),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );

        var errors = await Task.WhenAll(Start(first), Start(second));
        Check(
            (errors[0] == null) != (errors[1] == null),
            $"Expected exactly one successful write. First: {errors[0]?.Message ?? "saved"}. Second: {errors[1]?.Message ?? "saved"}."
        );
        return errors[0] == null;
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
