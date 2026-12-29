#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs
#:include UnstartedJobs.cs
#:include UnstartedJobsVerdict.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#:property TargetFramework=net11.0
#:package Refit

using System.Globalization;
using Actions.Common.GitHub;
using ActionsCommon;
using static System.Environment;

const int UsageError = 2;

const int PollSeconds = 30;

const int RequestMinutes = 5;

const string Completed = "completed";

if (args is not [var runText, var attemptText, var maximumText, var waitText, var gateText]
    || !long.TryParse(runText, NumberStyles.None, CultureInfo.InvariantCulture, out var run)
    || !int.TryParse(attemptText, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
    || !int.TryParse(maximumText, NumberStyles.None, CultureInfo.InvariantCulture, out var maximum)
    || !int.TryParse(waitText, NumberStyles.None, CultureInfo.InvariantCulture, out var waitMinutes))
{
    GitHubActions.Error("Usage: rerun-unstarted-jobs.cs -- <run id> <run attempt> <maximum attempts> <wait minutes> <gate jobs>");
    return UsageError;
}

var repository = GetEnvironmentVariable("GITHUB_REPOSITORY")
?? throw new InvalidOperationException("GITHUB_REPOSITORY is required.");

var token = GetEnvironmentVariable("GH_TOKEN") ?? throw new InvalidOperationException("GH_TOKEN is required.");

var wait = TimeSpan.FromMinutes(waitMinutes);

using var timeout = new CancellationTokenSource(wait + TimeSpan.FromMinutes(RequestMinutes));

var cancellationToken = timeout.Token;

if (attempt >= maximum)
{
    return await LeaveAsync($"Attempt {attempt} was the last of the {maximum} allowed.", cancellationToken);
}

using var client = GitHubClients.Create(token, TimeProvider.System);

var api = GitHubClients.Api(client);

var gateJobs = gateText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

var verdict = UnstartedJobs.Judge(await api.WorkflowJobsAsync(repository, run, cancellationToken), gateJobs);

if (!verdict.OnlyUnstarted)
{
    return await LeaveAsync(verdict.Detail, cancellationToken);
}

// GitHub needs time to find runners again, and a person may start the run in the meantime.
if (await StartedElsewhereAsync(api, repository, run, attempt, wait, cancellationToken))
{
    return await LeaveAsync("The run was already started again.", cancellationToken);
}

var state = await api.WorkflowRunAsync(repository, run, cancellationToken);

// A run that starts again is the newest in its concurrency group, so it would cancel the run of a later commit.
if (state.HeadBranch is { Length: > 0 } branch
    && await api.NewestWorkflowRunAsync(repository, state.WorkflowId, branch, state.Event, cancellationToken) is { WorkflowRuns: [var newest, ..] }
    && newest.Id != run)
{
    return await LeaveAsync($"A later run of this workflow is on '{branch}'.", cancellationToken);
}

await api.RerunFailedJobsAsync(repository, run, cancellationToken);

var started = string.Create(
    CultureInfo.InvariantCulture,
    $"No runner took {verdict.Detail}. Started them again: attempt {attempt + 1} of {maximum}.");

GitHubActions.Success(started);

await GitHubActions.AppendSummaryAsync($"### {GitHubActions.PassedIcon} Jobs without a runner\n\n{started}\n", cancellationToken);

return 0;

static async Task<int> LeaveAsync(string reason, CancellationToken cancellationToken)
{
    GitHubActions.Skipped($"Not started again: {reason}");
    await GitHubActions.AppendSummaryAsync($"### Jobs without a runner\n\nNot started again: {reason}\n", cancellationToken);
    return 0;
}

static async Task<bool> StartedElsewhereAsync(
    IGitHubApi api,
    string repository,
    long run,
    int attempt,
    TimeSpan wait,
    CancellationToken cancellationToken)
{
    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    waiting.CancelAfter(wait);
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(PollSeconds));
    try
    {
        while (await timer.WaitForNextTickAsync(waiting.Token))
        {
            var state = await api.WorkflowRunAsync(repository, run, waiting.Token);
            if (state.Status is not Completed || state.RunAttempt != attempt)
            {
                return true;
            }
        }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        // The wait ended and nobody started the run.
    }

    return false;
}
