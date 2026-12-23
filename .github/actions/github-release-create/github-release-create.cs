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

string[] matched = Directory.Exists(Program.AssetFolder) ? [.. Directory.GetFiles(Program.AssetFolder, assetGlob).Order(StringComparer.Ordinal)] : [];

if (matched is [])
{
    GitHubActions.Error("No downloaded files matched the release asset pattern.");
    return Program.UsageError;
}

// The SBOM files of the packages travel in the same artifact and are attached beside them.
List<string> assets = [.. matched];

var sboms = Directory.GetFiles(Program.AssetFolder, Program.SbomPattern);

Array.Sort(sboms, StringComparer.Ordinal);

foreach (var sbom in sboms)
{
    if (!assets.Contains(sbom))
    {
        assets.Add(sbom);
    }
}

GitHubActions.Step($"Creating GitHub release {tag} in {repository} ({assets.Count} asset(s), {assets.Count - matched.Length} of them SBOM files)...");

var exitCode = await GitHubActions.RunGroupAsync(
    $"Create GitHub release {tag}",
    "gh",
    ["release", "create", tag, "--repo", repository, "--target", target, "--title", title, "--notes-file", "release-notes.md", .. flags, .. assets],
    cancellationToken: CancellationToken.None).ConfigureAwait(false);

var server = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL") is { Length: > 0 } url ? url : "https://github.com";

var release = $"[{GitHubActions.EscapeMarkdownCell(tag)}]({server}/{repository}/releases/tag/{Uri.EscapeDataString(tag)})";

var summary = exitCode == 0
    ? $"### {GitHubActions.PassedIcon} Created GitHub release {release} with {assets.Count} asset(s)\n\n"
    : $"### {GitHubActions.FailedIcon} Creating GitHub release {GitHubActions.EscapeMarkdownCell(tag)} failed (exit {exitCode})\n\nSee the job log.\n\n";

await GitHubActions.AppendSummaryAsync(summary, CancellationToken.None).ConfigureAwait(false);

return exitCode;

/// <summary>Creates a GitHub release, and its tag, with the matching downloaded files attached.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    internal const int UsageError = 2;

    /// <summary>The workspace folder holding the files to attach.</summary>
    internal const string AssetFolder = "signed";

    /// <summary>The file name pattern of the CycloneDX SBOM files that sbom-generate writes.</summary>
    internal const string SbomPattern = "*.cdx.json";
}
