// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Json.Serialization;
using Refit;

namespace ActionsCommon;

/// <summary>Sends coverage to Codecov the way Codecov's own uploader does, without that uploader.</summary>
internal static partial class CodecovUploader
{
    /// <summary>The CI service name Codecov knows GitHub Actions by.</summary>
    internal const string CiService = "github-actions";

    /// <summary>The name Codecov records as the uploader.</summary>
    internal const string UploaderName = "reactiveui-actions-common";

    /// <summary>The report every upload of a commit is added to.</summary>
    private const string DefaultReport = "default";

    /// <summary>The smallest request body the retry handler has to be able to keep.</summary>
    private const int SmallestRetryBuffer = 65_536;

    /// <summary>The Codecov endpoints an upload uses.</summary>
    [Headers($"User-Agent: {UploaderName}")]
    internal interface ICodecovApi
    {
        /// <summary>Tells Codecov about an upload and asks where to store its reports.</summary>
        /// <param name="url">The upload endpoint of the repository.</param>
        /// <param name="authorization">The upload token header, or <see langword="null"/> for an upload without a token.</param>
        /// <param name="request">What the upload is for.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>Where to store the reports.</returns>
        [Post("")]
        Task<CodecovUploadTicket> CreateUploadAsync(
            [Url] Uri url,
            [Header("Authorization")] string? authorization,
            [Body] CodecovUploadRequest request,
            CancellationToken cancellationToken);

        /// <summary>Stores the reports of an upload.</summary>
        /// <param name="url">The storage address Codecov signed for this upload.</param>
        /// <param name="payload">The payload file.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>A task representing the request.</returns>
        [Put("")]
        Task StoreAsync([Url] Uri url, [Body] Stream payload, CancellationToken cancellationToken);
    }

    /// <summary>Builds the upload endpoint of a repository.</summary>
    /// <param name="ingest">The address of Codecov's upload service.</param>
    /// <param name="repository">The owner and repository, separated by a slash.</param>
    /// <returns>The endpoint.</returns>
    internal static Uri UploadEndpoint(string ingest, string repository) =>
        new($"{ingest.TrimEnd('/')}/upload/github/{repository.Replace("/", "::::", StringComparison.Ordinal)}/upload-coverage");

    /// <summary>Creates the client an upload is sent with. It sends a request again after a failure that may pass.</summary>
    /// <param name="ingest">The address of Codecov's upload service.</param>
    /// <param name="payloadBytes">The size of the payload the client will send.</param>
    /// <param name="transport">The transport, or the default HTTP handler.</param>
    /// <returns>The HTTP client.</returns>
    internal static HttpClient CreateClient(string ingest, long payloadBytes, HttpMessageHandler? transport = null)
    {
        // The retry handler keeps a copy of a body it may have to send again, and refuses a body larger than its limit.
        // The limit covers both requests, so it never drops below what the first, small one needs.
        var retryBuffer = (int)Math.Clamp(payloadBytes, SmallestRetryBuffer, Array.MaxLength);
        var retries = new HttpRetryOptions { RetryUnsafeMethods = true, MaxRequestContentBufferSize = retryBuffer };
        var retrying = new HttpRetryHandler(retries) { InnerHandler = transport ?? new HttpClientHandler() };

        // The caller's cancellation token bounds the upload. The client's own 100 second limit would cut a large payload short.
        return new(retrying) { BaseAddress = new(ingest), Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Tells Codecov about the upload, then stores the payload where Codecov says.</summary>
    /// <param name="client">The client from <see cref="CreateClient"/>.</param>
    /// <param name="upload">What is uploaded and where it belongs.</param>
    /// <param name="payloadPath">The payload file.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>The Codecov page of the commit, when Codecov names one.</returns>
    internal static async Task<string?> UploadAsync(HttpClient client, CodecovUpload upload, string payloadPath, CancellationToken cancellationToken)
    {
        var api = RestService.ForGenerated<ICodecovApi>(client, CodecovJson.Default);

        var commit = upload.Commit;
        var payloadBytes = new FileInfo(payloadPath).Length;
        var ticket = await api.CreateUploadAsync(
            UploadEndpoint(client.BaseAddress!.AbsoluteUri, upload.Repository),
            upload.Token.Length > 0 ? $"token {upload.Token}" : null,
            new(CiService, upload.RunUrl, [], [], upload.Workflow, upload.Name, UploaderName, commit.Branch, DefaultReport, commit.Sha, null, commit.PullRequest, payloadBytes, false),
            cancellationToken).ConfigureAwait(false);

        var payload = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (payload.ConfigureAwait(false))
        {
            await api.StoreAsync(new(ticket.RawUploadLocation), payload, cancellationToken).ConfigureAwait(false);
        }

        return ticket.Url;
    }

    /// <summary>Serializes the Codecov contracts without reflection.</summary>
    /// <remarks>
    /// Every field is written, empty or not. Codecov's upload service answers 202 to a request that lacks
    /// <c>flags</c> and <c>parent_commit_id</c>, takes the payload, and then never records the upload.
    /// </remarks>
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(CodecovUploadRequest))]
    [JsonSerializable(typeof(CodecovUploadTicket))]
    internal sealed partial class CodecovJson : JsonSerializerContext;

    /// <summary>What Codecov is told about an upload before it accepts the reports.</summary>
    /// <param name="CiService">The CI service the upload comes from.</param>
    /// <param name="CiUrl">The page of the CI run.</param>
    /// <param name="Env">Environment variables to record with the upload.</param>
    /// <param name="Flags">The flags that group the upload's coverage.</param>
    /// <param name="JobCode">The name of the workflow.</param>
    /// <param name="Name">The name Codecov shows for the upload.</param>
    /// <param name="Version">The version of the uploader.</param>
    /// <param name="Branch">The branch of the commit.</param>
    /// <param name="Code">The report the upload is added to.</param>
    /// <param name="Commit">The commit the coverage is reported on.</param>
    /// <param name="ParentCommitId">The commit to compare with, or <see langword="null"/> to let Codecov find it.</param>
    /// <param name="PullRequest">The pull request number.</param>
    /// <param name="ReportPayloadBytes">The size of the payload that follows.</param>
    /// <param name="FileNotFound">Whether the uploader found no reports.</param>
    internal sealed record CodecovUploadRequest(
        string CiService,
        string? CiUrl,
        Dictionary<string, string> Env,
        string[] Flags,
        string? JobCode,
        string? Name,
        string Version,
        string? Branch,
        string Code,
        [property: JsonPropertyName("commitid")] string Commit,
        string? ParentCommitId,
        [property: JsonPropertyName("pullid")] int? PullRequest,
        long ReportPayloadBytes,
        bool FileNotFound);

    /// <summary>Codecov's answer to an upload request.</summary>
    /// <param name="RawUploadLocation">The signed storage address the payload is sent to.</param>
    /// <param name="Url">The Codecov page of the commit.</param>
    internal sealed record CodecovUploadTicket(string RawUploadLocation, string? Url);

    /// <summary>What is uploaded and where it belongs.</summary>
    /// <param name="Repository">The owner and repository, separated by a slash.</param>
    /// <param name="Commit">The commit the coverage is reported on.</param>
    /// <param name="Token">The upload token, or empty for an upload without one.</param>
    /// <param name="RunUrl">The page of the CI run.</param>
    /// <param name="Workflow">The name of the workflow.</param>
    /// <param name="Name">The name Codecov shows for the upload.</param>
    internal sealed record CodecovUpload(string Repository, CodecovCommit Commit, string Token, string? RunUrl, string? Workflow, string? Name);
}
