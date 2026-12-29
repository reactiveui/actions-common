// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace Actions.Common.GitHub;

/// <summary>The state of a workflow run.</summary>
/// <param name="Id">The run.</param>
/// <param name="Status">Whether the run is queued, in progress or completed.</param>
/// <param name="RunAttempt">How many times the run has been started.</param>
/// <param name="WorkflowId">The workflow the run belongs to.</param>
/// <param name="HeadBranch">The branch or tag the run is for, when it has one.</param>
/// <param name="Event">The event that started the run.</param>
internal sealed record GitHubWorkflowRun(long Id, string Status, int RunAttempt, long WorkflowId, string? HeadBranch, string Event);
