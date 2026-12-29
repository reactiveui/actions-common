// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace ActionsCommon;

/// <summary>What the jobs of a failed run say about it.</summary>
/// <param name="OnlyUnstarted">Whether every job that did not succeed was never taken by a runner.</param>
/// <param name="Detail">The names of those jobs, or why the run is left alone.</param>
internal sealed record UnstartedJobsVerdict(bool OnlyUnstarted, string Detail);
