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

var exitCode = 0;

List<string[]> rows = [];

foreach (var package in packages)
{
    exitCode = GitHubActions.RunGroup(
        $"Publish {Path.GetFileName(package)}",
        "dotnet",
        ["nuget", "push", package, "--source", source, "--api-key", apiKey,
            "--skip-duplicate"]);
    rows.Add([GitHubActions.StatusIcon(exitCode is 0), Path.GetFileName(package)]);
    if (exitCode is not 0)
    {
        break;
    }
}

var result = exitCode is 0 ? $"Pushed {packages.Length} package(s) to GitHub Packages" : $"A push to GitHub Packages failed ({rows.Count} of {packages.Length} attempted)";

GitHubActions.AppendSummary($"### {GitHubActions.StatusIcon(exitCode is 0)} {result}\n\n{GitHubActions.MarkdownTable(["Push", "Package"], rows, 0)}");

return exitCode;
