#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

const int UsageError = 2;

if (args is not [var projectFile, var srcFolder])
{
    GitHubActions.Error("Expected the project file and source folder arguments.");
    return UsageError;
}

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE")
    ?? throw new InvalidOperationException("GITHUB_WORKSPACE is not set.");

Directory.SetCurrentDirectory(Path.Combine(workspace, srcFolder));

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

GitHubActions.Step($"Resolving NuGet assets for {projectFile}...");

// Snyk's NuGet scanner accepts the restored assets file, not the project file.
var result = await Process.RunAndCaptureTextAsync(
    "dotnet",
    ["msbuild", Path.GetFullPath(projectFile), "-nologo", "-getProperty:ProjectAssetsFile"],
    cancellationToken: cancellation.Token).ConfigureAwait(false);

if (result.ExitStatus.ExitCode != 0)
{
    await Console.Error.WriteAsync(result.StandardError.AsMemory(), cancellation.Token).ConfigureAwait(false);
    await Console.Out.WriteLineAsync(result.StandardOutput.AsMemory(), cancellation.Token).ConfigureAwait(false);
    GitHubActions.Error($"Failed to resolve ProjectAssetsFile for '{projectFile}' (exit code {result.ExitStatus.ExitCode}).");
    return result.ExitStatus.ExitCode;
}

var assetsFile = result.StandardOutput.Trim();

if (!File.Exists(assetsFile))
{
    GitHubActions.Error($"No restored NuGet assets found for '{projectFile}'.");
    return 1;
}

var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), assetsFile);

await GitHubActions.SetOutputsAsync([("path", relativePath)], cancellation.Token).ConfigureAwait(false);

GitHubActions.Success($"Resolved NuGet assets: {relativePath}");

return 0;
