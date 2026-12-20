#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using ActionsCommon;
using static System.Environment;

const int UsageError = 2;

if (args is not [var timestampUrl, var packagesGlob])
{
    GitHubActions.Error("Expected the timestamp URL and packages glob arguments.");
    return UsageError;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE")!);

var folder = Path.GetDirectoryName(packagesGlob) is { Length: > 0 } directory ? directory : ".";

var packages = Directory.Exists(folder) ? Directory.GetFiles(folder, Path.GetFileName(packagesGlob)) : [];

Array.Sort(packages, StringComparer.Ordinal);

if (packages is [])
{
    GitHubActions.Error($"no packages matched: {packagesGlob}");
    return 1;
}

// One run signs every package, so SafeSign logs in to SimplySign once. It reads the credentials from the environment.
var sign = GitHubActions.RunGroup(
    "Sign packages",
    Path.Combine(GetEnvironmentVariable("RUNNER_TEMP")!, "dotnet-tools", OperatingSystem.IsWindows() ? "safesign.exe" : "safesign"),
    ["sign", .. packages, "--provider", "certum", "--hash", "SHA256", "--timestamp-url", timestampUrl]);

if (sign is not 0)
{
    return sign;
}

foreach (var package in packages)
{
    var verify = GitHubActions.RunGroup($"Verify {package}", "dotnet", ["nuget", "verify", package, "--all", "--verbosity", "detailed"]);
    if (verify is not 0)
    {
        return verify;
    }
}

return 0;
