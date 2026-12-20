#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using ActionsCommon;
using static System.Environment;

if (args is not [var projectFile, var executableName, var publishFolder])
{
    GitHubActions.Error("Expected the project file, executable name and publish folder arguments.");
    return Program.UsageError;
}

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();

var name = executableName is "" ? Path.GetFileNameWithoutExtension(projectFile) : executableName;

var binary = Path.Combine(workspace, publishFolder, OperatingSystem.IsWindows() ? $"{name}.exe" : name);

Directory.SetCurrentDirectory(workspace);

return GitHubActions.RunGroup($"Run native AOT smoke binary {binary}", binary, []);

/// <summary>Runs a published native AOT smoke-test executable and returns its exit code.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    internal const int UsageError = 2;
}
