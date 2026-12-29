#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:include ../../scripts/github/GitHubWorkflowJob.cs
#:include ../../scripts/github/GitHubWorkflowJobs.cs
#:include ../actions/rerun-unstarted-jobs/UnstartedJobs.cs
#:include ../actions/rerun-unstarted-jobs/UnstartedJobsVerdict.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using Actions.Common.GitHub;

namespace ActionsCommon.Tests;

/// <summary>Verifies which failed runs are started again because their jobs got no runner.</summary>
public sealed class UnstartedJobsTests
{
    /// <summary>The result of a job that passed.</summary>
    private const string Success = "success";

    /// <summary>The result of a job that failed.</summary>
    private const string Failure = "failure";

    /// <summary>The result of a job GitHub cancelled.</summary>
    private const string Cancelled = "cancelled";

    /// <summary>A runner that took a job.</summary>
    private const string Runner = "GitHub Actions 1000150741";

    /// <summary>A job that waited for a macOS runner.</summary>
    private const string MacJob = "build / Build and test on macOS";

    /// <summary>The job that fails when another job did not succeed.</summary>
    private const string GateJob = "ci-result";

    /// <summary>The gate jobs of the sample runs.</summary>
    private static readonly string[] GateJobs = [GateJob];

    /// <summary>Verifies that a run whose only unsuccessful jobs got no runner is started again, and names them.</summary>
    /// <param name="runnerName">What GitHub reports as the runner of a job no runner took.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("")]
    [Arguments(null)]
    public async Task RunThatOnlyLackedRunnersIsStartedAgain(string? runnerName)
    {
        var verdict = UnstartedJobs.Judge(
            Page(
                new("build / Build and test on Linux", Success, Runner),
                new(MacJob, Cancelled, runnerName),
                new("build / Build the example apps on macOS", Cancelled, runnerName),
                new("build / Publish", "skipped", string.Empty),
                new(GateJob, Failure, Runner)),
            GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsTrue();
        await Assert.That(verdict.Detail).IsEqualTo($"{MacJob}, build / Build the example apps on macOS");
    }

    /// <summary>Verifies that a job that ran and failed leaves the run for a person, even when another job got no runner.</summary>
    /// <param name="conclusion">How the job that ran ended.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(Failure)]
    [Arguments(Cancelled)]
    [Arguments("timed_out")]
    public async Task JobThatRanAndDidNotSucceedLeavesTheRun(string conclusion)
    {
        const string SonarJob = "build / SonarCloud analysis and coverage report";

        var verdict = UnstartedJobs.Judge(
            Page(new(MacJob, Cancelled, string.Empty), new(SonarJob, conclusion, Runner), new(GateJob, Failure, Runner)),
            GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsFalse();
        await Assert.That(verdict.Detail).Contains(SonarJob);
    }

    /// <summary>Verifies that a run in which only the gate job failed is left for a person.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task RunWithOnlyAFailedGateIsLeft()
    {
        var verdict = UnstartedJobs.Judge(Page(new(MacJob, Success, Runner), new(GateJob, Failure, Runner)), GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsFalse();
    }

    /// <summary>Verifies that a gate job is found under the workflow that calls it, whatever its letter case.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task GateJobIsFoundUnderItsCaller()
    {
        var verdict = UnstartedJobs.Judge(
            Page(new(MacJob, Cancelled, string.Empty), new("build / CI-Result", Failure, Runner)),
            GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsTrue();
    }

    /// <summary>Verifies that a job whose name only ends like a gate job is not taken for one.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task JobThatOnlyEndsLikeAGateIsNotAGate()
    {
        var verdict = UnstartedJobs.Judge(
            Page(new(MacJob, Cancelled, string.Empty), new("publish-ci-result", Failure, Runner)),
            GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsFalse();
    }

    /// <summary>Verifies that a run with more jobs than the page lists is left, because an unlisted job may have failed.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task RunWithUnlistedJobsIsLeft()
    {
        GitHubWorkflowJob[] jobs = [new(MacJob, Cancelled, string.Empty)];

        var verdict = UnstartedJobs.Judge(new(jobs.Length + 1, jobs), GateJobs);

        await Assert.That(verdict.OnlyUnstarted).IsFalse();
    }

    /// <summary>Makes a page that lists every job of a run.</summary>
    /// <param name="jobs">The jobs.</param>
    /// <returns>The page.</returns>
    private static GitHubWorkflowJobs Page(params GitHubWorkflowJob[] jobs) => new(jobs.Length, jobs);
}
