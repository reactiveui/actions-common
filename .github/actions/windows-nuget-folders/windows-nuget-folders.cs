#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using ActionsCommon;
using static System.Environment;

return Program.Run(args);

/// <summary>Puts NuGet's packages, HTTP cache and scratch files on the runner's work drive.</summary>
internal static partial class Program
{
    /// <summary>The exit code for unexpected arguments or a missing runner folder.</summary>
    private const int UsageError = 2;

    /// <summary>Exports the NuGet folder variables for the later steps of the job.</summary>
    /// <param name="args">No arguments.</param>
    /// <returns>Zero when the variables were exported.</returns>
    internal static int Run(string[] args)
    {
        if (args is not [])
        {
            GitHubActions.Error("Expected no arguments.");
            return UsageError;
        }

        if (GetEnvironmentVariable("RUNNER_TEMP") is not { Length: > 0 } runnerTemp)
        {
            GitHubActions.Error("RUNNER_TEMP is not set.");
            return UsageError;
        }

        // The runner empties its temp folder for each job, so nothing is carried from one job to the next.
        var folder = Path.Combine(runnerTemp, "nuget");
        GitHubActions.ExportVariables(
            ("NUGET_PACKAGES", Path.Combine(folder, "packages")),
            ("NUGET_HTTP_CACHE_PATH", Path.Combine(folder, "http-cache")),
            ("NUGET_SCRATCH", Path.Combine(folder, "scratch")));
        GitHubActions.Success($"NuGet restores to {folder} for the rest of the job.");
        return 0;
    }
}
