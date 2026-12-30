#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:package Refit
#:include ../actions/codecov-upload/CodecovCommit.cs
#:include ../actions/codecov-upload/CodecovPayload.cs
#:include ../actions/codecov-upload/CodecovUploader.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace ActionsCommon.Tests;

/// <summary>Verifies what the codecov-upload action sends to Codecov, and for which commit.</summary>
public sealed class CodecovUploadTests
{
    /// <summary>The merge commit a pull request run checks out.</summary>
    private const string MergeSha = "1111111111111111111111111111111111111111";

    /// <summary>The newest commit of a pull request's branch.</summary>
    private const string HeadSha = "2222222222222222222222222222222222222222";

    /// <summary>The ref of pull request 524's merge commit.</summary>
    private const string PullRequestRef = "refs/pull/524/merge";

    /// <summary>The number of that pull request.</summary>
    private const int PullRequestNumber = 524;

    /// <summary>The source branch of the pull request.</summary>
    private const string FeatureBranch = "feat/reactiveui-conventions";

    /// <summary>The address of the stand-in upload service.</summary>
    private const string Ingest = "https://ingest.example.test";

    /// <summary>The storage address the stand-in service signs.</summary>
    private const string Storage = "https://storage.example.test/bucket/upload.txt?signature=abc";

    /// <summary>The Codecov page the stand-in service names.</summary>
    private const string CommitPage = "https://app.example.test/commit";

    /// <summary>The repository of the sample uploads.</summary>
    private const string Repository = "reactiveui/CrissCross";

    /// <summary>How many reports and repository files the sample payload holds.</summary>
    private const int SampleCount = 2;

    /// <summary>How many requests an upload makes: one to announce it and one to store it.</summary>
    private const int RequestsOfAnUpload = 2;

    /// <summary>Verifies that a pull request's coverage goes on the newest commit of its branch.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PullRequestReportsOnItsBranchCommit()
    {
        var commit = CodecovCommit.FromGitHub(MergeSha, PullRequestRef, FeatureBranch, HeadSha);

        await Assert.That(commit).IsEqualTo(new(HeadSha, FeatureBranch, PullRequestNumber));
    }

    /// <summary>Verifies that a pull request run that does not know the branch's commit reports on the one it checked out.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PullRequestWithoutABranchCommitReportsOnTheCheckedOutCommit()
    {
        var commit = CodecovCommit.FromGitHub(MergeSha, PullRequestRef, FeatureBranch, string.Empty);

        await Assert.That(commit).IsEqualTo(new(MergeSha, FeatureBranch, PullRequestNumber));
    }

    /// <summary>Verifies the branch a run that is not for a pull request reports on.</summary>
    /// <param name="reference">The ref that started the run.</param>
    /// <param name="branch">The branch expected, or <see langword="null"/> when there is none.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("refs/heads/main", "main")]
    [Arguments("refs/heads/release/7.0", "release/7.0")]
    [Arguments("refs/heads/gh-readonly-queue/release/7.0/pr-524-2222222", "release/7.0")]
    [Arguments("refs/tags/7.0.0", null)]
    public async Task PushReportsOnTheCheckedOutCommit(string reference, string? branch)
    {
        var commit = CodecovCommit.FromGitHub(MergeSha, reference, string.Empty, HeadSha);

        await Assert.That(commit).IsEqualTo(new(MergeSha, branch, null));
    }

    /// <summary>Verifies that the upload endpoint names the repository the way Codecov expects.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task UploadEndpointNamesTheRepository()
    {
        var endpoint = CodecovUploader.UploadEndpoint($"{Ingest}/", Repository);

        await Assert.That(endpoint.AbsoluteUri).IsEqualTo($"{Ingest}/upload/github/reactiveui::::CrissCross/upload-coverage");
    }

    /// <summary>Verifies that the payload lists the repository's files and holds every report, compressed, under a workspace-relative name.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PayloadHoldsEveryReportCompressed()
    {
        var root = Directory.CreateTempSubdirectory("codecov-payload-").FullName;
        try
        {
            var first = await WriteReportAsync(root, "linux", "<coverage line-rate=\"1\" />");
            var second = await WriteReportAsync(root, "windows", "<coverage line-rate=\"0.5\" />");
            string[] repositoryFiles = ["src/App/Program.cs", "README.md"];

            await using var payload = new MemoryStream();
            await CodecovPayload.WriteAsync(payload, root, [first, second], repositoryFiles, CancellationToken.None);

            using var document = JsonDocument.Parse(payload.ToArray());
            var files = document.RootElement.GetProperty("coverage_files");
            var listed = document.RootElement.GetProperty("network_files");

            await Assert.That(document.RootElement.GetProperty("report_fixes").GetProperty("format").GetString()).IsEqualTo("legacy");
            await Assert.That(listed.GetArrayLength()).IsEqualTo(SampleCount);
            await Assert.That(listed[0].GetString()).IsEqualTo(repositoryFiles[0]);
            await Assert.That(listed[1].GetString()).IsEqualTo(repositoryFiles[1]);
            await Assert.That(files.GetArrayLength()).IsEqualTo(SampleCount);
            await Assert.That(files[0].GetProperty("filename").GetString()).IsEqualTo("collected/linux/tests.cobertura.xml");
            await Assert.That(files[0].GetProperty("format").GetString()).IsEqualTo("base64+compressed");
            await Assert.That(await InflateAsync(files[0])).IsEqualTo("<coverage line-rate=\"1\" />");
            await Assert.That(files[1].GetProperty("filename").GetString()).IsEqualTo("collected/windows/tests.cobertura.xml");
            await Assert.That(await InflateAsync(files[1])).IsEqualTo("<coverage line-rate=\"0.5\" />");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Verifies that an upload tells Codecov which commit it is for, then stores the payload where Codecov says.</summary>
    /// <param name="token">The upload token, or empty for an upload without one.</param>
    /// <param name="authorization">The header the token is sent in, or <see langword="null"/> when no header is sent.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("", null)]
    [Arguments("secret", "token secret")]
    public async Task UploadAnnouncesTheCommitThenStoresThePayload(string token, string? authorization)
    {
        var payloadPath = Path.Combine(Directory.CreateTempSubdirectory("codecov-upload-").FullName, "payload.json");
        try
        {
            await File.WriteAllTextAsync(payloadPath, "{\"coverage_files\":[]}");
            var codecov = new CodecovStandIn();
            using var client = CodecovUploader.CreateClient(Ingest, new FileInfo(payloadPath).Length, codecov);

            var page = await CodecovUploader.UploadAsync(
                client,
                new(Repository, new(HeadSha, FeatureBranch, PullRequestNumber), token, "https://github.example.test/run/1", "Build", "Build - sonarcloud"),
                payloadPath,
                CancellationToken.None);

            await Assert.That(page).IsEqualTo(CommitPage);
            await Assert.That(codecov.Requests.Count).IsEqualTo(RequestsOfAnUpload);

            var announce = codecov.Requests[0];
            using var announced = JsonDocument.Parse(announce.Body);
            await Assert.That(announce.Method).IsEqualTo(HttpMethod.Post);
            await Assert.That(announce.Url).IsEqualTo($"{Ingest}/upload/github/reactiveui::::CrissCross/upload-coverage");
            await Assert.That(announce.Authorization).IsEqualTo(authorization);
            await Assert.That(announced.RootElement.GetProperty("commitid").GetString()).IsEqualTo(HeadSha);
            await Assert.That(announced.RootElement.GetProperty("pullid").GetInt32()).IsEqualTo(PullRequestNumber);
            await Assert.That(announced.RootElement.GetProperty("branch").GetString()).IsEqualTo(FeatureBranch);
            await Assert.That(announced.RootElement.GetProperty("code").GetString()).IsEqualTo("default");

            // Codecov drops an upload whose request lacks these two fields, so they are sent even when empty.
            await Assert.That(announced.RootElement.GetProperty("flags").GetArrayLength()).IsEqualTo(0);
            await Assert.That(announced.RootElement.GetProperty("parent_commit_id").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(announced.RootElement.GetProperty("job_code").GetString()).IsEqualTo("Build");
            await Assert.That(announced.RootElement.GetProperty("name").GetString()).IsEqualTo("Build - sonarcloud");
            await Assert.That(announced.RootElement.GetProperty("ci_service").GetString()).IsEqualTo(CodecovUploader.CiService);
            await Assert.That(announced.RootElement.GetProperty("report_payload_bytes").GetInt64()).IsEqualTo(new FileInfo(payloadPath).Length);

            // The storage address is signed for the upload, so the token never goes there.
            var store = codecov.Requests[1];
            await Assert.That(store.Method).IsEqualTo(HttpMethod.Put);
            await Assert.That(store.Url).IsEqualTo(Storage);
            await Assert.That(store.Authorization).IsNull();
            await Assert.That(Encoding.UTF8.GetString(store.Body)).IsEqualTo("{\"coverage_files\":[]}");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(payloadPath)!, recursive: true);
        }
    }

    /// <summary>Writes a sample report under the folder the action collects reports in.</summary>
    /// <param name="root">The workspace folder.</param>
    /// <param name="platform">The platform folder of the report.</param>
    /// <param name="content">The report text.</param>
    /// <returns>The path of the report.</returns>
    private static async Task<string> WriteReportAsync(string root, string platform, string content)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "collected", platform)).FullName;
        var report = Path.Combine(folder, "tests.cobertura.xml");
        await File.WriteAllTextAsync(report, content);
        return report;
    }

    /// <summary>Reads the text of a report back out of the payload.</summary>
    /// <param name="file">The report's entry in the payload.</param>
    /// <returns>The report text.</returns>
    private static async Task<string> InflateAsync(JsonElement file)
    {
        await using var compressed = new MemoryStream(file.GetProperty("data").GetBytesFromBase64());
        await using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    /// <summary>Answers the two requests of an upload the way Codecov does, and keeps what it received.</summary>
    private sealed class CodecovStandIn : HttpMessageHandler
    {
        /// <summary>The name of the header that carries the upload token.</summary>
        private const string Authorization = "Authorization";

        /// <summary>Gets the requests received, in order.</summary>
        internal List<ReceivedRequest> Requests { get; } = [];

        /// <inheritdoc/>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is { } content ? await content.ReadAsByteArrayAsync(cancellationToken) : [];
            var authorization = request.Headers.TryGetValues(Authorization, out var values) ? string.Join(' ', values) : null;
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri, authorization, body));

            if (request.Method != HttpMethod.Post)
            {
                return new(HttpStatusCode.OK);
            }

            var ticket = new StringContent($"{{\"raw_upload_location\":\"{Storage}\",\"url\":\"{CommitPage}\"}}", Encoding.UTF8, "application/json");
            return new(HttpStatusCode.Created) { Content = ticket };
        }
    }

    /// <summary>A request the stand-in service received.</summary>
    /// <param name="Method">The HTTP method.</param>
    /// <param name="Url">The address requested.</param>
    /// <param name="Authorization">The value of the authorization header, or <see langword="null"/> when there was none.</param>
    /// <param name="Body">The request body.</param>
    private sealed record ReceivedRequest(HttpMethod Method, string Url, string? Authorization, byte[] Body);
}
