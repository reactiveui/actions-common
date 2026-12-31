#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace ActionsCommon.Tests;

/// <summary>Verifies which job results the CI result action accepts, by running its jq program. Needs jq.</summary>
public sealed class CiResultTests
{
    /// <summary>The result of a job that passed.</summary>
    private const string Success = "success";

    /// <summary>The result of a job that failed.</summary>
    private const string Failure = "failure";

    /// <summary>The result of a job that did not run.</summary>
    private const string Skipped = "skipped";

    /// <summary>The result of a cancelled job or run.</summary>
    private const string Cancelled = "cancelled";

    /// <summary>The result GitHub reports when no runner took a job.</summary>
    private const string Abandoned = "abandoned";

    /// <summary>The first line of the action's output when it accepts the results.</summary>
    private const string Accepted = "passed=true";

    /// <summary>The first line of the action's output when it rejects the results.</summary>
    private const string Rejected = "passed=false";

    /// <summary>The job of the shared build workflow that confirms a run after a macOS retry.</summary>
    private const string ConfirmJob = "confirm-after-macos-retry";

    /// <summary>The job of a caller that calls the shared build workflow.</summary>
    private const string BuildJob = "build";

    /// <summary>The indentation of a job name in a workflow.</summary>
    private const string JobIndent = "  ";

    /// <summary>The start of one entry in a job's list of needs.</summary>
    private const string NeedsEntry = "      - ";

    /// <summary>Verifies the results that pass without any output.</summary>
    /// <param name="result">The result of the second job.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Success)]
    [Arguments(Skipped)]
    public async Task GoodResultsPass(string result) =>
        await Assert.That(await JudgeAsync(Needs(Job("first", Success), Job("second", result)))).IsEqualTo(Accepted);

    /// <summary>Verifies that a called workflow that confirms its jobs passed is accepted when it reports "abandoned".</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task AbandonedWorkflowThatConfirmsItsJobsPasses() =>
        await Assert.That(await JudgeAsync(Needs(Job(BuildJob, Abandoned, "true")))).IsEqualTo(Accepted);

    /// <summary>Verifies that no result other than "abandoned" is accepted because of the output.</summary>
    /// <param name="result">The result of the called workflow.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Failure)]
    [Arguments(Cancelled)]
    [Arguments("unknown")]
    public async Task ConfirmationDoesNotExcuseOtherResults(string result) =>
        await Assert.That(await JudgeAsync(Needs(Job(BuildJob, result, "true")))).IsEqualTo(Rejected);

    /// <summary>Verifies that "abandoned" fails without the confirmation, as when every macOS try got no runner.</summary>
    /// <param name="output">The all-jobs-passed output, or an empty string for none.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("")]
    [Arguments("false")]
    public async Task AbandonedWithoutConfirmationFails(string output) =>
        await Assert.That(await JudgeAsync(Needs(Job(BuildJob, Abandoned, output)))).IsEqualTo(Rejected);

    /// <summary>Verifies that one confirmed workflow does not excuse another job.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ConfirmationCoversOnlyItsOwnWorkflow() =>
        await Assert.That(await JudgeAsync(Needs(Job(BuildJob, Abandoned, "true"), Job("other", Abandoned)))).IsEqualTo(Rejected);

    /// <summary>Verifies that a workflow that waits for nothing does not pass.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task NoJobsFails() => await Assert.That(await JudgeAsync("{}")).IsEqualTo(Rejected);

    /// <summary>
    /// Verifies the results the confirming job can see: it accepts a passing run and rejects a failure, a cancelled job
    /// or a job no runner took.
    /// </summary>
    /// <param name="linux">The result of a job other than the macOS tries.</param>
    /// <param name="expected">The verdict.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Success, Accepted)]
    [Arguments(Failure, Rejected)]
    [Arguments(Cancelled, Rejected)]
    [Arguments(Abandoned, Rejected)]
    public async Task ConfirmingJobRejectsEveryBadJob(string linux, string expected) =>
        await Assert.That(await JudgeAsync(Needs(Job("build-macos-result", Success), Job("build-unix", linux)))).IsEqualTo(expected);

    /// <summary>Verifies that the confirming job waits for every job of the shared build workflow but the macOS tries.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ConfirmingJobWaitsForEveryJob()
    {
        var lines = await File.ReadAllLinesAsync(RepositoryFile("workflows", "workflow-common-setup-and-build.yml"));
        List<string> expected = [];
        foreach (var job in JobNames(lines))
        {
            if (job is not ConfirmJob && (job is "build-macos-result" || !job.StartsWith("build-macos", StringComparison.Ordinal)))
            {
                expected.Add(job);
            }
        }

        await Assert.That(NeedsOf(lines, ConfirmJob)).IsEquivalentTo(expected);
    }

    /// <summary>Lists the jobs of a workflow.</summary>
    /// <param name="lines">The lines of the workflow.</param>
    /// <returns>The job names.</returns>
    private static List<string> JobNames(string[] lines)
    {
        List<string> jobs = [];
        for (var index = Array.IndexOf(lines, "jobs:") + 1; index < lines.Length; index++)
        {
            if (lines[index] is [' ', ' ', not (' ' or '#'), .., ':'])
            {
                jobs.Add(lines[index][JobIndent.Length..^1]);
            }
        }

        return jobs;
    }

    /// <summary>Lists the jobs that a job of a workflow waits for, written one to a line.</summary>
    /// <param name="lines">The lines of the workflow.</param>
    /// <param name="job">The job name.</param>
    /// <returns>The names in its needs.</returns>
    private static List<string> NeedsOf(string[] lines, string job)
    {
        List<string> needs = [];
        var start = Array.IndexOf(lines, "    needs:", Array.IndexOf(lines, $"{JobIndent}{job}:"));
        for (var index = start + 1; lines[index].StartsWith(NeedsEntry, StringComparison.Ordinal); index++)
        {
            needs.Add(lines[index][NeedsEntry.Length..]);
        }

        return needs;
    }

    /// <summary>Writes one entry of a needs context.</summary>
    /// <param name="name">The job name.</param>
    /// <param name="result">The job result.</param>
    /// <param name="allJobsPassed">The all-jobs-passed output, or an empty string for no outputs.</param>
    /// <returns>The JSON member.</returns>
    private static string Job(string name, string result, string allJobsPassed = "")
    {
        var outputs = allJobsPassed is "" ? string.Empty : $"\"all-jobs-passed\": \"{allJobsPassed}\"";
        return $"\"{name}\": {{ \"result\": \"{result}\", \"outputs\": {{ {outputs} }} }}";
    }

    /// <summary>Writes a needs context.</summary>
    /// <param name="jobs">Its members.</param>
    /// <returns>The JSON object.</returns>
    private static string Needs(params string[] jobs) => $"{{ {string.Join(", ", jobs)} }}";

    /// <summary>
    /// Finds a file under the .github folder, walking up from the workspace, the working directory and this file. A CI
    /// build maps source paths, so the path of this file alone does not find the checkout there.
    /// </summary>
    /// <param name="folder">The folder under .github.</param>
    /// <param name="name">The path under that folder.</param>
    /// <param name="source">The path of this source file, which the compiler supplies.</param>
    /// <returns>The full path.</returns>
    /// <exception cref="FileNotFoundException">No parent folder holds the file.</exception>
    private static string RepositoryFile(string folder, string name, [CallerFilePath] string source = "")
    {
        string?[] starts = [Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"), Directory.GetCurrentDirectory(), Path.GetDirectoryName(source)];
        var relative = Path.Combine(".github", folder, name);
        foreach (var start in starts)
        {
            for (var current = start is { Length: > 0 } ? new DirectoryInfo(start) : null; current is not null; current = current.Parent)
            {
                var path = Path.Combine(current.FullName, relative);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        throw new FileNotFoundException("Could not find the file in this checkout.", relative);
    }

    /// <summary>Runs the jq program of the action over a needs context.</summary>
    /// <param name="needs">The needs context.</param>
    /// <returns>The line that says whether the results pass.</returns>
    private static async Task<string> JudgeAsync(string needs)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var lines = await File.ReadAllLinesAsync(RepositoryFile("actions", Path.Combine("ci-result", "action.yml")), timeout.Token);
        var program = string.Empty;
        foreach (var line in lines)
        {
            if (line.Trim() is ['\'', 'e', 'n', 'v', '.', .. var rest, '\''])
            {
                program = $"env.{new string(rest)}";
            }
        }

        var start = new ProcessStartInfo("jq") { RedirectStandardOutput = true };
        start.ArgumentList.Add("--null-input");
        start.ArgumentList.Add("--raw-output");
        start.ArgumentList.Add(program);
        start.Environment["NEEDS"] = needs;

        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        var status = await process.WaitForExitStatusAsync(timeout.Token);

        await Assert.That(status is { ExitCode: 0, Signal: null }).IsTrue();
        return output.AsSpan()[..output.IndexOf('\n', StringComparison.Ordinal)].TrimEnd().ToString();
    }
}
