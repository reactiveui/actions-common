#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

#:package Refit

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Security.Cryptography;
using ActionsCommon;
using Refit;
using static System.Environment;

if (args is not [var coverageFolder, var cliUrl, var cliPath])
{
    GitHubActions.Error("Expected the coverage folder, Codecov CLI URL and Codecov CLI path arguments.");
    return Program.UsageError;
}

if (!await Program.DownloadCliAsync(new(cliUrl), cliPath).ConfigureAwait(false))
{
    return 1;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());

if (!Directory.Exists(coverageFolder))
{
    GitHubActions.Error($"Coverage folder '{coverageFolder}' does not exist.");
    return 1;
}

var reports = Directory.GetFiles(coverageFolder, "*.cobertura.xml", Program.Recursive);

Array.Sort(reports, StringComparer.Ordinal);

if (reports.Length == 0)
{
    GitHubActions.Warning($"No Cobertura reports found under '{coverageFolder}'.");
}
else
{
    GitHubActions.Info($"Found {reports.Length} Cobertura reports under '{coverageFolder}'.");
}

// A secret saved with a trailing newline is not a valid HTTP header value, so the CLI rejects it.
if (GetEnvironmentVariable(Program.TokenVariable) is { } token)
{
    SetEnvironmentVariable(Program.TokenVariable, token.Trim());
}

List<string> arguments = ["upload-coverage"];

foreach (var report in reports)
{
    arguments.Add("--file");
    arguments.Add(report);
}

var uploadExit = await GitHubActions.RunGroupAsync("Upload coverage to Codecov", cliPath, [.. arguments]).ConfigureAwait(false);

var outcome = uploadExit is 0 ? "uploaded" : $"upload failed (exit {uploadExit}) for";

var dashboard = GetEnvironmentVariable("GITHUB_REPOSITORY") is { Length: > 0 } repository
    ? $"[Open the Codecov dashboard](https://app.codecov.io/gh/{repository}).\n\n"
    : string.Empty;

await GitHubActions.AppendSummaryAsync(
    $"### {GitHubActions.StatusIcon(uploadExit is 0)} Codecov: {outcome} {reports.Length} coverage report(s)\n\n{dashboard}").ConfigureAwait(false);

return uploadExit;

/// <summary>Downloads Codecov's standalone CLI and uploads every Cobertura coverage report under a folder.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    internal const int UsageError = 2;

    /// <summary>The environment variable the Codecov CLI reads its upload token from.</summary>
    internal const string TokenVariable = "CODECOV_TOKEN";

    /// <summary>The Unix mode of the CLI: rwxr-xr-x.</summary>
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>Downloads the CLI and its checksum.</summary>
    [Headers("User-Agent: reactiveui-actions-common")]
    internal interface IDownloadApi
    {
        /// <summary>Opens a download as a stream.</summary>
        /// <param name="url">The absolute URL.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The response body.</returns>
        [Get("")]
        Task<Stream> StreamAsync([Url] Uri url, CancellationToken cancellationToken);

        /// <summary>Reads a download as text.</summary>
        /// <param name="url">The absolute URL.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The response body.</returns>
        [Get("")]
        Task<string> TextAsync([Url] Uri url, CancellationToken cancellationToken);
    }

    /// <summary>Gets the options that walk the coverage folder and its subfolders.</summary>
    internal static EnumerationOptions Recursive { get; } = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Downloads the CLI, checks it against its published SHA-256 and saves it as an executable.</summary>
    /// <param name="url">The CLI download URL; the checksum file is the same URL with .SHA256SUM appended.</param>
    /// <param name="path">Where to save the CLI.</param>
    /// <returns>Whether the CLI is ready to run.</returns>
    internal static async Task<bool> DownloadCliAsync(Uri url, string path)
    {
        var downloads = RestService.ForGenerated<IDownloadApi>(
            url.GetLeftPart(UriPartial.Authority),
            new RefitSettings { HttpMessageHandlerFactory = static () => new HttpRetryHandler(new()) { InnerHandler = new HttpClientHandler() } });
        var buffer = new MemoryStream();
        await using (buffer.ConfigureAwait(false))
        {
            var download = await downloads.StreamAsync(url, CancellationToken.None).ConfigureAwait(false);
            await using (download.ConfigureAwait(false))
            {
                await download.CopyToAsync(buffer).ConfigureAwait(false);
            }
        }

        var binary = buffer.ToArray();
        var checksumFile = await downloads.TextAsync(new($"{url}.SHA256SUM"), CancellationToken.None).ConfigureAwait(false);

        // The checksum file holds "<hex digest>  <file name>".
        var separator = checksumFile.IndexOf(' ', StringComparison.Ordinal);
        var expected = Convert.FromHexString(separator < 0 ? checksumFile.Trim() : checksumFile[..separator]);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(binary), expected))
        {
            GitHubActions.Error($"The Codecov CLI from {url} does not match its published SHA-256.");
            return false;
        }

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, PreallocationSize = binary.Length };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = Executable;
        }

        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(binary).ConfigureAwait(false);

        GitHubActions.Success($"Codecov CLI from {url} matches its published SHA-256.");
        return true;
    }
}
