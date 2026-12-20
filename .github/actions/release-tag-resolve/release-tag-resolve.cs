#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

if (args is not [var bumpTag, var bumpPrerelease, var versionOverride, var tagPrefix])
{
    GitHubActions.Error("Expected the bump tag, bump pre-release, version override and tag prefix arguments.");
    return Program.UsageError;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());

if (Process.RunAndCaptureText("git", ["rev-parse", "HEAD"]) is not { ExitStatus.ExitCode: 0, StandardOutput: var head })
{
    GitHubActions.Error("Could not resolve the built commit SHA.");
    return 1;
}

var sha = head.Trim();

if (versionOverride is "")
{
    var isBumpPrerelease = bumpPrerelease is "" ? "false" : bumpPrerelease;
    GitHubActions.SetOutputs(("sha", sha), ("tag", bumpTag), ("prerelease", isBumpPrerelease));
    GitHubActions.Success($"Resolved commit {sha} (tag={(bumpTag is "" ? "(none)" : bumpTag)}, prerelease={isBumpPrerelease}).");
    return 0;
}

var tag = $"{tagPrefix}{versionOverride}";

if (Process.Run("git", ["rev-parse", "-q", "--verify", $"refs/tags/{tag}"], silent: true) is { ExitCode: 0 })
{
    GitHubActions.Error($"Tag {tag} already exists. Refusing to re-release an existing version.");
    return 1;
}

var isOverridePrerelease = versionOverride.Contains('-', StringComparison.Ordinal) ? "true" : "false";

GitHubActions.SetOutputs(("sha", sha), ("tag", tag), ("prerelease", isOverridePrerelease));

GitHubActions.Success($"Resolved commit {sha} with override tag {tag} (prerelease={isOverridePrerelease}).");

return 0;

/// <summary>Resolves the built commit and the release tag from a bump result or a version override.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    internal const int UsageError = 2;
}
