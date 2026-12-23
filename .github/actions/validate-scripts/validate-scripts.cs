#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#:property TargetFramework=net11.0

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

const int TimeoutMinutes = 30;

const int UsageError = 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));

var cancellationToken = timeout.Token;

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();

if (args is not ["build"])
{
    GitHubActions.Error("Expected build.");
    return UsageError;
}

List<string> scripts = [];

foreach (var folder in Directory.GetDirectories(Path.Combine(workspace, ".github", "actions")).Order(StringComparer.Ordinal))
{
    var script = Path.Combine(folder, $"{Path.GetFileName(folder)}.cs");
    if (File.Exists(script))
    {
        scripts.Add(script);
    }
}

GitHubActions.Step($"Building {scripts.Count} action scripts, {ProcessorCount} at a time...");

var started = Stopwatch.GetTimestamp();

var results = new (int ExitCode, string Output, TimeSpan Elapsed)[scripts.Count];

// Each script is its own project with its own output folder, so the builds do not share state.
await Parallel.ForAsync(
    0,
    scripts.Count,
    new ParallelOptions { MaxDegreeOfParallelism = ProcessorCount, CancellationToken = cancellationToken },
    async (index, token) =>
    {
        var script = scripts[index];
        var folder = Path.GetDirectoryName(script)!;
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[]
        {
            "build", script, "-f", "net11.0", "--no-incremental", "-v", "q", "-nologo", "-clp:ErrorsOnly", "-p:TreatWarningsAsErrors=true",
            $"-p:ActionLocalSources={Path.Combine(folder, "Program.*.cs")}",
        })
        {
            start.ArgumentList.Add(argument);
        }

        var action = await File.ReadAllTextAsync(Path.Combine(folder, "action.yml"), token);
        if (action.Contains("-p:ActionSharedSources=", StringComparison.Ordinal))
        {
            start.ArgumentList.Add($"-p:ActionSharedSources={Path.Combine(workspace, "scripts", "github", "*.cs")}");
        }

        var buildStarted = Stopwatch.GetTimestamp();
        var build = await Process.RunAndCaptureTextAsync(start, token);
        results[index] = (build.ExitStatus.ExitCode, $"{build.StandardOutput}{build.StandardError}".Trim(), Stopwatch.GetElapsedTime(buildStarted));
    });

var failures = 0;

List<string[]> rows = [];

for (var index = 0; index < scripts.Count; index++)
{
    var relative = GitHubActions.NormalizeFilePath(Path.GetRelativePath(workspace, scripts[index]));
    var (exitCode, output, elapsed) = results[index];
    var duration = GitHubActions.FormatDuration(elapsed);
    rows.Add([GitHubActions.StatusIcon(exitCode is 0), relative, duration]);
    if (output.Length > 0)
    {
        using var group = GitHubActions.Group($"Build output of {relative}");
        await Console.Out.WriteLineAsync(output.AsMemory(), cancellationToken);
    }

    GitHubActions.Outcome(exitCode is 0, $"{relative} ({duration})");
    if (exitCode is 0)
    {
        continue;
    }

    GitHubActions.Error($"Script build failed with exit code {exitCode}.", file: relative);
    failures++;
}

var passed = failures is 0 && scripts.Count is not 0;

var total = $"Built {scripts.Count - failures} of {scripts.Count} action scripts in {GitHubActions.FormatDuration(Stopwatch.GetElapsedTime(started))}";

await GitHubActions.AppendSummaryAsync(
    $"### {GitHubActions.StatusIcon(passed)} {total}\n\n{GitHubActions.MarkdownTable(["Result", "Script", "Build time"], rows, 0)}",
    cancellationToken);

GitHubActions.Outcome(passed, $"{total}.");

return passed ? 0 : 1;
