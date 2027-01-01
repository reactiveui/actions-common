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
using System.Text;

namespace ActionsCommon.Tests;

/// <summary>Verifies which results and jobs the CI result action accepts, by running its jq programs. Needs jq.</summary>
public sealed class CiResultTests
{
    /// <summary>The conclusion of a job that passed.</summary>
    private const string Success = "success";

    /// <summary>The conclusion of a job that failed.</summary>
    private const string Failure = "failure";

    /// <summary>The conclusion of a job that did not run.</summary>
    private const string Skipped = "skipped";

    /// <summary>The conclusion of a cancelled job, which GitHub also gives a job no runner took.</summary>
    private const string Cancelled = "cancelled";

    /// <summary>The result GitHub gives a called workflow when no runner took one of its jobs.</summary>
    private const string Abandoned = "abandoned";

    /// <summary>The line that accepts.</summary>
    private const string Accepted = "passed=true";

    /// <summary>The line that rejects.</summary>
    private const string Rejected = "passed=false";

    /// <summary>A runner that took a job.</summary>
    private const string Runner = "GitHub Actions 1000154097";

    /// <summary>The first macOS job of a called workflow.</summary>
    private const string FirstTry = "build / Build and test on macOS";

    /// <summary>The second macOS try.</summary>
    private const string SecondTry = "build / Build and test on macOS (second try)";

    /// <summary>The job that requires one macOS try to pass.</summary>
    private const string MacResult = "build / macOS result";

    /// <summary>The status of a job that has ended.</summary>
    private const string Completed = "completed";

    /// <summary>The status of a job that is still running.</summary>
    private const string Running = "in_progress";

    /// <summary>The folder of the action, which is also the name of the job that uses it.</summary>
    private const string ActionName = "ci-result";

    /// <summary>A job that is not a macOS try.</summary>
    private const string Linux = "build / Build and test on Linux";

    /// <summary>Verifies which job results pass outright and which need the jobs of the run checked.</summary>
    /// <param name="second">The result of the second job.</param>
    /// <param name="passed">Whether the results pass.</param>
    /// <param name="abandoned">Whether the jobs are checked.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Success, Accepted, "abandoned=false")]
    [Arguments(Skipped, Accepted, "abandoned=false")]
    [Arguments(Failure, Rejected, "abandoned=false")]
    [Arguments(Cancelled, Rejected, "abandoned=false")]
    [Arguments(Abandoned, Rejected, "abandoned=true")]
    public async Task ResultsAreReadFromTheNeedsContext(string second, string passed, string abandoned)
    {
        var lines = await JudgeResultsAsync($$"""["success", "{{second}}"]""");

        await Assert.That(lines[0]).IsEqualTo(passed);
        await Assert.That(lines[1]).IsEqualTo(abandoned);
    }

    /// <summary>Verifies that an abandoned result next to a failure or a cancellation is not checked further.</summary>
    /// <param name="other">The other result.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Failure)]
    [Arguments(Cancelled)]
    public async Task AbandonedNextToAnotherBadResultFails(string other)
    {
        var lines = await JudgeResultsAsync($$"""["abandoned", "{{other}}"]""");

        await Assert.That(lines[1]).IsEqualTo("abandoned=false");
    }

    /// <summary>Verifies that a later try that passed replaces the tries no runner took, while this check still runs.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ReplacedTriesPass() =>
        await Assert.That(await JudgeJobsAsync(
            Untaken(FirstTry),
            Untaken(SecondTry),
            Untaken("build / Build and test on macOS (third try)"),
            Taken("build / Build and test on macOS (fourth try)", Success),
            Taken(MacResult, Success),
            Taken(Linux, Success),
            Job("build / Test on an Android emulator", Completed, Skipped, string.Empty, 0),
            Job(ActionName, Running, string.Empty, Runner, 1))).IsEqualTo(Accepted);

    /// <summary>Verifies that a retry in which no try passed fails.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task EveryTryWithoutARunnerFails() =>
        await Assert.That(await JudgeJobsAsync(
            Untaken(FirstTry),
            Untaken(SecondTry),
            Untaken("build / Build and test on macOS (third try)"),
            Untaken("build / Build and test on macOS (fourth try)"),
            Taken(MacResult, Failure))).IsEqualTo(Rejected);

    /// <summary>Verifies that any other job that did not succeed fails a run whose tries were replaced.</summary>
    /// <param name="conclusion">How the job ended.</param>
    /// <param name="runner">The runner that took it, or an empty string for none.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Failure, Runner)]
    [Arguments(Cancelled, Runner)]
    [Arguments(Cancelled, "")]
    public async Task AnotherBadJobFails(string conclusion, string runner) =>
        await Assert.That(await JudgeJobsAsync(
            Untaken(FirstTry),
            Taken(SecondTry, Success),
            Taken(MacResult, Success),
            Job(Linux, Completed, conclusion, runner, runner.Length is 0 ? 0 : 1))).IsEqualTo(Rejected);

    /// <summary>Verifies that a try a runner took is never excused, as when a person cancels it while it runs.</summary>
    /// <param name="conclusion">How the try ended.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Failure)]
    [Arguments(Cancelled)]
    public async Task TryThatRanAndDidNotPassFails(string conclusion) =>
        await Assert.That(await JudgeJobsAsync(Untaken(FirstTry), Taken(SecondTry, conclusion), Taken(MacResult, Success)))
            .IsEqualTo(Rejected);

    /// <summary>Verifies that a try cancelled while it waited fails when the macOS result job did not pass.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task CancelledRunFails() =>
        await Assert.That(await JudgeJobsAsync(Untaken(FirstTry), Job(MacResult, Completed, Skipped, string.Empty, 0)))
            .IsEqualTo(Rejected);

    /// <summary>Verifies that one called workflow's macOS result does not excuse the tries of another.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task MacResultCoversOnlyItsOwnWorkflow() =>
        await Assert.That(await JudgeJobsAsync(
            Untaken(FirstTry),
            Taken(MacResult, Success),
            Untaken("other / Build and test on macOS"),
            Taken("other / macOS result", Failure))).IsEqualTo(Rejected);

    /// <summary>Verifies that a job of a retried workflow that the list still shows as running is not ignored.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task UnfinishedJobOfARetriedWorkflowFails() =>
        await Assert.That(await JudgeJobsAsync(
            Untaken(FirstTry),
            Taken(MacResult, Success),
            Job(Linux, Running, string.Empty, Runner, 1))).IsEqualTo(Rejected);

    /// <summary>Verifies that an abandoned result fails when no replaced try explains it.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task NoReplacedTryFails() =>
        await Assert.That(await JudgeJobsAsync(Taken(Linux, Success), Taken(MacResult, Success))).IsEqualTo(Rejected);

    /// <summary>Verifies that the pages of a long list are read as one, and that a list with jobs missing fails.</summary>
    /// <param name="total">The number of jobs GitHub says the attempt has.</param>
    /// <param name="expected">The verdict.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(2, Accepted)]
    [Arguments(3, Rejected)]
    public async Task EveryPageIsRead(int total, string expected)
    {
        var pages = $"{Page(total, Untaken(FirstTry))}{Page(total, Taken(MacResult, Success))}";

        await Assert.That((await RunJqAsync(JobsArguments(), pages, null))[0]).IsEqualTo(expected);
    }

    /// <summary>Verifies that an error answer from GitHub instead of a list fails.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ErrorAnswerFails()
    {
        var lines = await RunJqAsync(JobsArguments(), """{"message": "Resource not accessible by integration"}""", null);

        await Assert.That(lines[0]).IsEqualTo(Rejected);
    }

    /// <summary>Writes a job that a runner took.</summary>
    /// <param name="name">The job name.</param>
    /// <param name="conclusion">How it ended.</param>
    /// <returns>The job.</returns>
    private static string Taken(string name, string conclusion) => Job(name, Completed, conclusion, Runner, 1);

    /// <summary>Writes a job that no runner took, as GitHub lists it.</summary>
    /// <param name="name">The job name.</param>
    /// <returns>The job.</returns>
    private static string Untaken(string name) => Job(name, Completed, Cancelled, string.Empty, 0);

    /// <summary>Writes one job of a job list.</summary>
    /// <param name="name">The job name.</param>
    /// <param name="status">Its status.</param>
    /// <param name="conclusion">How it ended.</param>
    /// <param name="runner">Its runner.</param>
    /// <param name="steps">The number of steps it ran.</param>
    /// <returns>The job.</returns>
    private static string Job(string name, string status, string conclusion, string runner, int steps)
    {
        var list = steps is 0 ? string.Empty : "{}";
        return $$"""{"name": "{{name}}", "status": "{{status}}", "conclusion": "{{conclusion}}", "runner_name": "{{runner}}", "steps": [{{list}}]}""";
    }

    /// <summary>Writes one page of a job list.</summary>
    /// <param name="total">The number of jobs in the whole list.</param>
    /// <param name="jobs">The jobs of this page.</param>
    /// <returns>The page.</returns>
    private static string Page(int total, params string[] jobs) =>
        $$"""{"total_count": {{total}}, "jobs": [{{string.Join(',', jobs)}}]}""";

    /// <summary>The arguments that run the job list program as the action does.</summary>
    /// <returns>The arguments.</returns>
    private static string[] JobsArguments() =>
        ["--slurp", "--raw-output", "--from-file", RepositoryFile("actions", Path.Combine(ActionName, "judge-jobs.jq"))];

    /// <summary>Judges a job list of one page.</summary>
    /// <param name="jobs">The jobs.</param>
    /// <returns>The line that says whether the jobs pass.</returns>
    private static async Task<string> JudgeJobsAsync(params string[] jobs) =>
        (await RunJqAsync(JobsArguments(), Page(jobs.Length, jobs), null))[0];

    /// <summary>Runs the program of the action over the results of a needs context.</summary>
    /// <param name="results">The results, as a JSON array.</param>
    /// <returns>The output lines.</returns>
    private static async Task<string[]> JudgeResultsAsync(string results)
    {
        var program = string.Empty;
        foreach (var line in await File.ReadAllLinesAsync(RepositoryFile("actions", Path.Combine(ActionName, "action.yml"))))
        {
            if (line.Trim() is ['\'', 'e', 'n', 'v', '.', .. var rest, '\''])
            {
                program = $"env.{new string(rest)}";
            }
        }

        return await RunJqAsync(["--null-input", "--raw-output", program], string.Empty, results);
    }

    /// <summary>Runs jq.</summary>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="input">Its standard input.</param>
    /// <param name="results">The RESULTS environment variable, if any.</param>
    /// <returns>The output lines.</returns>
    private static async Task<string[]> RunJqAsync(string[] arguments, string input, string? results)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var start = new ProcessStartInfo("jq", arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, StandardInputEncoding = new UTF8Encoding(false) };
        if (results is not null)
        {
            start.Environment["RESULTS"] = results;
        }

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        var status = await process.WaitForExitStatusAsync(timeout.Token);

        await Assert.That(status is { ExitCode: 0, Signal: null }).IsTrue();
        return output.ReplaceLineEndings("\n").Split('\n');
    }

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
}
