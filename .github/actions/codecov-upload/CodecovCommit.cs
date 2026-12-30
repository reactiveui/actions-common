// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;

namespace ActionsCommon;

/// <summary>The commit a coverage upload reports on.</summary>
/// <param name="Sha">The commit SHA.</param>
/// <param name="Branch">The branch of the commit, when the run has one.</param>
/// <param name="PullRequest">The pull request number, when the run is for one.</param>
internal sealed record CodecovCommit(string Sha, string? Branch, int? PullRequest)
{
    /// <summary>Starts the ref of a branch.</summary>
    private const string BranchPrefix = "refs/heads/";

    /// <summary>Starts the ref of a pull request.</summary>
    private const string PullRequestPrefix = "refs/pull/";

    /// <summary>Ends the ref of a pull request's merge commit.</summary>
    private const string MergeSuffix = "/merge";

    /// <summary>Starts the branch GitHub creates for a merge queue entry.</summary>
    private const string MergeQueuePrefix = "gh-readonly-queue/";

    /// <summary>Works out the commit from what GitHub Actions says about the run.</summary>
    /// <param name="sha">The commit the run checked out (<c>GITHUB_SHA</c>).</param>
    /// <param name="reference">The ref that started the run (<c>GITHUB_REF</c>).</param>
    /// <param name="headReference">The source branch of a pull request (<c>GITHUB_HEAD_REF</c>), or empty.</param>
    /// <param name="pullRequestHeadSha">The newest commit of the pull request's branch, or empty.</param>
    /// <returns>The commit, branch and pull request the coverage belongs to.</returns>
    internal static CodecovCommit FromGitHub(string sha, string reference, string headReference, string pullRequestHeadSha)
    {
        var pullRequest = PullRequestOf(reference, headReference);

        // A pull request run checks out a merge commit that exists nowhere else, so the coverage goes on the branch's commit.
        var commit = pullRequest is not null && pullRequestHeadSha.Length > 0 ? pullRequestHeadSha : sha;
        return new(commit, BranchOf(reference, headReference), pullRequest);
    }

    /// <summary>Reads the pull request number from the ref of its merge commit.</summary>
    /// <param name="reference">The ref that started the run.</param>
    /// <param name="headReference">The source branch of a pull request, or empty.</param>
    /// <returns>The number, or <see langword="null"/> when the run is not for a pull request.</returns>
    private static int? PullRequestOf(string reference, string headReference)
    {
        if (headReference.Length == 0
            || !reference.StartsWith(PullRequestPrefix, StringComparison.Ordinal)
            || !reference.EndsWith(MergeSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        var number = reference.AsSpan(PullRequestPrefix.Length..^MergeSuffix.Length);
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var pullRequest) ? pullRequest : null;
    }

    /// <summary>Names the branch the coverage belongs to.</summary>
    /// <param name="reference">The ref that started the run.</param>
    /// <param name="headReference">The source branch of a pull request, or empty.</param>
    /// <returns>The branch, or <see langword="null"/> when the run is for a tag.</returns>
    private static string? BranchOf(string reference, string headReference)
    {
        var pushed = reference.StartsWith(BranchPrefix, StringComparison.Ordinal) ? reference[BranchPrefix.Length..] : string.Empty;
        var branch = headReference.Length > 0 ? headReference : pushed;

        if (branch.Length == 0)
        {
            return null;
        }

        if (!branch.StartsWith(MergeQueuePrefix, StringComparison.Ordinal))
        {
            return branch;
        }

        // A merge queue branch is gh-readonly-queue/<target branch>/pr-<number>-<sha>.
        var entry = branch.AsSpan().LastIndexOf('/');
        return entry > MergeQueuePrefix.Length ? branch[MergeQueuePrefix.Length..entry] : branch;
    }
}
