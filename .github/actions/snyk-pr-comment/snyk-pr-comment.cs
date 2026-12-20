#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:package Refit
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using ActionsCommon;
using Refit;
using static System.Environment;

const string Marker = "<!-- reactiveui:snyk-pr-summary -->";

const int PageSize = 100;

const int CommentTimeoutMinutes = 3;

const int CommitLength = 40;

const int ShortCommitLength = 7;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(CommentTimeoutMinutes));

var cancellationToken = timeout.Token;

var root = Path.Combine(CurrentDirectory, "snyk-pr-comments");

if (!Directory.Exists(root))
{
    GitHubActions.Notice("No Snyk results to post for this run.");
    return 0;
}

var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") ?? throw new InvalidOperationException("GITHUB_REPOSITORY is required.");

var token = GetEnvironmentVariable("GITHUB_TOKEN") ?? throw new InvalidOperationException("GITHUB_TOKEN is required.");

var run = GetEnvironmentVariable("GITHUB_RUN_ID") ?? throw new InvalidOperationException("GITHUB_RUN_ID is required.");

var server = GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";

var headCommit = GetEnvironmentVariable("SNYK_PR_HEAD");

if (!int.TryParse(GetEnvironmentVariable("SNYK_PR_NUMBER"), CultureInfo.InvariantCulture, out var number) || number <= 0
    || headCommit is not { Length: CommitLength })
{
    GitHubActions.Error("Expected a pull request number and head commit SHA.");
    return 1;
}

if (!Program.IsLowerHex(headCommit))
{
    GitHubActions.Error("Expected a hexadecimal head commit SHA.");
    return 1;
}

var summary = new StringBuilder()
    .AppendLine(Marker)
    .AppendLine("### Snyk security scan")
    .AppendLine()
    .AppendLine(CultureInfo.InvariantCulture, $"Commit [`{headCommit[..ShortCommitLength]}`]({server}/{repository}/commit/{headCommit}) · [Workflow logs]({server}/{repository}/actions/runs/{run})")
    .AppendLine();

var hasReport = false;

foreach (var (mode, title) in new (string, string)[]
{
    ("nuget", "NuGet vulnerabilities and licenses"), ("code", "Source code"), ("secrets", "Hardcoded secrets"),
    ("iac", "Infrastructure as code"), ("container", "Container image"),
})
{
    // Each scan group uploads its own snyk-pr-report-<group> artifact, and Download Artifact extracts each
    // one into its own folder, or straight into the destination when only one matched.
    using var matches = Directory.EnumerateFiles(root, $"{mode}.md", SearchOption.AllDirectories).GetEnumerator();
    if (matches.MoveNext())
    {
        var path = matches.Current;
        hasReport = true;
        _ = summary.AppendLine(await File.ReadAllTextAsync(path, cancellationToken));
    }
    else
    {
        _ = summary.AppendLine(CultureInfo.InvariantCulture, $"<details>\n<summary>🟠 No result · {title}</summary>\n\nNo scan result was recorded. See the workflow logs.\n\n</details>\n");
    }
}

if (!hasReport)
{
    GitHubActions.Notice("No Snyk results to post for this run.");
    return 0;
}

GitHubActions.Step($"Updating Snyk scan summary on pull request #{number}...");

var api = CreateGitHubApi(token);

var commentId = await FindCommentAsync(api, repository, number, cancellationToken);

// Runs finish out of order when commits are pushed before a scan finishes.
var pull = await api.PullRequestAsync(repository, number, cancellationToken);

if (pull.State is not "open" || !string.Equals(pull.Head.Sha, headCommit, StringComparison.Ordinal))
{
    GitHubActions.Notice("The pull request is closed or has a newer commit. Leaving the comment unchanged.");
    return 0;
}

var body = new GitHubComment(summary.ToString());

if (commentId is { } existingId)
{
    await api.EditCommentAsync(repository, existingId, body, cancellationToken);
    GitHubActions.Success("Updated the Snyk comment.");
}
else
{
    await api.CommentAsync(repository, number, body, cancellationToken);
    GitHubActions.Success("Posted the Snyk comment.");
}

return 0;

static async Task<long?> FindCommentAsync(IGitHubApi api, string repository, int number, CancellationToken cancellationToken)
{
    var page = 1;
    while (true)
    {
        var comments = await api.CommentsAsync(repository, number, page, cancellationToken);
        page++;
        foreach (var comment in comments)
        {
            if (comment.User?.Login is "github-actions[bot]" && comment.Body?.StartsWith(Marker, StringComparison.Ordinal) is true)
            {
                return comment.Id;
            }
        }

        if (comments.Count < PageSize)
        {
            return null;
        }
    }
}

/// <summary>Posts or updates one comment with the current pull request's Snyk scan results.</summary>
internal static partial class Program
{
    /// <summary>The GitHub endpoints the comment uses.</summary>
    [Headers("Authorization: Bearer", "User-Agent: reactiveui-actions-common", "Accept: application/vnd.github+json", "X-GitHub-Api-Version: 2022-11-28")]
    internal interface IGitHubApi
    {
        /// <summary>Reads one page of a pull request's comments.</summary>
        /// <param name="repository">The owner and repository.</param>
        /// <param name="number">The pull request number.</param>
        /// <param name="page">The 1-based page number.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The comments on the page.</returns>
        [Get("/repos/{**repository}/issues/{number}/comments?per_page=100&page={page}")]
        Task<List<GitHubIssueComment>> CommentsAsync(string repository, int number, int page, CancellationToken cancellationToken);

        /// <summary>Posts a comment on a pull request.</summary>
        /// <param name="repository">The owner and repository.</param>
        /// <param name="number">The pull request number.</param>
        /// <param name="comment">The comment body.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>A task representing the request.</returns>
        [Post("/repos/{**repository}/issues/{number}/comments")]
        Task CommentAsync(string repository, int number, [Body] GitHubComment comment, CancellationToken cancellationToken);

        /// <summary>Replaces the body of an existing comment.</summary>
        /// <param name="repository">The owner and repository.</param>
        /// <param name="id">The comment identifier.</param>
        /// <param name="comment">The new comment body.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>A task representing the request.</returns>
        [Patch("/repos/{**repository}/issues/comments/{id}")]
        Task EditCommentAsync(string repository, long id, [Body] GitHubComment comment, CancellationToken cancellationToken);

        /// <summary>Reads a pull request's state and head commit.</summary>
        /// <param name="repository">The owner and repository.</param>
        /// <param name="number">The pull request number.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The pull request.</returns>
        [Get("/repos/{**repository}/pulls/{number}")]
        Task<GitHubPullRequest> PullRequestAsync(string repository, int number, CancellationToken cancellationToken);
    }

    /// <summary>Checks that every character is a lowercase hexadecimal digit.</summary>
    /// <param name="value">The commit SHA string.</param>
    /// <returns><c>true</c> when every character is <c>0-9</c> or <c>a-f</c>.</returns>
    internal static bool IsLowerHex(string value)
    {
        foreach (var character in value)
        {
            if (!char.IsAsciiHexDigitLower(character))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Creates a GitHub API client that retries with GitHub's rate-limit headers.</summary>
    /// <param name="token">The GitHub token.</param>
    /// <returns>The generated GitHub client.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IGitHubApi CreateGitHubApi(string token) =>
        RestService.ForGenerated<IGitHubApi>(
            GetEnvironmentVariable("GITHUB_API_URL") ?? "https://api.github.com",
            GitHubJson.Default,
            new RefitSettings
            {
                AuthorizationHeaderValueGetter = (_, _) => ValueTask.FromResult(token),
                HttpMessageHandlerFactory = static () => new HttpRetryHandler(new() { DelayProvider = RetryDelayProviders.GitHub }) { InnerHandler = new HttpClientHandler() },
            });

    /// <summary>Serializes the GitHub API contracts without reflection.</summary>
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(GitHubComment))]
    [JsonSerializable(typeof(List<GitHubIssueComment>))]
    [JsonSerializable(typeof(GitHubPullRequest))]
    internal sealed partial class GitHubJson : JsonSerializerContext;

    /// <summary>A comment request.</summary>
    /// <param name="Body">The comment Markdown.</param>
    internal sealed record GitHubComment(string Body);

    /// <summary>An existing comment on a pull request.</summary>
    /// <param name="Id">The comment identifier.</param>
    /// <param name="User">The author, or null for a deleted account.</param>
    /// <param name="Body">The comment Markdown.</param>
    internal sealed record GitHubIssueComment(long Id, GitHubUser? User, string? Body);

    /// <summary>A GitHub account.</summary>
    /// <param name="Login">The account name.</param>
    internal sealed record GitHubUser(string Login);

    /// <summary>A pull request's state and head commit.</summary>
    /// <param name="State">The state, open or closed.</param>
    /// <param name="Head">The head branch commit.</param>
    internal sealed record GitHubPullRequest(string State, GitHubCommitReference Head);

    /// <summary>A branch tip.</summary>
    /// <param name="Sha">The commit SHA.</param>
    internal sealed record GitHubCommitReference(string Sha);
}
