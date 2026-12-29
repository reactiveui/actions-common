// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace Actions.Common.GitHub;

/// <summary>One page of the runs of a workflow, newest first.</summary>
/// <param name="WorkflowRuns">The runs on the page.</param>
internal sealed record GitHubWorkflowRuns(GitHubWorkflowRun[] WorkflowRuns);
