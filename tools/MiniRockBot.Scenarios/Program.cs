using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MiniRockBot.Scenarios;
using Spectre.Console;
using Spectre.Console.Cli;

var app = new CommandApp<RunCommand>();
app.Configure(c => c.SetApplicationName("minirockbot-scenarios"));
return await app.RunAsync(args);

/// <summary>
/// Runs parity checklist scenarios, each against a fresh host on one model alias, and writes what
/// happened: the replies, the checks, tokens, cost and wall time.
/// </summary>
internal sealed class RunCommand : AsyncCommand<RunCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[SCENARIOS]"), Description("Scenario files. Default: every scenarios/*.json.")]
        public string[] Scenarios { get; init; } = [];

        [CommandOption("-m|--model <ALIAS>"), Description("Model alias the host uses for new sessions, as configured on the host.")]
        public string Model { get; init; } = "local";

        [CommandOption("--host <DLL>"), Description("The built host. Default: src/MiniRockBot.Host/bin/Debug/net10.0/MiniRockBot.Host.dll.")]
        public string? Host { get; init; }

        [CommandOption("--out <DIR>"), Description("Results directory. Default: scenario-results.")]
        public string? Out { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var root = FindRepositoryRoot();
        var hostDll = Path.GetFullPath(settings.Host ?? Path.Combine(root, "src/MiniRockBot.Host/bin/Debug/net10.0/MiniRockBot.Host.dll"));
        if (!File.Exists(hostDll))
        {
            AnsiConsole.MarkupLine($"[red]No host at {Markup.Escape(hostDll)}. Build the solution first.[/]");
            return 2;
        }
        var files = settings.Scenarios.Length > 0
            ? settings.Scenarios.Select(Path.GetFullPath).ToArray()
            : Directory.GetFiles(Path.Combine(root, "scenarios"), "*.json").Order().ToArray();
        var outDir = Path.Combine(Path.GetFullPath(settings.Out ?? Path.Combine(root, "scenario-results")),
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{settings.Model}");

        var results = new List<ScenarioResult>();
        foreach (var file in files)
        {
            var scenario = Scenario.Load(file);
            AnsiConsole.MarkupLine($"[bold]Item {scenario.Item}: {Markup.Escape(scenario.Name)}[/] on {Markup.Escape(settings.Model)}");
            var dir = Path.Combine(outDir, Path.GetFileNameWithoutExtension(file));
            var result = await RunScenarioAsync(scenario, settings.Model, hostDll, dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "result.json"), JsonSerializer.Serialize(result, Scenario.Json));
            AnsiConsole.MarkupLine(result.Passed ? "  [green]passed[/]" : "  [red]failed[/]");
            results.Add(result);
        }

        var summary = Summarize(settings.Model, results);
        await File.WriteAllTextAsync(Path.Combine(outDir, "summary.md"), summary);
        Console.WriteLine();
        Console.WriteLine(summary);
        AnsiConsole.MarkupLine($"[grey]Results in {Markup.Escape(outDir)}[/]");
        return results.All(r => r.Passed) ? 0 : 1;
    }

    private static async Task<ScenarioResult> RunScenarioAsync(Scenario scenario, string model, string hostDll, string dir)
    {
        var data = Path.Combine(dir, "data");
        var workspace = Path.Combine(data, "workspace");
        Directory.CreateDirectory(workspace);
        foreach (var (path, content) in scenario.Seed)
        {
            var full = Path.Combine(workspace, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content.ReplaceLineEndings("\n"));
        }
        var environment = scenario.Config.ToDictionary(c => c.Key.Replace("{model}", model), c => c.Value.Replace("{model}", model));
        environment["Kernel__DefaultModel"] = model;

        var steps = new List<StepResult>();
        var checks = new List<CheckResult>();
        var clock = Stopwatch.StartNew();
        await using (var host = new HostProcess(hostDll, data, environment))
        {
            try
            {
                await host.StartAsync(CancellationToken.None);
                foreach (var step in scenario.Steps)
                {
                    var result = await RunStepAsync(host, step);
                    steps.Add(result);
                    AnsiConsole.MarkupLine($"  {(result.Passed ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(result.Step)} [grey]{result.Seconds:0}s[/]");
                }
            }
            catch (Exception ex)
            {
                steps.Add(new StepResult("host", false, Error: ex.Message));
                AnsiConsole.MarkupLine($"  [red]✗ {Markup.Escape(ex.Message)}[/]");
            }
            checks.AddRange(scenario.Checks.Where(c => c.File is not null).Select(c => CheckFile(c, workspace)));
        }
        var wall = clock.Elapsed.TotalSeconds;

        // The host is stopped: the database is read directly.
        var usage = new UsageTotals(0, 0, 0, 0, 0, 0);
        var dbPath = Path.Combine(data, "kernel.db");
        if (File.Exists(dbPath))
        {
            await using var db = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            await db.OpenAsync();
            checks.AddRange(scenario.Checks.Where(c => c.File is null).Select(c => CheckStore(c, db)));
            usage = Usage(db);
        }
        else
        {
            checks.AddRange(scenario.Checks.Where(c => c.File is null).Select(c => new CheckResult("store", false, "no database")));
        }
        foreach (var check in checks)
            AnsiConsole.MarkupLine($"  {(check.Passed ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(check.Check)}: {Markup.Escape(check.Detail)}");

        return new ScenarioResult(scenario.Item, scenario.Name, scenario.PassesWhen, model,
            steps.All(s => s.Passed) && checks.All(c => c.Passed), Math.Round(wall), usage, steps, checks);
    }

    private static async Task<StepResult> RunStepAsync(HostProcess host, Step step)
    {
        var clock = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(step.TimeoutSeconds));
        try
        {
            if (step.Restart)
            {
                await host.KillAsync();
                await host.StartAsync(timeout.Token);
                return new StepResult("restart", true, Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.WaitNotifications is { } count)
            {
                var texts = await host.WaitNotificationsAsync(count, timeout.Token);
                return new StepResult($"wait for {count} notifications", true, Reply: string.Join("\n---\n", texts),
                    Seconds: clock.Elapsed.TotalSeconds);
            }

            var turn = await host.SayAsync(step.Thread, step.Say!, timeout.Token);
            var failures = new List<string>();
            if (turn.Error is not null)
                failures.Add($"error: {turn.Error}");
            if (turn.Stopped is not null)
                failures.Add($"stopped: {turn.Stopped}");
            if (step.Expect is not null && !Regex.IsMatch(turn.Reply, step.Expect))
                failures.Add($"reply does not match /{step.Expect}/");
            if (step.Reject is not null && Regex.IsMatch(turn.Reply, step.Reject))
                failures.Add($"reply matches /{step.Reject}/");
            if (step.ExpectTool is not null && !turn.ToolCalls.Any(c => Regex.IsMatch(c, step.ExpectTool)))
                failures.Add($"no tool call matches /{step.ExpectTool}/");
            return new StepResult($"[{step.Thread}] {Shorten(step.Say!)}", failures.Count == 0, turn.Reply, turn.ToolCalls,
                failures.Count == 0 ? null : string.Join("; ", failures), clock.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            return new StepResult(step.Say is null ? "wait" : Shorten(step.Say), false,
                Error: $"timed out after {step.TimeoutSeconds}s", Seconds: clock.Elapsed.TotalSeconds);
        }
    }

    private static CheckResult CheckFile(Check check, string workspace)
    {
        var name = $"file /{check.File}/";
        if (!Directory.Exists(workspace))
            return new CheckResult(name, false, "no workspace");
        var matches = Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(workspace, f).Replace('\\', '/'))
            .Where(f => Regex.IsMatch(f, check.File!))
            .ToList();
        if (matches.Count == 0)
            return new CheckResult(name, false, "no such file");
        var hit = matches.FirstOrDefault(f => check.Contains is null || Regex.IsMatch(File.ReadAllText(Path.Combine(workspace, f)), check.Contains));
        return hit is null
            ? new CheckResult(name, false, $"{string.Join(", ", matches)}: no match for /{check.Contains}/")
            : new CheckResult(name, true, hit);
    }

    private static CheckResult CheckStore(Check check, SqliteConnection db)
    {
        if (check.Compacted)
        {
            var count = Scalar(db, "SELECT COUNT(*) FROM messages WHERE compacted = 1");
            return new CheckResult("compacted", count > 0, $"{count} messages compacted");
        }

        var kind = check.SessionKind ?? throw new InvalidDataException("A check needs file, compacted or sessionKind.");
        var name = $"{kind} sessions";
        var runs = new List<long>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT SUM(u.output_tokens) FROM usage u JOIN sessions s ON s.id = u.session_id
                WHERE s.kind = $kind GROUP BY u.run_id ORDER BY MIN(u.id)
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                runs.Add(reader.GetInt64(0));
        }
        var detail = $"{runs.Count} runs, output tokens per run: {string.Join(", ", runs)}";
        if (runs.Count < check.MinRuns)
            return new CheckResult(name, false, detail + $" (wanted at least {check.MinRuns} runs)");
        if (check.MaxOutputTokensPerRun is { } max && runs.Any(r => r > max))
            return new CheckResult(name, false, detail + $" (a run used more than {max})");
        if (check.Contains is not null)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT m.json FROM messages m JOIN sessions s ON s.id = m.session_id
                WHERE s.kind = $kind AND m.role = 'assistant'
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            using var reader = cmd.ExecuteReader();
            var calls = new StringBuilder();
            while (reader.Read())
                calls.AppendLine(reader.GetString(0));
            if (!Regex.IsMatch(calls.ToString(), check.Contains))
                return new CheckResult(name, false, detail + $" (no tool call matches /{check.Contains}/)");
        }
        return new CheckResult(name, true, detail);
    }

    private static UsageTotals Usage(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), TOTAL(input_tokens), TOTAL(cached_input_tokens), TOTAL(cache_write_tokens),
                   TOTAL(output_tokens), TOTAL(cost)
            FROM usage
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new UsageTotals(r.GetInt64(0), (long)r.GetDouble(1), (long)r.GetDouble(2), (long)r.GetDouble(3),
            (long)r.GetDouble(4), Math.Round(r.GetDouble(5), 4));
    }

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string Summarize(string model, List<ScenarioResult> results)
    {
        var text = new StringBuilder();
        text.AppendLine($"| Item | Scenario | Model | Result | Model calls | Input | Cached | Output | Cost (USD) | Wall (s) | Interventions |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            var u = r.Usage;
            text.AppendLine($"| {r.Item} | {r.Name} | {model} | {(r.Passed ? "pass" : "FAIL")} | {u.ModelCalls} | {u.InputTokens:N0} | " +
                $"{u.CachedInputTokens:N0} | {u.OutputTokens:N0} | {u.Cost:0.0000} | {r.WallSeconds:0} | 0 |");
        }
        return text.ToString();
    }

    private static string Shorten(string text) =>
        text.Length > 70 ? text[..70].ReplaceLineEndings(" ") + "…" : text.ReplaceLineEndings(" ");

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MiniRockBot.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Run from inside the mini-rockbot repository.");
    }
}

internal sealed record StepResult(string Step, bool Passed, string? Reply = null, IReadOnlyList<string>? ToolCalls = null,
    string? Error = null, double Seconds = 0);

internal sealed record CheckResult(string Check, bool Passed, string Detail);

internal sealed record UsageTotals(long ModelCalls, long InputTokens, long CachedInputTokens, long CacheWriteTokens,
    long OutputTokens, double Cost);

internal sealed record ScenarioResult(int Item, string Name, string PassesWhen, string Model, bool Passed, double WallSeconds,
    UsageTotals Usage, List<StepResult> Steps, List<CheckResult> Checks);
