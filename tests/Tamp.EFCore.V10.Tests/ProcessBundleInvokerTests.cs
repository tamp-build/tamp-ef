using System.Diagnostics;
using System.Globalization;
using Xunit;
using Xunit.Abstractions;

namespace Tamp.EFCore.V10.Tests;

/// <summary>
/// The fan-out over real processes. A small program of our own (tests/BundleStandIn) plays the efbundle and says by a
/// file with its process id that it is running, so every step waits for a condition. The only clock is the hang guard.
/// </summary>
public sealed class ProcessBundleInvokerTests : IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(180);
    private static readonly string Bundle = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "BundleStandIn.exe" : "BundleStandIn");

    private readonly string _folder = Directory.CreateTempSubdirectory("tamp-ef-bundle-").FullName;
    private readonly List<Process> _started = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly ITestOutputHelper _output;

    public ProcessBundleInvokerTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        // A test that failed early has not taken a handle to everything it started. The markers name the rest.
        foreach (var marker in Directory.GetFiles(_folder, "*.pid"))
        {
            if (ReadId(marker) is { } id && Open(id) is { } p) _started.Add(p);
        }
        foreach (var p in _started)
        {
            if (!p.HasExited) p.Kill();
            p.Dispose();
        }
        Directory.Delete(_folder, recursive: true);
    }

    private MigrationTarget T(string name, string mode) => new(name, new Secret($"conn-{name}", $"{_folder};{name};{mode}"));

    /// <summary>Waits until the stand-in says it runs, and takes a handle to it.</summary>
    private async Task<Process> RunningAsync(string name)
    {
        var id = await IdAsync(name);
        var process = Open(id);
        Assert.True(process is { HasExited: false }, $"'{name}' (process {id}) should be running at this point.");
        _started.Add(process!);
        return process!;
    }

    private async Task WaitUntilGoneAsync(string name)
    {
        var id = await IdAsync(name);
        var since = Stopwatch.StartNew();
        while (true)
        {
            using var process = Open(id);
            if (process is null || process.HasExited) return;
            Assert.True(since.Elapsed < Guard, $"'{name}' (process {id}) did not end within {Guard}.");
            await Task.Delay(20);
        }
    }

    /// <summary>The process id from the stand-in's marker, once it is there.</summary>
    private async Task<int> IdAsync(string name)
    {
        var since = Stopwatch.StartNew();
        while (true)
        {
            if (ReadId(Path.Combine(_folder, name + ".pid")) is { } id) return id;
            Assert.True(since.Elapsed < Guard, $"'{name}' did not start within {Guard}.");
            await Task.Delay(20);
        }
    }

    /// <summary>Null when there is no marker yet, or when Windows refuses it for a moment, as it can with a file just moved into place.</summary>
    private static int? ReadId(string marker)
    {
        try
        {
            return int.Parse(File.ReadAllText(marker), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The stand-in with this process id, or null when it is gone, also when its id now belongs to another program.</summary>
    private static Process? Open(int id)
    {
        try
        {
            var process = Process.GetProcessById(id);
            if (process.ProcessName == "BundleStandIn") return process;
            process.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A killed descendant is gone at once, but not our child, so its exit is waited for. A survivor sleeps for ten minutes.</summary>
    private void AssertGone(Process bundle, Process? child)
    {
        Assert.True(bundle.HasExited, $"The bundle (process {bundle.Id}) is still running after the fan-out returned ({_elapsed.Elapsed}).");
        if (child is null) return;
        Assert.True(child.WaitForExit((int)Guard.TotalMilliseconds), $"The bundle's child (process {child.Id}) is still running ({_elapsed.Elapsed}).");
    }

    private void Print(IEnumerable<MigrationTargetResult> results)
    {
        foreach (var r in results)
            _output.WriteLine($"[{_elapsed.Elapsed}] {r.Target.Name}: {r.Outcome} exit={r.ExitCode} attempts={r.Attempts} reason=[{r.FailureReason}] stdout=[{r.StdOut.Trim()}] stderr=[{r.StdErr.Trim()}]");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cancelled_By_The_Caller_The_Running_Bundles_Are_Gone_And_Reported_Cancelled(int concurrency)
    {
        using var cts = new CancellationTokenSource();
        var names = Enumerable.Range(0, concurrency).Select(i => $"t{i}").ToList();
        // Which targets start first is not fixed at a concurrency above 1, so there all of them run.
        var targets = names.Select(n => T(n, "tree")).ToList();
        if (concurrency == 1) targets.Add(T("never", "sleep"));

        var run = EFCoreMigrationFanout.RunAsync(Bundle, targets, o => o.SetConcurrency(concurrency), cts.Token);
        var running = new List<(Process Bundle, Process Child)>();
        foreach (var n in names) running.Add((await RunningAsync(n), await RunningAsync($"{n}-child")));
        await cts.CancelAsync();
        var result = await run.WaitAsync(Guard);

        Print(result.PerTarget);
        foreach (var (bundle, child) in running) AssertGone(bundle, child);
        foreach (var r in result.PerTarget.Take(concurrency))
        {
            Assert.Equal(MigrationOutcome.Cancelled, r.Outcome);
            Assert.Equal(1, r.Attempts);
            Assert.Equal(-1, r.ExitCode);
            Assert.Contains($"{r.Target.Name} is applying migrations", r.StdOut);
            Assert.Contains("the caller cancelled", r.FailureReason);
        }
        Assert.Equal(concurrency, result.CancelledCount);
        Assert.False(result.AnyFailures);
        Assert.Empty(result.Failures);

        if (concurrency > 1) return;
        var never = result.PerTarget[1];
        Assert.Equal(MigrationOutcome.Skipped, never.Outcome);
        Assert.Equal(0, never.Attempts);
        Assert.False(File.Exists(Path.Combine(_folder, "never.pid")));
    }

    [Fact]
    public async Task When_A_Sibling_Fails_Under_FailFast_The_Running_Bundles_Are_Gone_And_Reported_Cancelled()
    {
        var run = EFCoreMigrationFanout.RunAsync(Bundle, [T("bad", "fail-on-go"), T("b", "tree"), T("c", "tree")],
            o => o.SetConcurrency(3).SetMode(FanoutMode.FailFast));
        await RunningAsync("bad");
        var (b, bChild) = (await RunningAsync("b"), await RunningAsync("b-child"));
        var (c, cChild) = (await RunningAsync("c"), await RunningAsync("c-child"));
        await File.WriteAllTextAsync(Path.Combine(_folder, "go"), "");
        var result = await run.WaitAsync(Guard);

        Print(result.PerTarget);
        AssertGone(b, bChild);
        AssertGone(c, cChild);
        Assert.Equal([MigrationOutcome.Failed, MigrationOutcome.Cancelled, MigrationOutcome.Cancelled], result.PerTarget.Select(r => r.Outcome));
        Assert.Equal(1, result.PerTarget[0].ExitCode);
        Assert.All(result.PerTarget.Skip(1), r => Assert.Contains("fail-fast tripped", r.FailureReason));
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal("bad", Assert.Single(result.Failures).Target.Name);
    }

    [Fact]
    public async Task On_Timeout_The_Bundle_Is_Gone_And_Reported_TimedOut()
    {
        var clock = new ManualClock();
        var run = EFCoreMigrationFanout.RunAsync(Bundle, [T("slow", "tree")], new ProcessBundleInvoker(clock), null, CancellationToken.None);
        var (bundle, child) = (await RunningAsync("slow"), await RunningAsync("slow-child"));
        clock.FireAll();
        var result = await run.WaitAsync(Guard);

        Print(result.PerTarget);
        AssertGone(bundle, child);
        var r = Assert.Single(result.PerTarget);
        Assert.Equal(MigrationOutcome.TimedOut, r.Outcome);
        Assert.Equal(-1, r.ExitCode);
        Assert.Contains("slow is applying migrations", r.StdOut);
        Assert.True(result.AnyFailures);
    }

    [Theory]
    [InlineData(0, MigrationOutcome.Succeeded)]
    [InlineData(3, MigrationOutcome.Failed)]
    public async Task A_Bundle_That_Ends_By_Itself_Is_Reported_By_Its_Exit_Code(int exitCode, MigrationOutcome expected)
    {
        var result = await EFCoreMigrationFanout.RunAsync(Bundle, [T("t", $"exit:{exitCode}")]).WaitAsync(Guard);

        Print(result.PerTarget);
        var r = Assert.Single(result.PerTarget);
        Assert.Equal(expected, r.Outcome);
        Assert.Equal(exitCode, r.ExitCode);
    }

    [Theory]
    [InlineData(0, MigrationOutcome.Succeeded)]
    [InlineData(3, MigrationOutcome.Failed)]
    public async Task A_Bundle_That_Had_Finished_When_The_Caller_Cancelled_Keeps_Its_Own_Result(int exitCode, MigrationOutcome expected)
    {
        // The bundle is over, but the child it left behind holds the output, so the invoker is still waiting. The short
        // stop limit is how long it then waits for that output to end, which it will not.
        using var cts = new CancellationTokenSource();
        var invoker = new ProcessBundleInvoker(stopLimit: TimeSpan.FromMilliseconds(200));
        var run = EFCoreMigrationFanout.RunAsync(Bundle, [T("done", $"leave:{exitCode}")], invoker, null, cts.Token);
        await RunningAsync("done-child");
        await WaitUntilGoneAsync("done");
        await cts.CancelAsync();
        var result = await run.WaitAsync(Guard);

        Print(result.PerTarget);
        var r = Assert.Single(result.PerTarget);
        Assert.Equal(expected, r.Outcome);
        Assert.Equal(exitCode, r.ExitCode);
    }

    /// <summary>A clock whose timers fire when the test says so.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state));
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void FireAll()
        {
            ManualTimer[] timers;
            lock (_timers) timers = _timers.ToArray();
            Assert.NotEmpty(timers);
            foreach (var t in timers) t.Fire();
        }

        private sealed class ManualTimer(Action fire) : ITimer
        {
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
