#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using ActionsCommon;
using static System.Environment;

if (args is not [var repository, var tag, var target, var title, var prerelease, var assetGlob])
{
    GitHubActions.Error("Expected the repository, tag, target, title, pre-release and asset pattern arguments.");
    return Program.UsageError;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());

string[] flags = prerelease is "true" ? ["--prerelease"] : [];

string[] assets = Directory.Exists(Program.AssetFolder) ? [.. Directory.GetFiles(Program.AssetFolder, assetGlob).Order(StringComparer.Ordinal)] : [];

if (assets is [])
{
    GitHubActions.Error("No downloaded files matched the release asset pattern.");
    return Program.UsageError;
}

GitHubActions.Step($"Creating GitHub release {tag} in {repository} ({assets.Length} asset(s))...");

var exitCode = await GitHubActions.RunGroupAsync(
    $"Create GitHub release {tag}",
    "gh",
    ["release", "create", tag, "--repo", repository, "--target", target, "--title", title, "--notes-file", "release-notes.md", .. flags, .. assets],
    cancellationToken: CancellationToken.None).ConfigureAwait(false);

if (exitCode == 0)
{
    GitHubActions.Success($"Created GitHub release {tag} in {repository}.");
}

return exitCode;

/// <summary>Creates a GitHub release, and its tag, with the matching downloaded files attached.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    internal const int UsageError = 2;

    /// <summary>The workspace folder holding the files to attach.</summary>
    internal const string AssetFolder = "signed";
}
