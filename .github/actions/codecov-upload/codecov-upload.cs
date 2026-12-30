#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs
#:include CodecovCommit.cs
#:include CodecovPayload.cs
#:include CodecovUploader.cs

#:property TargetFramework=net11.0
#:package Refit

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using ActionsCommon;
using Refit;
using static System.Environment;

const int UsageError = 2;

const int UploadMinutes = 20;

const string Ingest = "https://ingest.codecov.io";

if (args is not [var coverageFolder, var pullRequestHeadSha])
{
    GitHubActions.Error("Usage: codecov-upload.cs -- <coverage folder> <pull request head SHA or empty>");
    return UsageError;
}

if (GetEnvironmentVariable("GITHUB_REPOSITORY") is not { Length: > 0 } repository
    || GetEnvironmentVariable("GITHUB_SHA") is not { Length: > 0 } sha)
{
    GitHubActions.Error("GITHUB_REPOSITORY and GITHUB_SHA are required.");
    return UsageError;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());

if (!Directory.Exists(coverageFolder))
{
    GitHubActions.Error($"Coverage folder '{coverageFolder}' does not exist.");
    return 1;
}

var reports = Directory.GetFiles(coverageFolder, "*.cobertura.xml", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });

Array.Sort(reports, StringComparer.Ordinal);

if (reports.Length == 0)
{
    GitHubActions.Error($"No Cobertura reports found under '{coverageFolder}'.");
    return 1;
}

GitHubActions.Info($"Found {reports.Length} Cobertura reports under '{coverageFolder}'.");

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(UploadMinutes));

var cancellationToken = timeout.Token;

var commit = CodecovCommit.FromGitHub(
    sha,
    GetEnvironmentVariable("GITHUB_REF") ?? string.Empty,
    GetEnvironmentVariable("GITHUB_HEAD_REF") ?? string.Empty,
    pullRequestHeadSha);

var payloadPath = Path.Combine(GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), $"codecov-payload-{Guid.NewGuid():N}.json");

string? page = null;

string? refusal = null;

try
{
    var payload = new FileStream(payloadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
    await using (payload.ConfigureAwait(false))
    {
        await CodecovPayload.WriteAsync(
            payload,
            Directory.GetCurrentDirectory(),
            reports,
            await RepositoryFilesAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    var payloadBytes = new FileInfo(payloadPath).Length;

    GitHubActions.Info($"Sending {payloadBytes:N0} bytes for commit {commit.Sha} to Codecov.");

    using var client = CodecovUploader.CreateClient(Ingest, payloadBytes);

    var workflow = GetEnvironmentVariable("GITHUB_WORKFLOW");

    // A secret saved with a trailing newline is not a valid HTTP header value.
    var token = (GetEnvironmentVariable("CODECOV_TOKEN") ?? string.Empty).Trim();

    page = await CodecovUploader.UploadAsync(
        client,
        new(repository, commit, token, RunUrl(repository), workflow, $"{workflow} - {GetEnvironmentVariable("GITHUB_JOB")}"),
        payloadPath,
        cancellationToken).ConfigureAwait(false);
}
catch (ApiException exception)
{
    refusal = $"{(int)exception.StatusCode} {exception.ReasonPhrase}: {exception.Content}";
}
catch (HttpRequestException exception)
{
    refusal = exception.Message;
}
finally
{
    File.Delete(payloadPath);
}

var uploaded = refusal is null;

if (uploaded)
{
    GitHubActions.Success($"Codecov queued {reports.Length} coverage reports for processing. Results: {page ?? $"https://app.codecov.io/gh/{repository}"}");
}
else
{
    GitHubActions.Error($"Codecov did not take the upload. {refusal}", "Codecov");
}

var outcome = uploaded ? "uploaded" : "upload failed for";

await GitHubActions.AppendSummaryAsync(
    $"### {GitHubActions.StatusIcon(uploaded)} Codecov: {outcome} {reports.Length} coverage report(s)\n\n[Open the Codecov dashboard](https://app.codecov.io/gh/{repository}).\n\n",
    cancellationToken).ConfigureAwait(false);

return uploaded ? 0 : 1;

// Names the page of this run, which Codecov links the upload to.
static string? RunUrl(string repository) =>
    GetEnvironmentVariable("GITHUB_SERVER_URL") is { Length: > 0 } server && GetEnvironmentVariable("GITHUB_RUN_ID") is { Length: > 0 } run
        ? $"{server}/{repository}/actions/runs/{run}"
        : null;

// Lists the files git tracks. Codecov matches the paths inside the reports against this list.
static async Task<string[]> RepositoryFilesAsync(CancellationToken cancellationToken)
{
    var listing = await Process.RunAndCaptureTextAsync("git", ["ls-files", "-z"], cancellationToken: cancellationToken).ConfigureAwait(false);
    if (listing.ExitStatus.ExitCode == 0)
    {
        return listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    GitHubActions.Warning("git could not list the files of the repository, so Codecov has to match report paths by itself.");
    return [];
}
