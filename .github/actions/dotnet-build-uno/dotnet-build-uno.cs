#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

return Program.Run(args);

/// <summary>Restores an UNO solution with the .NET CLI, then builds and packs it with Visual Studio's MSBuild.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    private const int UsageError = 2;

    /// <summary>Runs the restore or build command in the source folder.</summary>
    /// <param name="args">restore with the source folder, configuration and solution file; or build with those and the
    /// package output folder. Empty values are left out.</param>
    /// <returns>The exit code of dotnet restore or MSBuild.</returns>
    internal static int Run(string[] args)
    {
        if (args is ["restore", var restoreFolder, var restoreConfiguration, var restoreSolution])
        {
            return WorkspaceFolder(restoreFolder) is not { } restoreDirectory ? UsageError : RunCommand(
                new("dotnet") { WorkingDirectory = restoreDirectory, UseShellExecute = false },
                ["restore", $"-p:Configuration={restoreConfiguration}",
                    .. Option(string.Empty, restoreSolution)]);
        }

        if (args is not ["build", var srcFolder, var configuration, var solutionFile, var packageOutput])
        {
            GitHubActions.Error("Expected restore or build, source folder, configuration, solution, and build output folder.");
            return UsageError;
        }

        return WorkspaceFolder(srcFolder) is not { } sourceDirectory ? UsageError : RunCommand(
            new("msbuild") { WorkingDirectory = sourceDirectory, UseShellExecute = false },
            ["/t:build,pack", "/nowarn:MSB4011", "/maxcpucount",
                "/p:NoPackageAnalysis=true", "/verbosity:minimal", $"/p:Configuration={configuration}",
                .. Option("/p:PackageOutputPath=", packageOutput), .. Option(string.Empty, solutionFile),
            ]);
    }

    /// <summary>Resolves a folder inside the checkout.</summary>
    /// <param name="relative">The folder relative to the checkout.</param>
    /// <returns>The full folder path, or null if it is outside the checkout.</returns>
    private static string? WorkspaceFolder(string relative)
    {
        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        var folder = Path.GetFullPath(relative, workspace);
        var inside = Path.GetRelativePath(workspace, folder);
        if (inside == ".." || inside.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) || Path.IsPathRooted(inside))
        {
            GitHubActions.Error($"The folder '{relative}' is outside the workspace.");
            return null;
        }

        return folder;
    }

    /// <summary>Runs the child process with each option as a separate argument.</summary>
    /// <param name="start">The child process settings.</param>
    /// <param name="arguments">The executable arguments.</param>
    /// <returns>The exit code.</returns>
    private static int RunCommand(ProcessStartInfo start, string[] arguments)
    {
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return GitHubActions.RunGroup($"Run {start.FileName} in {start.WorkingDirectory}", start);
    }

    /// <summary>Builds an argument, leaving it out when the value is empty.</summary>
    /// <param name="prefix">The text before the value.</param>
    /// <param name="value">The value.</param>
    /// <returns>The argument, or nothing.</returns>
    private static string[] Option(string prefix, string value) => value is "" ? [] : [prefix + value];
}
