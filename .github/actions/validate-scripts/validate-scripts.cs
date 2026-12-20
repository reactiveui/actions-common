#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#:property TargetFramework=net11.0

using System.Diagnostics;
using ActionsCommon;
using static System.Environment;

const int TimeoutMinutes = 30;

const int UsageError = 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));

var cancellationToken = timeout.Token;

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();

if (args is not ["build"])
{
    GitHubActions.Error("Expected build.");
    return UsageError;
}

var failures = 0;

var count = 0;

foreach (var folder in Directory.GetDirectories(Path.Combine(workspace, ".github", "actions")).Order(StringComparer.Ordinal))
{
    var script = Path.Combine(folder, $"{Path.GetFileName(folder)}.cs");
    if (!File.Exists(script))
    {
        continue;
    }

    count++;
    var relative = Path.GetRelativePath(workspace, script);
    using var group = GitHubActions.Group($"Build {relative}");
    var start = new ProcessStartInfo("dotnet") { WorkingDirectory = workspace };
    foreach (var argument in new[]
    {
        "build", script, "-f", "net11.0", "--no-incremental", "-v", "q", "-nologo", "-clp:ErrorsOnly", "-p:TreatWarningsAsErrors=true",
        $"-p:ActionLocalSources={Path.Combine(folder, "Program.*.cs")}",
    })
    {
        start.ArgumentList.Add(argument);
    }

    var action = await File.ReadAllTextAsync(Path.Combine(folder, "action.yml"), cancellationToken);
    if (action.Contains("-p:ActionSharedSources=", StringComparison.Ordinal))
    {
        start.ArgumentList.Add($"-p:ActionSharedSources={Path.Combine(workspace, "scripts", "github", "*.cs")}");
    }

    var result = await Process.RunAsync(start, cancellationToken);
    if (result.ExitCode is 0)
    {
        continue;
    }

    GitHubActions.Error($"Script build failed with exit code {result.ExitCode}.", file: relative);
    failures++;
}

GitHubActions.Info($"Built {count} scripts; {failures} failed.");

return failures is 0 && count is not 0 ? 0 : 1;
