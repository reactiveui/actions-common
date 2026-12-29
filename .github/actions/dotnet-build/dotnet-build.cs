#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs
#:include ../MemoryPeakTracker.cs
#:include ../MemoryWatch.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

const int UsageError = 2;

const string Dotnet = "dotnet";

if (args is not [])
{
    GitHubActions.Error("Expected no arguments. The inputs come from the SRC_FOLDER, SOLUTION_FILE, CONFIGURATION, RESTORE_ONLY, CREATE_PACKAGES and PACKAGE_OUTPUT environment variables.");
    return UsageError;
}

// The inputs come from the environment, not from arguments. This step runs under the CodeQL build tracer on
// Windows, which rewrites the dotnet command line and can drop an empty argument such as an unset solution file.
var srcFolder = GetEnvironmentVariable("SRC_FOLDER") ?? string.Empty;

var solutionFile = GetEnvironmentVariable("SOLUTION_FILE") ?? string.Empty;

var configuration = GetEnvironmentVariable("CONFIGURATION") ?? string.Empty;

var restoreOnly = GetEnvironmentVariable("RESTORE_ONLY") ?? string.Empty;

var createPackages = GetEnvironmentVariable("CREATE_PACKAGES") ?? string.Empty;

var packageOutput = GetEnvironmentVariable("PACKAGE_OUTPUT") ?? string.Empty;

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? throw new InvalidOperationException("GITHUB_WORKSPACE is required.");

var sourceDirectory = Path.GetFullPath(srcFolder, workspace);

Directory.SetCurrentDirectory(sourceDirectory);

var targetLabel = solutionFile is "" ? srcFolder : solutionFile;

string[] target = solutionFile is "" ? [] : [Path.GetFullPath(solutionFile, sourceDirectory)];

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

// A build worker that stays alive for reuse holds its memory through the test step that follows, where nothing reuses it.
SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");

SetEnvironmentVariable("DOTNET_CLI_USE_MSBUILD_SERVER", "0");

// Package references can depend on the build configuration.
var buildConfiguration = configuration is "" && restoreOnly is not "true" ? "Release" : configuration;

string[] restoreConfiguration = buildConfiguration is "" ? [] : [$"-p:Configuration={buildConfiguration}"];

List<string[]> phases = [];

List<string[]> memory = [];

var restoreExit = await RunPhaseAsync("Restore", $"Restore {targetLabel}", ["restore", .. restoreConfiguration, .. target]).ConfigureAwait(false);

if (restoreExit is not 0 || restoreOnly is "true")
{
    return await FinishAsync(restoreExit).ConfigureAwait(false);
}

var buildExit = await RunPhaseAsync(
    "Build",
    $"Build {targetLabel} ({buildConfiguration})",
    ["build", "--no-restore", "--configuration", buildConfiguration, .. target]).ConfigureAwait(false);

if (buildExit is not 0 || createPackages is not "true")
{
    return await FinishAsync(buildExit).ConfigureAwait(false);
}

string[] packOptions = packageOutput is "" ? ["-m:1"] : ["--output", Path.GetFullPath(packageOutput, workspace)];

var packExit = await RunPhaseAsync(
    "Pack",
    $"Pack {targetLabel} ({buildConfiguration})",
    ["pack", "--no-build", "--configuration", buildConfiguration, .. target, .. packOptions]).ConfigureAwait(false);

return await FinishAsync(packExit).ConfigureAwait(false);

async Task<int> RunPhaseAsync(string phase, string title, string[] arguments)
{
    var started = Stopwatch.GetTimestamp();
    using var watch = MemoryWatch.Start(cancellation.Token);
    var exitCode = await GitHubActions.RunGroupAsync(title, Dotnet, arguments, cancellationToken: cancellation.Token).ConfigureAwait(false);
    phases.Add([GitHubActions.StatusIcon(exitCode is 0), phase, GitHubActions.FormatDuration(Stopwatch.GetElapsedTime(started))]);
    memory.Add(await watch.ReportAsync(phase).ConfigureAwait(false));
    return exitCode;
}

async Task<int> FinishAsync(int exitCode)
{
    var scope = buildConfiguration is "" ? targetLabel : $"{targetLabel} ({buildConfiguration})";
    var heading = $"### {GitHubActions.StatusIcon(exitCode is 0)} .NET build: {GitHubActions.EscapeMarkdownCell(scope)}\n\n";
    var steps = GitHubActions.MarkdownTable(["Result", "Step", "Time"], phases, 0);
    var peaks = $"\n{GitHubActions.MarkdownTable(MemoryWatch.Headers, memory)}\n{MemoryWatch.Note}\n\n";
    await GitHubActions.AppendSummaryAsync(heading + steps + peaks, cancellation.Token).ConfigureAwait(false);
    return exitCode;
}
