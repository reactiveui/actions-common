#!/usr/bin/env dotnet run
// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using static System.Environment;

const int UsageError = 2;

if (args is not [var projectFile, var srcFolder])
{
    Console.WriteLine("::error::Expected the project file and source folder arguments.");
    return UsageError;
}

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE")
    ?? throw new InvalidOperationException("GITHUB_WORKSPACE is not set.");

var output = GetEnvironmentVariable("GITHUB_OUTPUT")
    ?? throw new InvalidOperationException("GITHUB_OUTPUT is not set.");

Directory.SetCurrentDirectory(Path.Combine(workspace, srcFolder));

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

// Snyk's NuGet scanner accepts the restored assets file, not the project file.
var result = await Process.RunAndCaptureTextAsync(
    "dotnet",
    ["msbuild", Path.GetFullPath(projectFile), "-nologo", "-getProperty:ProjectAssetsFile"],
    cancellationToken: cancellation.Token);

if (result.ExitStatus.ExitCode != 0)
{
    Console.WriteLine(result.StandardError);
    Console.WriteLine(result.StandardOutput);
    return result.ExitStatus.ExitCode;
}

var assetsFile = result.StandardOutput.Trim();

if (!File.Exists(assetsFile))
{
    Console.WriteLine($"::error::No restored NuGet assets found for '{projectFile}'.");
    return 1;
}

var relativePath = Path.GetRelativePath(Directory.GetCurrentDirectory(), assetsFile);

await File.AppendAllLinesAsync(output, [$"path={relativePath}"], cancellation.Token);

return 0;
