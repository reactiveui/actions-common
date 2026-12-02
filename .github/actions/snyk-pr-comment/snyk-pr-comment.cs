#!/usr/bin/env dotnet run
// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#:property TargetFramework=net11.0
#:package Refit@17.0.0

using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Actions.Common.GitHub;
using static System.Environment;

const string Marker = "<!-- reactiveui:snyk-pr-summary -->";

const int PageSize = 100;

const int CommentTimeoutMinutes = 3;

const int CommitLength = 40;

const int ShortCommitLength = 7;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(CommentTimeoutMinutes));

var cancellationToken = timeout.Token;

var root = Path.Combine(CurrentDirectory, "snyk-pr-comments");

var scans = Path.Combine(root, "snyk-pr-report-scans");

// Download Artifact extracts a single matched artifact directly into the destination.
if (!Directory.Exists(scans))
{
    scans = root;
}

var container = Path.Combine(root, "snyk-pr-report-container", "container.md");

if (!Directory.Exists(scans) && !File.Exists(container))
{
    Console.WriteLine("No Snyk results to post for this run.");
    return;
}

var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") ?? throw new InvalidOperationException("GITHUB_REPOSITORY is required.");

var token = GetEnvironmentVariable("GITHUB_TOKEN") ?? throw new InvalidOperationException("GITHUB_TOKEN is required.");

var run = GetEnvironmentVariable("GITHUB_RUN_ID") ?? throw new InvalidOperationException("GITHUB_RUN_ID is required.");

var server = GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";

var headCommit = GetEnvironmentVariable("SNYK_PR_HEAD");

if (!int.TryParse(GetEnvironmentVariable("SNYK_PR_NUMBER"), CultureInfo.InvariantCulture, out var number) || number <= 0
    || headCommit is not { Length: CommitLength })
{
    throw new InvalidOperationException("Expected a pull request number and head commit SHA.");
}

foreach (var character in headCommit)
{
    if (!char.IsAsciiHexDigitLower(character))
    {
        throw new InvalidOperationException("Expected a hexadecimal head commit SHA.");
    }
}

var summary = new StringBuilder()
    .AppendLine(Marker)
    .AppendLine("### Snyk security scan")
    .AppendLine()
    .AppendLine($"Commit [`{headCommit[..ShortCommitLength]}`]({server}/{repository}/commit/{headCommit}) · [Workflow logs]({server}/{repository}/actions/runs/{run})")
    .AppendLine();

var hasReport = false;

foreach (var (mode, title) in new (string, string)[]
{
    ("nuget", "NuGet vulnerabilities and licenses"), ("code", "Source code"), ("secrets", "Hardcoded secrets"),
    ("iac", "Infrastructure as code"), ("container", "Container image"),
})
{
    var path = mode is "container" && File.Exists(container) ? container : Path.Combine(scans, $"{mode}.md");
    if (File.Exists(path))
    {
        hasReport = true;
        _ = summary.AppendLine(await File.ReadAllTextAsync(path, cancellationToken));
    }
    else
    {
        _ = summary.AppendLine($"<details>\n<summary>🟠 No result · {title}</summary>\n\nNo scan result was recorded. See the workflow logs.\n\n</details>\n");
    }
}

if (!hasReport)
{
    Console.WriteLine("No Snyk results to post for this run.");
    return;
}

using var client = GitHubClients.Create(token, TimeProvider.System);

var issue = $"repos/{repository}/issues/{number}";

var commentId = await FindCommentAsync(client, issue, cancellationToken);

// Runs finish out of order when commits are pushed before a scan finishes.
using var pull = await ReadAsync(client, $"repos/{repository}/pulls/{number}", cancellationToken);

if (pull.RootElement.GetProperty("state").GetString() is not "open"
    || !string.Equals(pull.RootElement.GetProperty("head").GetProperty("sha").GetString(), headCommit, StringComparison.Ordinal))
{
    Console.WriteLine("The pull request is closed or has a newer commit. Leaving the comment unchanged.");
    return;
}

using var request = new HttpRequestMessage(
    commentId.HasValue ? HttpMethod.Patch : HttpMethod.Post,
    new Uri(commentId is { } existingId ? $"repos/{repository}/issues/comments/{existingId}" : $"{issue}/comments", UriKind.Relative));

request.Content = JsonContent.Create(new(summary.ToString()), GitHubJson.Default.GitHubComment);

using var response = await client.SendAsync(request, cancellationToken);

_ = response.EnsureSuccessStatusCode();

Console.WriteLine(commentId.HasValue ? "Updated the Snyk comment." : "Posted the Snyk comment.");

static async Task<long?> FindCommentAsync(HttpClient client, string issue, CancellationToken cancellationToken)
{
    var page = 1;
    while (true)
    {
        using var comments = await ReadAsync(client, $"{issue}/comments?per_page={PageSize}&page={page}", cancellationToken);
        foreach (var comment in comments.RootElement.EnumerateArray())
        {
            var author = comment.GetProperty("user");
            if (author.ValueKind is JsonValueKind.Object && author.GetProperty("login").GetString() is "github-actions[bot]"
                && comment.GetProperty("body").GetString()?.StartsWith(Marker, StringComparison.Ordinal) is true)
            {
                return comment.GetProperty("id").GetInt64();
            }
        }

        if (comments.RootElement.GetArrayLength() < PageSize)
        {
            return null;
        }

        page++;
    }
}

static async Task<JsonDocument> ReadAsync(HttpClient client, string resource, CancellationToken cancellationToken)
{
    using var response = await client.GetAsync(new Uri(resource, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    _ = response.EnsureSuccessStatusCode();
    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
    return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
}
