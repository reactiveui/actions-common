// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace Actions.Common.GitHub;

/// <summary>One page of the jobs of a workflow run.</summary>
/// <param name="TotalCount">The number of jobs in the run, which can be more than the page holds.</param>
/// <param name="Jobs">The jobs on the page.</param>
internal sealed record GitHubWorkflowJobs(int TotalCount, GitHubWorkflowJob[] Jobs);
