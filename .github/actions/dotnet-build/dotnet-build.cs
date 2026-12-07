// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using static System.Environment;

const int UsageError = 2;

const string Dotnet = "dotnet";

if (args is not [])
{
    Console.WriteLine("::error::Expected no arguments. The inputs come from the SRC_FOLDER, SOLUTION_FILE, CONFIGURATION, RESTORE_ONLY, CREATE_PACKAGES and PACKAGE_OUTPUT environment variables.");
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

var restore = await Process.RunAsync(Dotnet, ["restore", .. restoreConfiguration, .. target], cancellationToken: cancellation.Token);

if (restore.ExitCode is not 0 || restoreOnly is "true")
{
    return restore.ExitCode;
}

var build = await Process.RunAsync(Dotnet, ["build", "--no-restore", "--configuration", buildConfiguration, .. target], cancellationToken: cancellation.Token);

if (build.ExitCode is not 0 || createPackages is not "true")
{
    return build.ExitCode;
}

string[] packOptions = packageOutput is "" ? ["-m:1"] : ["--output", Path.GetFullPath(packageOutput, workspace)];

var pack = await Process.RunAsync(Dotnet, ["pack", "--no-build", "--configuration", buildConfiguration, .. target, .. packOptions], cancellationToken: cancellation.Token);

return pack.ExitCode;
