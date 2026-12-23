#!/usr/bin/env -S dotnet run --file
#:package Refit
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ActionsCommon;
using Refit;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Downloads a checksum-verified actionlint, lints the repository's workflows and reports the findings to GitHub.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code when actionlint reported findings, which is also actionlint's own.</summary>
    private const int HasFindings = 1;

    /// <summary>The longest to wait for the download and the lint run.</summary>
    private const int TimeoutMinutes = 10;

    /// <summary>The most findings listed in the job summary.</summary>
    private const int MaxRows = 100;

    /// <summary>Hexadecimal characters that encode one byte of a digest.</summary>
    private const int HexCharsPerByte = 2;

    /// <summary>The title of this action's annotations.</summary>
    private const string Title = "actionlint";

    /// <summary>Where actionlint publishes its releases.</summary>
    private const string ReleaseBase = "https://github.com/rhysd/actionlint/releases/download";

    /// <summary>The Unix mode of the extracted executable: rwx------.</summary>
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Downloads release files.</summary>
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

    /// <summary>Lints the workflows in the checkout.</summary>
    /// <param name="args">The actionlint version, the messages to ignore and whether to run shellcheck.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [{ } version, { } ignore, { } shellcheck] || !System.Version.TryParse(version, out _))
        {
            GitHubActions.Error("Expected the actionlint version (such as 1.7.12), the ignore patterns and the shellcheck flag.", title: Title);
            return UsageError;
        }

        if (AssetName(version) is not { } asset)
        {
            GitHubActions.Error($"No actionlint executable is available for {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}).", title: Title);
            return HasFindings;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));
        var runnerTemp = GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath();
        var folder = Directory.CreateDirectory(Path.Combine(runnerTemp, $"actionlint-{Guid.NewGuid():N}")).FullName;
        return await DownloadAsync(version, asset, folder, timeout.Token).ConfigureAwait(false) is { } executable
            ? await LintAsync(executable, version, LintArguments(ignore, shellcheck), timeout.Token).ConfigureAwait(false)
            : HasFindings;
    }

    /// <summary>Runs actionlint over the checkout and reports what it finds.</summary>
    /// <param name="executable">The actionlint executable.</param>
    /// <param name="version">The actionlint version, for the report.</param>
    /// <param name="arguments">The actionlint arguments.</param>
    /// <param name="cancellationToken">Cancels the lint run.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> LintAsync(string executable, string version, List<string> arguments, CancellationToken cancellationToken)
    {
        var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
        var start = new ProcessStartInfo(executable, arguments) { WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true };
        GitHubActions.Step($"Linting the workflows with actionlint {version}...");
        var started = Stopwatch.GetTimestamp();
        var result = await Process.RunAndCaptureTextAsync(start, cancellationToken).ConfigureAwait(false);
        var duration = GitHubActions.FormatDuration(Stopwatch.GetElapsedTime(started));
        var exitCode = result.ExitStatus.ExitCode;
        if (exitCode is 0 or HasFindings && ReadFindings(result.StandardOutput) is { } findings)
        {
            return await ReportAsync(findings, version, duration, cancellationToken).ConfigureAwait(false);
        }

        GitHubActions.Failure($"actionlint failed with exit code {exitCode} ({duration})");
        GitHubActions.Error($"actionlint could not lint the workflows (exit {exitCode}): {result.StandardError.Trim()}", title: Title);
        await GitHubActions.AppendSummaryAsync($"### {GitHubActions.FailedIcon} actionlint {version} could not lint the workflows\n\nSee the job log.\n\n", cancellationToken)
            .ConfigureAwait(false);
        return exitCode is 0 ? HasFindings : exitCode;
    }

    /// <summary>Writes the findings as annotations, log lines and a job summary.</summary>
    /// <param name="findings">What actionlint found.</param>
    /// <param name="version">The actionlint version.</param>
    /// <param name="duration">How long the lint run took.</param>
    /// <param name="cancellationToken">Cancels the summary write.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> ReportAsync(List<(string Message, string File, int Line, string Kind)> findings, string version, string duration, CancellationToken cancellationToken)
    {
        List<string[]> rows = [];
        foreach (var (message, file, line, kind) in findings)
        {
            GitHubActions.Error($"{message} [{kind}]", title: Title, file: file, line: line);
            GitHubActions.Failure($"{file}:{line}: {message} [{kind}]");
            rows.Add([$"{file}:{line}", kind, message]);
        }

        var passed = findings.Count is 0;
        var total = rows.Count;
        if (total > MaxRows)
        {
            rows.RemoveRange(MaxRows, total - MaxRows);
        }

        var heading = passed
            ? $"### {GitHubActions.PassedIcon} actionlint {version}: no workflow problems\n\n"
            : $"### {GitHubActions.FailedIcon} actionlint {version}: {total} workflow problem(s)\n\n";
        var cut = total > MaxRows ? $"Showing {MaxRows} of {total}. The job log lists the rest.\n\n" : string.Empty;
        await GitHubActions.AppendSummaryAsync(heading + GitHubActions.MarkdownTable(["Location", "Check", "Problem"], rows) + cut, cancellationToken).ConfigureAwait(false);
        GitHubActions.Outcome(passed, passed ? $"actionlint found no workflow problems ({duration})" : $"actionlint found {total} workflow problem(s) ({duration})");
        return passed ? 0 : HasFindings;
    }

    /// <summary>Builds the actionlint arguments.</summary>
    /// <param name="ignore">Newline-separated regular expressions of messages to ignore.</param>
    /// <param name="shellcheck">"true" to let actionlint run shellcheck and pyflakes when the runner has them.</param>
    /// <returns>The arguments.</returns>
    private static List<string> LintArguments(string ignore, string shellcheck)
    {
        List<string> arguments = ["-format", "{{json .}}"];
        foreach (var pattern in ignore.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            arguments.Add("-ignore");
            arguments.Add(pattern);
        }

        if (shellcheck is not "true")
        {
            // Runners differ in which script linters they carry. An empty path turns each one off.
            arguments.Add("-shellcheck=");
            arguments.Add("-pyflakes=");
        }

        return arguments;
    }

    /// <summary>Names the release archive for this runner.</summary>
    /// <param name="version">The actionlint version.</param>
    /// <returns>The archive file name, or null when actionlint has no build for this runner.</returns>
    private static string? AssetName(string version)
    {
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        if (architecture is null)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            return $"actionlint_{version}_windows_{architecture}.zip";
        }

        var system = OperatingSystem.IsMacOS() ? "darwin" : "linux";
        return OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ? $"actionlint_{version}_{system}_{architecture}.tar.gz" : null;
    }

    /// <summary>Downloads the release archive, checks it against the published SHA-256 and extracts the executable.</summary>
    /// <param name="version">The actionlint version.</param>
    /// <param name="asset">The archive file name.</param>
    /// <param name="folder">The folder to extract into.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>The executable path, or null when the archive failed its check.</returns>
    private static async Task<string?> DownloadAsync(string version, string asset, string folder, CancellationToken cancellationToken)
    {
        var release = $"{ReleaseBase}/v{version}";
        var downloads = RestService.ForGenerated<IDownloadApi>(
            new Uri(ReleaseBase).GetLeftPart(UriPartial.Authority),
            new RefitSettings { HttpMessageHandlerFactory = static () => new HttpRetryHandler(new()) { InnerHandler = new HttpClientHandler() } });
        var archive = new MemoryStream();
        await using (archive.ConfigureAwait(false))
        {
            var download = await downloads.StreamAsync(new($"{release}/{asset}"), cancellationToken).ConfigureAwait(false);
            await using (download.ConfigureAwait(false))
            {
                await download.CopyToAsync(archive, cancellationToken).ConfigureAwait(false);
            }

            var checksums = await downloads.TextAsync(new($"{release}/actionlint_{version}_checksums.txt"), cancellationToken).ConfigureAwait(false);
            if (ExpectedHash(checksums, asset) is not { } expected || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(archive.GetBuffer().AsSpan(0, (int)archive.Length)), expected))
            {
                GitHubActions.Error($"{asset} does not match its published SHA-256.", title: Title);
                return null;
            }

            archive.Position = 0;
            var name = OperatingSystem.IsWindows() ? "actionlint.exe" : "actionlint";
            var path = Path.Combine(folder, name);
            if (!await ExtractAsync(archive, name, path, cancellationToken).ConfigureAwait(false))
            {
                GitHubActions.Error($"{asset} does not contain {name}.", title: Title);
                return null;
            }

            GitHubActions.Success($"Downloaded actionlint {version}; {asset} matches its published SHA-256.");
            return path;
        }
    }

    /// <summary>Finds the SHA-256 of one file in a checksum listing.</summary>
    /// <param name="checksums">Lines of "digest  file name".</param>
    /// <param name="asset">The file name.</param>
    /// <returns>The digest, or null when the listing does not hold the file.</returns>
    private static byte[]? ExpectedHash(string checksums, string asset)
    {
        foreach (var line in checksums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is [var digest, var name] && name.Equals(asset, StringComparison.Ordinal) && digest.Length == SHA256.HashSizeInBytes * HexCharsPerByte)
            {
                return Convert.FromHexString(digest);
            }
        }

        return null;
    }

    /// <summary>Extracts one file from the release archive.</summary>
    /// <param name="archive">The archive: a zip on Windows and a gzipped tar elsewhere.</param>
    /// <param name="name">The entry to extract.</param>
    /// <param name="path">Where to write it.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    /// <returns>Whether the archive held the entry.</returns>
    private static async Task<bool> ExtractAsync(Stream archive, string name, string path, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            await using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry(name) is not { } zipEntry)
            {
                return false;
            }

            await zipEntry.ExtractToFileAsync(path, overwrite: true, cancellationToken).ConfigureAwait(false);
            return true;
        }

        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip);
        while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.Name != name || entry.DataStream is not { } data)
            {
                continue;
            }

            await using var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = Executable });
            await data.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>Parses actionlint's JSON output.</summary>
    /// <param name="json">The JSON array actionlint printed.</param>
    /// <returns>The findings, or null when the output is not the expected JSON.</returns>
    private static List<(string Message, string File, int Line, string Kind)>? ReadFindings(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind is not JsonValueKind.Array)
            {
                return null;
            }

            List<(string Message, string File, int Line, string Kind)> findings = [];
            foreach (var finding in document.RootElement.EnumerateArray())
            {
                findings.Add((ReadString(finding, "message"), ReadString(finding, "filepath").Replace('\\', '/'), ReadLine(finding), ReadString(finding, "kind")));
            }

            return findings;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a string property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The text, or empty when the property is missing or not a string.</returns>
    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>Reads the line a finding is on.</summary>
    /// <param name="element">The finding.</param>
    /// <returns>The 1-based line, or zero when the finding has none.</returns>
    private static int ReadLine(JsonElement element) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty("line", out var value) && value.TryGetInt32(out var line) ? line : 0;
}
