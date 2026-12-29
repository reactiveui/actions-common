// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using Actions.Common.GitHub;

namespace ActionsCommon;

/// <summary>Tells a run that only lacked runners from a run in which a job failed.</summary>
internal static class UnstartedJobs
{
    /// <summary>Separates the names of a job from the workflows that call it.</summary>
    private const string CallerSeparator = " / ";

    /// <summary>Judges the jobs of a failed run.</summary>
    /// <param name="page">The jobs of the latest attempt.</param>
    /// <param name="gateJobs">Jobs that only fail because another job did not succeed.</param>
    /// <returns>Whether every job that did not succeed was never taken by a runner, and what to say about the run.</returns>
    internal static UnstartedJobsVerdict Judge(GitHubWorkflowJobs page, string[] gateJobs)
    {
        if (page.TotalCount > page.Jobs.Length)
        {
            return new(false, $"The run has {page.TotalCount} jobs, more than one page lists, so it is left for a person.");
        }

        List<string> unstarted = [];
        foreach (var job in page.Jobs)
        {
            if (job.Conclusion is "success" or "skipped" or "neutral" || IsGate(job.Name, gateJobs))
            {
                continue;
            }

            if (job.RunnerName is { Length: > 0 })
            {
                return new(false, $"'{job.Name}' ran and did not succeed, so the run is left for a person.");
            }

            unstarted.Add(job.Name);
        }

        return unstarted.Count is 0
            ? new(false, "Every job that did not succeed is a gate job, so the run is left for a person.")
            : new(true, string.Join(", ", unstarted));
    }

    /// <summary>Checks whether a job is one of the gate jobs, under its own name or as called by another workflow.</summary>
    /// <param name="name">The job name.</param>
    /// <param name="gateJobs">The gate job names.</param>
    /// <returns>Whether the job is a gate job.</returns>
    private static bool IsGate(string name, string[] gateJobs)
    {
        var separator = name.LastIndexOf(CallerSeparator, StringComparison.Ordinal);
        var ownName = separator < 0 ? name.AsSpan() : name.AsSpan(separator + CallerSeparator.Length);
        foreach (var gate in gateJobs)
        {
            if (ownName.Equals(gate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
