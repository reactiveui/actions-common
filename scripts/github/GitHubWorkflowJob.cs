// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace Actions.Common.GitHub;

/// <summary>How one job of a workflow run ended.</summary>
/// <param name="Name">The job name, with the names of the workflows that call it.</param>
/// <param name="Conclusion">The result, or null while the job runs.</param>
/// <param name="RunnerName">The runner that took the job. It is empty or null for a job no runner took.</param>
internal sealed record GitHubWorkflowJob(string Name, string? Conclusion, string? RunnerName);
