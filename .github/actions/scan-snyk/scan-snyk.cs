#!/usr/bin/env dotnet run
// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    await Program.WriteSummaryAsync(title, ($"Skipped: {skipReason}", null), null, showDetails, false, ("⚪ Skipped", commentPath), cancellationToken);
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
        var buildStatus = $"Image build failed (exit {result.ExitCode}). The docker build output is in the job log.";
        await Program.WriteSummaryAsync(title, (buildStatus, null), null, showDetails, true, ("🟠 Scan failed", commentPath), cancellationToken);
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
    // The secrets scan echoes nothing, so credential text and source snippets never reach the log.
    var (exitCode, failure) = await Program.RunSnykAsync(workingDirectory, scanArguments, showDetails, cancellationToken);

    var status = exitCode switch
    {
        Program.NoFindings => "Completed. No findings.",
        Program.HasFindings => "Completed with findings.",
        Program.NothingToScan => "Nothing to scan. Snyk found no supported files.",
        _ => $"Scan or report failed (exit {exitCode}).",
    };

    var badge = exitCode switch
    {
        Program.NoFindings => "🟢 No findings",
        Program.HasFindings => "🔴 Findings",
        Program.NothingToScan => "⚪ Nothing to scan",
        _ => "🟠 Scan failed",
    };

    var warning = exitCode is not (Program.NoFindings or Program.NothingToScan);
    if (publish && exitCode is Program.NoFindings or Program.HasFindings)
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

            var (monitorExitCode, monitorFailure) = await Program.RunSnykAsync(workingDirectory, scanArguments, true, cancellationToken);
            uploaded = monitorExitCode is Program.NoFindings;
            failure ??= monitorFailure;
        }

        status += uploaded ? " Published to Snyk." : " Snyk publication failed.";
        warning |= !uploaded;
    }

    await Program.WriteSummaryAsync(title, (status, failure), reportPath, showDetails, warning, (badge, commentPath), cancellationToken);
}
finally
{
    File.Delete(reportPath);
}

return 0;

/// <summary>Runs scan tools and renders their results as GitHub job output.</summary>
internal static partial class Program
{
    /// <summary>Snyk's exit code when the scan finished without findings.</summary>
    internal const int NoFindings = 0;

    /// <summary>Snyk's exit code when the scan finished with findings.</summary>
    internal const int HasFindings = 1;

    /// <summary>Snyk's exit code when it found no files it can scan.</summary>
    internal const int NothingToScan = 3;

    /// <summary>Limits the length of the findings table in the job summary.</summary>
    private const int MaxFindings = 15;

    /// <summary>Leaves room for every scan in one GitHub comment.</summary>
    private const int MaxTableLength = 9_000;

    /// <summary>Limits the displayed length of rule IDs, levels and locations.</summary>
    private const int MaxCellLength = 240;

    /// <summary>Limits how many lines of Snyk error output reach the summary.</summary>
    private const int MaxFailureLines = 20;

    /// <summary>Starts the line Snyk prints for an error title.</summary>
    private const string ErrorPrefix = "ERROR ";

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

    /// <summary>Runs one Snyk command, echoes its output to the job log and extracts any error.</summary>
    /// <param name="workingDirectory">The scan working directory.</param>
    /// <param name="arguments">The Snyk arguments.</param>
    /// <param name="echo">Whether the output may be written to the job log and its error detail to GitHub.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The exit code and the Markdown description of the error, if the command failed.</returns>
    internal static async Task<(int ExitCode, string? Failure)> RunSnykAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        bool echo,
        CancellationToken cancellationToken)
    {
        var command = Command("snyk", workingDirectory, arguments);
        command.RedirectStandardOutput = true;
        command.RedirectStandardError = true;
        var result = await Process.RunAndCaptureTextAsync(command, cancellationToken);
        if (echo)
        {
            await Console.Out.WriteAsync(result.StandardOutput.AsMemory(), cancellationToken);
            await Console.Error.WriteAsync(result.StandardError.AsMemory(), cancellationToken);
        }

        var exitCode = result.ExitStatus.ExitCode;
        return (exitCode, exitCode is NoFindings or HasFindings or NothingToScan
            ? null
            : DescribeFailure($"{result.StandardOutput}\n{result.StandardError}", echo));
    }

    /// <summary>Writes a status annotation and a bounded SARIF summary for one scan.</summary>
    /// <param name="title">The display name of the scan.</param>
    /// <param name="status">What happened to the scan and publication, and the Markdown explanation of a failure.</param>
    /// <param name="reportPath">The SARIF file, when requested.</param>
    /// <param name="showDetails">Whether to include details beyond the finding count.</param>
    /// <param name="warning">Whether the outcome needs attention.</param>
    /// <param name="comment">The badge and optional destination for the pull-request section.</param>
    /// <param name="cancellationToken">Cancels report parsing and writing.</param>
    /// <returns>A task that completes when GitHub output is written.</returns>
    internal static async Task WriteSummaryAsync(
        string title,
        (string Text, string? Failure) status,
        string? reportPath,
        bool showDetails,
        bool warning,
        (string Badge, string? Path) comment,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"::{(warning ? "warning" : "notice")} title=Snyk {title}::{status.Text}");
        var summaryPath = GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(summaryPath) && comment.Path is null)
        {
            return;
        }

        var summary = new StringBuilder().AppendLine(status.Text).AppendLine();
        if (status.Failure is { } failure)
        {
            _ = summary.AppendLine(failure);
        }
        else if (reportPath is not null && File.Exists(reportPath))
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

        _ = summary.AppendLine(CultureInfo.InvariantCulture, $"**Findings:** {count}");
        if (rows.Length > 0)
        {
            _ = summary.AppendLine().AppendLine("| Level | Rule | Location |").AppendLine("| --- | --- | --- |").Append(rows);
        }

        if (includeRules && count > shown)
        {
            _ = summary.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Showing {shown} of {count}. See the job log for all findings.");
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
        return value.ValueKind is not JsonValueKind.String || value.GetString() is not { } text ? string.Empty : Escape(text);
    }

    /// <summary>Shortens scan output and escapes it for GitHub Markdown.</summary>
    /// <param name="text">Text from the scan output.</param>
    /// <returns>The escaped text on one line.</returns>
    private static string Escape(string text)
    {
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

    /// <summary>Turns Snyk's error output into a short Markdown explanation.</summary>
    /// <param name="output">The combined standard output and error text.</param>
    /// <param name="includeDetail">Whether to include the error detail and raw output, not only its title.</param>
    /// <returns>The Markdown explanation.</returns>
    /// <remarks>
    /// Snyk prints errors as an <c>ERROR   Title (SNYK-XXX-0000)</c> line, indented detail lines,
    /// then <c>Status:</c>, <c>Docs:</c>, <c>Tip:</c> and <c>ID:</c> lines. Output in any other
    /// shape falls back to its last lines.
    /// </remarks>
    private static string DescribeFailure(string output, bool includeDetail)
    {
        var lines = AnsiEscape().Replace(output, string.Empty).Split('\n', StringSplitOptions.TrimEntries);
        var start = Array.FindIndex(lines, static line => line.StartsWith(ErrorPrefix, StringComparison.Ordinal));
        if (start < 0)
        {
            return includeDetail ? DescribeLastLines(lines) : "Snyk did not report an error message. See the job log.";
        }

        var description = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"**{Escape(lines[start][ErrorPrefix.Length..].Trim())}**");
        return includeDetail ? AppendErrorDetail(description, lines, start + 1).ToString() : description.ToString();
    }

    /// <summary>Shows the last non-empty lines of output that has no Snyk error block.</summary>
    /// <param name="lines">The trimmed output lines.</param>
    /// <returns>The Markdown block.</returns>
    private static string DescribeLastLines(string[] lines)
    {
        var tail = new Queue<string>(MaxFailureLines);
        foreach (var line in lines)
        {
            if (line.Length is 0)
            {
                continue;
            }

            if (tail.Count == MaxFailureLines)
            {
                _ = tail.Dequeue();
            }

            tail.Enqueue(Escape(line));
        }

        return new StringBuilder().AppendLine("Snyk output:").AppendLine().AppendLine("<pre>")
            .AppendJoin('\n', tail).AppendLine().AppendLine("</pre>").ToString();
    }

    /// <summary>Adds the explanation, HTTP status and documentation link that follow a Snyk error title.</summary>
    /// <param name="description">The description to append to.</param>
    /// <param name="lines">The trimmed output lines.</param>
    /// <param name="first">The index of the first line after the title.</param>
    /// <returns>The description.</returns>
    private static StringBuilder AppendErrorDetail(StringBuilder description, string[] lines, int first)
    {
        var detail = new List<string>();
        var footer = new List<string>();
        var end = Math.Min(lines.Length, first + MaxFailureLines);
        for (var i = first; i < end; i++)
        {
            var line = lines[i];
            if (line.StartsWith("ID:", StringComparison.Ordinal) || line.StartsWith(ErrorPrefix, StringComparison.Ordinal))
            {
                break;
            }

            if (ReadLabel(line, "Status:") is { } httpStatus)
            {
                footer.Add($"Status: {Escape(httpStatus)}");
            }
            else if (ReadLabel(line, "Docs:") is { } docs)
            {
                footer.Add(DocumentationLink(docs));
            }
            else if (line.Length > 0 && !line.StartsWith("Tip:", StringComparison.Ordinal))
            {
                detail.Add(Escape(line));
            }
        }

        if (detail.Count > 0)
        {
            _ = description.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"> {string.Join(' ', detail)}");
        }

        return footer.Count > 0 ? description.AppendLine().AppendLine(string.Join(" · ", footer)) : description;
    }

    /// <summary>Reads the value after a label such as <c>Docs:</c>.</summary>
    /// <param name="line">The trimmed output line.</param>
    /// <param name="label">The label, including its colon.</param>
    /// <returns>The value, or <see langword="null"/> when the line has another label or the value is empty.</returns>
    private static string? ReadLabel(string line, string label) =>
        line.StartsWith(label, StringComparison.Ordinal) && line[label.Length..].Trim() is { Length: > 0 } value ? value : null;

    /// <summary>Links Snyk's own documentation; any other address stays plain text.</summary>
    /// <param name="docs">The documentation address Snyk printed.</param>
    /// <returns>The Markdown link or escaped text.</returns>
    private static string DocumentationLink(string docs) =>
        docs.StartsWith("https://docs.snyk.io/", StringComparison.Ordinal) && Uri.IsWellFormedUriString(docs, UriKind.Absolute)
            ? $"[How to fix this]({docs})"
            : $"Docs: {Escape(docs)}";

    /// <summary>Matches terminal colour and cursor codes in Snyk's output.</summary>
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiEscape();
}
