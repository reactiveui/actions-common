#!/usr/bin/env dotnet run
// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using static System.Environment;

const int UsageError = 2;

const int ScanTimeoutMinutes = 45;

const string NuGet = "nuget";

const string Code = "code";

const string Secrets = "secrets";

const string Infrastructure = "iac";

const string Container = "container";

const string Image = "snyk-scan:ci";

if (args is not [var mode, var target, var option, var directory, var skipReason])
{
    Console.WriteLine("::error::Expected the scan mode, target, option, directory and skip reason.");
    return UsageError;
}

var title = mode switch
{
    NuGet => "NuGet vulnerabilities and licenses",
    Code => "Source code",
    Secrets => "Hardcoded secrets",
    Infrastructure => "Infrastructure as code",
    Container => "Container image",
    _ => throw new ArgumentException("Unknown Snyk scan mode.", nameof(mode)),
};

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(ScanTimeoutMinutes));

var cancellationToken = timeout.Token;

var showDetails = mode is not Secrets;

var commentPath = GetEnvironmentVariable("SNYK_PR_COMMENT") is "true" && GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } runnerTemp
    ? Path.Combine(runnerTemp, "snyk-pr-report", $"{mode}.md")
    : null;

if (skipReason.Length > 0)
{
    await Program.WriteSummaryAsync(title, $"Skipped: {skipReason}", null, showDetails, false, ("⚪ Skipped", commentPath), cancellationToken);
    return 0;
}

var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();

var workingDirectory = Path.GetFullPath(directory, workspace);

var reportReference = GetEnvironmentVariable("SNYK_REPORT_REF") ?? string.Empty;

var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") ?? string.Empty;

var server = GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";

var remoteRepository = $"--remote-repo-url={server}/{repository}";

var publish = reportReference.Length > 0;

var monitor = mode is NuGet or Container;

var reportPath = Path.Combine(Path.GetTempPath(), $"snyk-{Guid.NewGuid():N}.sarif");

if (mode is Container)
{
    var build = Program.Command("docker", workingDirectory, ["build", "--file", option, "--tag", Image, target]);
    _ = build.Environment.Remove("SNYK_TOKEN");
    _ = build.Environment.Remove("SNYK_CFG_ORG");
    var result = await Process.RunAsync(build, cancellationToken);
    if (result.ExitCode is not 0)
    {
        await Program.WriteSummaryAsync(title, $"Image build failed (exit {result.ExitCode}).", null, showDetails, true, ("🟠 Scan failed", commentPath), cancellationToken);
        return 0;
    }
}

List<string> scanArguments = mode switch
{
    NuGet => ["test", target, "--fail-fast", "--dotnet-runtime-resolution"],
    Container => [Container, "test", Image, $"--file={option}"],
    _ => [mode, "test", target],
};

if (mode is NuGet && option.Length > 0)
{
    scanArguments.Add($"--dotnet-target-framework={option}");
}

if (publish && !monitor)
{
    scanArguments.AddRange(["--report", $"--target-reference={reportReference}"]);
    if (mode is Code or Infrastructure)
    {
        // Use the same target key as NuGet. A target name can override the URL.
        scanArguments.Add(remoteRepository);
    }

    if (mode is Code)
    {
        scanArguments.Add($"--project-name={repository}");
    }
    else if (mode is Secrets)
    {
        scanArguments.Add($"--target-name={repository}");
    }
}

scanArguments.Add($"--sarif-file-output={reportPath}");

try
{
    var command = Program.Command("snyk", workingDirectory, scanArguments);
    int exitCode;
    if (!showDetails)
    {
        // Only the finding count goes to GitHub, never credential text or source snippets.
        command.RedirectStandardOutput = true;
        command.RedirectStandardError = true;
        exitCode = (await Process.RunAndCaptureTextAsync(command, cancellationToken)).ExitStatus.ExitCode;
    }
    else
    {
        exitCode = (await Process.RunAsync(command, cancellationToken)).ExitCode;
    }

    var status = exitCode switch
    {
        0 => "Completed. No findings.",
        1 => "Completed with findings.",
        _ => $"Scan or report failed (exit {exitCode}). See the job log.",
    };

    var badge = exitCode switch
    {
        0 => "🟢 No findings",
        1 => "🔴 Findings",
        _ => "🟠 Scan failed",
    };

    var warning = exitCode is not 0;
    if (publish && exitCode is 0 or 1)
    {
        var uploaded = true;
        if (monitor)
        {
            scanArguments.RemoveAt(scanArguments.Count - 1);
            scanArguments[mode is NuGet ? 0 : 1] = "monitor";
            scanArguments.Add($"--target-reference={reportReference}");
            if (mode is Container)
            {
                scanArguments.Add($"--project-name={repository}");
            }
            else
            {
                scanArguments.Add(remoteRepository);
            }

            var result = await Process.RunAsync(Program.Command("snyk", workingDirectory, scanArguments), cancellationToken);
            uploaded = result.ExitCode is 0;
        }

        status += uploaded ? " Published to Snyk." : " Snyk publication failed. See the job log.";
        warning |= !uploaded;
    }

    await Program.WriteSummaryAsync(title, status, reportPath, showDetails, warning, (badge, commentPath), cancellationToken);
}
finally
{
    File.Delete(reportPath);
}

return 0;

/// <summary>Runs scan tools and renders their results as GitHub job output.</summary>
internal static partial class Program
{
    /// <summary>Limits the length of the findings table in the job summary.</summary>
    private const int MaxFindings = 15;

    /// <summary>Leaves room for every scan in one GitHub comment.</summary>
    private const int MaxTableLength = 9_000;

    /// <summary>Limits the displayed length of rule IDs, levels and locations.</summary>
    private const int MaxCellLength = 240;

    /// <summary>Builds a process command without shell argument parsing.</summary>
    /// <param name="fileName">The tool executable.</param>
    /// <param name="workingDirectory">The checkout or project directory.</param>
    /// <param name="arguments">The separate command arguments.</param>
    /// <returns>The command to start.</returns>
    internal static ProcessStartInfo Command(string fileName, string workingDirectory, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(fileName) { WorkingDirectory = workingDirectory };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    /// <summary>Writes a status annotation and a bounded SARIF summary for one scan.</summary>
    /// <param name="title">The display name of the scan.</param>
    /// <param name="status">What happened to the scan and publication.</param>
    /// <param name="reportPath">The SARIF file, when requested.</param>
    /// <param name="showDetails">Whether to include details beyond the finding count.</param>
    /// <param name="warning">Whether the outcome needs attention.</param>
    /// <param name="comment">The badge and optional destination for the pull-request section.</param>
    /// <param name="cancellationToken">Cancels report parsing and writing.</param>
    /// <returns>A task that completes when GitHub output is written.</returns>
    internal static async Task WriteSummaryAsync(
        string title,
        string status,
        string? reportPath,
        bool showDetails,
        bool warning,
        (string Badge, string? Path) comment,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"::{(warning ? "warning" : "notice")} title=Snyk {title}::{status}");
        var summaryPath = GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(summaryPath) && comment.Path is null)
        {
            return;
        }

        var summary = new StringBuilder().AppendLine(status).AppendLine();
        if (reportPath is not null && File.Exists(reportPath))
        {
            try
            {
                await using var stream = File.OpenRead(reportPath);
                using var report = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                AppendFindings(summary, report.RootElement, showDetails);
            }
            catch (JsonException)
            {
                Console.WriteLine("::warning title=Snyk summary::Could not read the SARIF findings.");
                _ = summary.AppendLine("The SARIF findings could not be read. See the job log.");
            }
        }
        else if (comment.Badge is "🔴 Findings")
        {
            _ = summary.AppendLine("The scanner did not produce a findings file. See the job log.");
        }

        var body = summary.AppendLine().ToString();
        if (summaryPath is { Length: > 0 })
        {
            await File.AppendAllTextAsync(summaryPath, $"### Snyk: {title}\n\n{body}", cancellationToken);
        }

        if (comment.Path is not { } path)
        {
            return;
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $"<details>\n<summary>{comment.Badge} · {title}</summary>\n\n{body}</details>\n", cancellationToken);
    }

    /// <summary>Counts findings and adds a table without source text.</summary>
    /// <param name="summary">The summary to append to.</param>
    /// <param name="report">The parsed SARIF document.</param>
    /// <param name="includeRules">Whether to include rule identifiers.</param>
    private static void AppendFindings(StringBuilder summary, JsonElement report, bool includeRules)
    {
        var count = 0;
        var shown = 0;
        var rows = new StringBuilder();
        foreach (var run in ReadArray(report, "runs"))
        {
            foreach (var finding in ReadArray(run, "results"))
            {
                count++;
                if (!includeRules || count > MaxFindings)
                {
                    continue;
                }

                var row = $"| {ReadCell(finding, "level")} | {ReadCell(finding, "ruleId")} | {ReadLocation(finding)} |";
                if (rows.Length + row.Length > MaxTableLength)
                {
                    continue;
                }

                _ = rows.AppendLine(row);
                shown++;
            }
        }

        _ = summary.AppendLine($"**Findings:** {count}");
        if (rows.Length > 0)
        {
            _ = summary.AppendLine().AppendLine("| Level | Rule | Location |").AppendLine("| --- | --- | --- |").Append(rows);
        }

        if (includeRules && count > shown)
        {
            _ = summary.AppendLine().AppendLine($"Showing {shown} of {count}. See the job log for all findings.");
        }
    }

    /// <summary>Reads the first reported source location, with a line number when available.</summary>
    /// <param name="finding">The SARIF finding.</param>
    /// <returns>The escaped location or an empty cell.</returns>
    private static string ReadLocation(JsonElement finding)
    {
        var locations = ReadArray(finding, "locations");
        var location = locations.MoveNext() ? ReadProperty(locations.Current, "physicalLocation") : default;
        var path = ReadCell(ReadProperty(location, "artifactLocation"), "uri");
        var line = ReadProperty(ReadProperty(location, "region"), "startLine");
        return path.Length > 0 && line.ValueKind is JsonValueKind.Number && line.TryGetInt32(out var number) && number > 0 ? $"{path}:{number}" : path;
    }

    /// <summary>Reads a JSON property that may be absent.</summary>
    /// <param name="element">The possible parent object.</param>
    /// <param name="property">The property name.</param>
    /// <returns>The property value or an undefined element.</returns>
    private static JsonElement ReadProperty(JsonElement element, string property) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    /// <summary>Reads an optional SARIF array.</summary>
    /// <param name="element">The possible parent object.</param>
    /// <param name="property">The array property name.</param>
    /// <returns>The array elements, or an empty sequence.</returns>
    private static JsonElement.ArrayEnumerator ReadArray(JsonElement element, string property)
    {
        var value = ReadProperty(element, property);
        return value.ValueKind is JsonValueKind.Array ? value.EnumerateArray() : default;
    }

    /// <summary>Escapes a report value for a GitHub Markdown table cell.</summary>
    /// <param name="finding">The SARIF finding.</param>
    /// <param name="property">The string property to render.</param>
    /// <returns>The escaped cell or an empty cell.</returns>
    private static string ReadCell(JsonElement finding, string property)
    {
        var value = ReadProperty(finding, property);
        if (value.ValueKind is not JsonValueKind.String || value.GetString() is not { } text)
        {
            return string.Empty;
        }

        if (text.Length > MaxCellLength)
        {
            text = $"{text.AsSpan(0, MaxCellLength)}…";
        }

        // Encode Markdown punctuation and mentions as well as HTML from the scan output.
        return WebUtility.HtmlEncode(text)
            .Replace("|", "&#124;", StringComparison.Ordinal)
            .Replace("@", "&#64;", StringComparison.Ordinal)
            .Replace("[", "&#91;", StringComparison.Ordinal)
            .Replace("]", "&#93;", StringComparison.Ordinal)
            .Replace("`", "&#96;", StringComparison.Ordinal)
            .Replace("*", "&#42;", StringComparison.Ordinal)
            .Replace("_", "&#95;", StringComparison.Ordinal)
            .Replace("\\", "&#92;", StringComparison.Ordinal)
            .Replace('\r', ' ').Replace('\n', ' ');
    }
}
