#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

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

// Package references can depend on the build configuration.
var buildConfiguration = configuration is "" && restoreOnly is not "true" ? "Release" : configuration;

string[] restoreConfiguration = buildConfiguration is "" ? [] : [$"-p:Configuration={buildConfiguration}"];

var restoreExit = await GitHubActions.RunGroupAsync(
    $"Restore {targetLabel}",
    Dotnet,
    ["restore", .. restoreConfiguration, .. target],
    cancellationToken: cancellation.Token).ConfigureAwait(false);

if (restoreExit is not 0 || restoreOnly is "true")
{
    if (restoreExit is 0)
    {
        GitHubActions.Success($"Restored {targetLabel}.");
    }

    return restoreExit;
}

var buildExit = await GitHubActions.RunGroupAsync(
    $"Build {targetLabel} ({buildConfiguration})",
    Dotnet,
    ["build", "--no-restore", "--configuration", buildConfiguration, .. target],
    cancellationToken: cancellation.Token).ConfigureAwait(false);

if (buildExit is not 0 || createPackages is not "true")
{
    if (buildExit is 0)
    {
        GitHubActions.Success($"Built {targetLabel} ({buildConfiguration}).");
    }

    return buildExit;
}

string[] packOptions = packageOutput is "" ? ["-m:1"] : ["--output", Path.GetFullPath(packageOutput, workspace)];

var packExit = await GitHubActions.RunGroupAsync(
    $"Pack {targetLabel} ({buildConfiguration})",
    Dotnet,
    ["pack", "--no-build", "--configuration", buildConfiguration, .. target, .. packOptions],
    cancellationToken: cancellation.Token).ConfigureAwait(false);

if (packExit is 0)
{
    GitHubActions.Success($"Built and packed {targetLabel} ({buildConfiguration}).");
}

return packExit;
