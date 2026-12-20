#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using ActionsCommon;
using static System.Environment;

if (Directory.GetFiles(
    GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory(),
    "*.nupkg") is not [_, ..] packages)
{
    GitHubActions.Error("The artifact holds no .nupkg files.");
    return 1;
}

var source = $"https://nuget.pkg.github.com/{GetEnvironmentVariable("GITHUB_REPOSITORY_OWNER")}/index.json";

var apiKey = GetEnvironmentVariable("GITHUB_TOKEN") ?? string.Empty;

Array.Sort(packages, StringComparer.Ordinal);

foreach (var package in packages)
{
    var exitCode = GitHubActions.RunGroup(
        $"Publish {Path.GetFileName(package)}",
        "dotnet",
        ["nuget", "push", package, "--source", source, "--api-key", apiKey,
            "--skip-duplicate"]);
    if (exitCode is not 0)
    {
        return exitCode;
    }
}

return 0;
