#!/usr/bin/env -S dotnet run --file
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
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Downloads a digest-verified zizmor, audits the checkout's workflows and actions and reports the findings to GitHub.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code when the audit has findings or could not run.</summary>
    private const int HasFindings = 1;

    /// <summary>The longest to wait for the download and the audit.</summary>
    private const int TimeoutMinutes = 10;

    /// <summary>The most findings listed in the job summary.</summary>
    private const int MaxRows = 100;

    /// <summary>The title of this action's annotations.</summary>
    private const string Title = "zizmor";

    /// <summary>The prefix GitHub puts before an asset's SHA-256.</summary>
    private const string DigestPrefix = "sha256:";

    /// <summary>The JSON property that holds a name or a rule's text.</summary>
    private const string NameProperty = "name";

    /// <summary>The Unix mode of the extracted executable: rwx------.</summary>
    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Sends the release lookup and the download.</summary>
    private static readonly HttpClient Client = new();

    /// <summary>Audits the workflows and actions in the checkout.</summary>
    /// <param name="args">The zizmor version, whether findings fail the step, and where to write the SARIF report.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [{ } version, { } failOnFindings, { } sarifFile] || !System.Version.TryParse(version, out _))
        {
            GitHubActions.Error("Expected the zizmor version (such as 1.33.1), the fail-on-findings flag and the SARIF file path.", title: Title);
            return UsageError;
        }

        if (AssetName() is not { } asset)
        {
            GitHubActions.Error($"No zizmor executable is available for {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}).", title: Title);
            return HasFindings;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));
        var runnerTemp = GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath();
        var folder = Directory.CreateDirectory(Path.Combine(runnerTemp, $"zizmor-{Guid.NewGuid():N}")).FullName;
        return await DownloadAsync(version, asset, folder, timeout.Token).ConfigureAwait(false) is { } executable
            ? await AuditAsync(executable, version, failOnFindings is "true", sarifFile, timeout.Token).ConfigureAwait(false)
            : HasFindings;
    }

    /// <summary>Runs zizmor over the checkout and reports what it finds.</summary>
    /// <param name="executable">The zizmor executable.</param>
    /// <param name="version">The zizmor version, for the report.</param>
    /// <param name="failOnFindings">Whether findings fail the step.</param>
    /// <param name="sarifFile">Where to save the SARIF report, relative to the checkout, or empty.</param>
    /// <param name="cancellationToken">Cancels the audit.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> AuditAsync(string executable, string version, bool failOnFindings, string sarifFile, CancellationToken cancellationToken)
    {
        var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();

        // Strict collection fails on a workflow or action that does not parse. Findings are counted from the report, not the exit code.
        string[] arguments = ["--format", "sarif", "--strict-collection", "--no-exit-codes", "--no-progress", "."];
        var start = new ProcessStartInfo(executable, arguments) { WorkingDirectory = workspace, RedirectStandardOutput = true, RedirectStandardError = true };
        GitHubActions.Step($"Auditing the workflows and actions with zizmor {version}...");
        var started = Stopwatch.GetTimestamp();
        var result = await Process.RunAndCaptureTextAsync(start, cancellationToken).ConfigureAwait(false);
        var duration = GitHubActions.FormatDuration(Stopwatch.GetElapsedTime(started));
        var exitCode = result.ExitStatus.ExitCode;
        if (exitCode is not 0 || ReadFindings(result.StandardOutput) is not { } findings)
        {
            using (GitHubActions.Group("zizmor output"))
            {
                await Console.Out.WriteLineAsync(result.StandardError.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            GitHubActions.Failure($"zizmor failed with exit code {exitCode} ({duration})");
            GitHubActions.Error($"zizmor could not audit the workflows (exit {exitCode}). A workflow or action that does not parse causes this.", title: Title);
            await GitHubActions.AppendSummaryAsync($"### {GitHubActions.FailedIcon} zizmor {version} could not audit the workflows\n\nSee the job log.\n\n", cancellationToken)
                .ConfigureAwait(false);
            return exitCode is 0 ? HasFindings : exitCode;
        }

        if (sarifFile.Length > 0)
        {
            await File.WriteAllTextAsync(Path.GetFullPath(sarifFile, workspace), result.StandardOutput, cancellationToken).ConfigureAwait(false);
        }

        return await ReportAsync(findings, version, duration, failOnFindings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the findings as annotations, log lines and a job summary.</summary>
    /// <param name="findings">What zizmor found.</param>
    /// <param name="version">The zizmor version.</param>
    /// <param name="duration">How long the audit took.</param>
    /// <param name="failOnFindings">Whether findings fail the step.</param>
    /// <param name="cancellationToken">Cancels the summary write.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> ReportAsync(List<Finding> findings, string version, string duration, bool failOnFindings, CancellationToken cancellationToken)
    {
        List<string[]> rows = [];
        foreach (var finding in findings)
        {
            var line = $"{finding.File}:{finding.Line}: {finding.Message} [{finding.Rule}]";
            GitHubActions.Annotate(failOnFindings ? "error" : "warning", $"{finding.Message} [{finding.Rule}]", Title, new(finding.File, finding.Line));
            if (failOnFindings)
            {
                GitHubActions.Failure(line);
            }
            else
            {
                GitHubActions.Caution(line);
            }

            rows.Add([$"{finding.File}:{finding.Line}", finding.Rule, finding.Level, finding.Message]);
        }

        var clean = findings.Count is 0;
        var total = rows.Count;
        if (total > MaxRows)
        {
            rows.RemoveRange(MaxRows, total - MaxRows);
        }

        var icon = failOnFindings ? GitHubActions.FailedIcon : GitHubActions.CautionIcon;
        var heading = clean
            ? $"### {GitHubActions.PassedIcon} zizmor {version}: no workflow security findings\n\n"
            : $"### {icon} zizmor {version}: {total} workflow security finding(s)\n\n";
        var cut = total > MaxRows ? $"Showing {MaxRows} of {total}. The job log lists the rest.\n\n" : string.Empty;
        await GitHubActions.AppendSummaryAsync(heading + GitHubActions.MarkdownTable(["Location", "Audit", "Level", "Finding"], rows) + cut, cancellationToken)
            .ConfigureAwait(false);
        if (clean)
        {
            GitHubActions.Success($"zizmor found no workflow security findings ({duration})");
            return 0;
        }

        var found = $"zizmor found {total} workflow security finding(s) ({duration})";
        if (!failOnFindings)
        {
            GitHubActions.Caution(found);
            return 0;
        }

        GitHubActions.Failure(found);
        return HasFindings;
    }

    /// <summary>Names the release archive for this runner.</summary>
    /// <returns>The archive file name, or null when zizmor has no build for this runner.</returns>
    private static string? AssetName()
    {
        var architecture = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsWindows())
        {
            // Windows on Arm runs the x64 build through emulation.
            return architecture is Architecture.X64 or Architecture.Arm64 ? "zizmor-x86_64-pc-windows-msvc.zip" : null;
        }

        var cpu = architecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "aarch64",
            _ => null,
        };
        if (cpu is null)
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"zizmor-{cpu}-apple-darwin.tar.gz";
        }

        return OperatingSystem.IsLinux() ? $"zizmor-{cpu}-unknown-linux-gnu.tar.gz" : null;
    }

    /// <summary>Downloads the release archive, checks it against the SHA-256 GitHub records for it and extracts the executable.</summary>
    /// <param name="version">The zizmor version.</param>
    /// <param name="asset">The archive file name.</param>
    /// <param name="folder">The folder to extract into.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>The executable path, or null when the archive is missing or failed its check.</returns>
    private static async Task<string?> DownloadAsync(string version, string asset, string folder, CancellationToken cancellationToken)
    {
        var client = Client;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://api.github.com/repos/zizmorcore/zizmor/releases/tags/v{version}"));
        request.Headers.Accept.Add(new("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new("reactiveui-actions-common", null));

        // The token only raises the API rate limit. The download itself needs none.
        if (GetEnvironmentVariable("GH_TOKEN") is { Length: > 0 } token)
        {
            request.Headers.Authorization = new("Bearer", token);
        }

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            GitHubActions.Error($"Could not read the zizmor {version} release ({(int)response.StatusCode}).", title: Title);
            return null;
        }

        using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        if (FindAsset(release.RootElement, asset) is not var (url, expected))
        {
            GitHubActions.Error($"The zizmor {version} release has no {asset} with a SHA-256 digest.", title: Title);
            return null;
        }

        using var download = new HttpRequestMessage(HttpMethod.Get, url);
        download.Headers.UserAgent.Add(new("reactiveui-actions-common", null));
        using var downloaded = await client.SendAsync(download, cancellationToken).ConfigureAwait(false);
        if (!downloaded.IsSuccessStatusCode)
        {
            GitHubActions.Error($"Could not download {asset} ({(int)downloaded.StatusCode}).", title: Title);
            return null;
        }

        var archive = await downloaded.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(archive), expected))
        {
            GitHubActions.Error($"{asset} does not match the SHA-256 GitHub records for it.", title: Title);
            return null;
        }

        var name = OperatingSystem.IsWindows() ? "zizmor.exe" : "zizmor";
        var path = Path.Combine(folder, name);
        await using var stream = new MemoryStream(archive, writable: false);
        if (!await ExtractAsync(stream, name, path, cancellationToken).ConfigureAwait(false))
        {
            GitHubActions.Error($"{asset} does not contain {name}.", title: Title);
            return null;
        }

        GitHubActions.Success($"Downloaded zizmor {version}; {asset} matches its recorded SHA-256.");
        return path;
    }

    /// <summary>Finds an asset's download address and digest in a release.</summary>
    /// <param name="release">The release from the GitHub API.</param>
    /// <param name="asset">The asset file name.</param>
    /// <returns>The HTTPS download address and SHA-256, or null when the release lacks either.</returns>
    private static (Uri Url, byte[] Digest)? FindAsset(JsonElement release, string asset)
    {
        if (release.ValueKind is not JsonValueKind.Object || !release.TryGetProperty("assets", out var assets) || assets.ValueKind is not JsonValueKind.Array)
        {
            return null;
        }

        foreach (var candidate in assets.EnumerateArray())
        {
            var digest = ReadString(candidate, "digest");
            if (ReadString(candidate, NameProperty) != asset || !digest.StartsWith(DigestPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            return Uri.TryCreate(ReadString(candidate, "browser_download_url"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
                ? (url, Convert.FromHexString(digest[DigestPrefix.Length..]))
                : null;
        }

        return null;
    }

    /// <summary>Extracts one file from the release archive, wherever it sits in the archive.</summary>
    /// <param name="archive">The archive: a zip on Windows and a gzipped tar elsewhere.</param>
    /// <param name="name">The file name to extract.</param>
    /// <param name="path">Where to write it.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    /// <returns>Whether the archive held the file.</returns>
    private static async Task<bool> ExtractAsync(Stream archive, string name, string path, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            await using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var zipEntry in zip.Entries)
            {
                if (zipEntry.Name != name)
                {
                    continue;
                }

                await zipEntry.ExtractToFileAsync(path, overwrite: true, cancellationToken).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        await using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var tar = new TarReader(gzip);
        while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || Path.GetFileName(entry.Name) != name || entry.DataStream is not { } data)
            {
                continue;
            }

            await using var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = Executable });
            await data.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>Reads the findings that are not suppressed from zizmor's SARIF report.</summary>
    /// <param name="sarif">The SARIF document zizmor printed.</param>
    /// <returns>The findings, or null when the output is not SARIF.</returns>
    private static List<Finding>? ReadFindings(string sarif)
    {
        try
        {
            using var document = JsonDocument.Parse(sarif);
            if (document.RootElement.ValueKind is not JsonValueKind.Object || !document.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind is not JsonValueKind.Array)
            {
                return null;
            }

            List<Finding> findings = [];
            foreach (var run in runs.EnumerateArray())
            {
                foreach (var result in ReadArray(run, "results"))
                {
                    if (ReadArray(result, "suppressions").MoveNext())
                    {
                        continue;
                    }

                    var location = ReadFirst(result, "locations");
                    var physical = ReadObject(location, "physicalLocation");
                    var region = ReadObject(physical, "region");
                    findings.Add(new(
                        ReadString(result, "ruleId"),
                        ReadString(result, "level"),
                        ReadString(ReadObject(result, "message"), "text"),
                        ReadString(ReadObject(physical, "artifactLocation"), "uri"),
                        region.ValueKind is JsonValueKind.Object && region.TryGetProperty("startLine", out var line) && line.TryGetInt32(out var number) ? number : 0));
                }
            }

            return findings;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads an array property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The array items, or nothing when the property is missing or not an array.</returns>
    private static JsonElement.ArrayEnumerator ReadArray(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind is JsonValueKind.Array
            ? array.EnumerateArray()
            : default;

    /// <summary>Reads the first item of an array property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The first item, or an undefined element when there is none.</returns>
    private static JsonElement ReadFirst(JsonElement element, string name)
    {
        var items = ReadArray(element, name);
        return items.MoveNext() ? items.Current : default;
    }

    /// <summary>Reads an object property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The property, or an undefined element when it is missing.</returns>
    private static JsonElement ReadObject(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    /// <summary>Reads a string property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The text, or empty when the property is missing or not a string.</returns>
    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>One zizmor finding.</summary>
    /// <param name="Rule">The audit that raised it.</param>
    /// <param name="Level">The SARIF level.</param>
    /// <param name="Message">What is wrong.</param>
    /// <param name="File">The workflow or action file.</param>
    /// <param name="Line">The 1-based line, or zero.</param>
    private sealed record Finding(string Rule, string Level, string Message, string File, int Line);
}
