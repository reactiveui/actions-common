#!/usr/bin/env dotnet run
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ActionsCommon;
using static System.Environment;

const int UsageError = 2;

const int ScanTimeoutMinutes = 45;

const int OutputTimeoutSeconds = 30;

const string NuGet = "nuget";

const string Code = "code";

const string Secrets = "secrets";

const string Infrastructure = "iac";

const string Container = "container";

const string Image = "snyk-scan:ci";

if (args is not [var scanMode, var scanTarget, var scanOption, var scanDirectory, var scanSkipReason])
{
    GitHubActions.Error("Expected the scan mode, target, option, directory and skip reason.");
    return UsageError;
}

var scans = new List<(string Mode, string Target, string Option, string Directory, string SkipReason)>();

if (scanMode is "batch")
{
    if (GetEnvironmentVariable("SNYK_SCAN_DEPENDENCIES") is "true")
    {
        scans.Add((NuGet, scanTarget, scanOption, scanDirectory, scanSkipReason));
    }

    if (GetEnvironmentVariable("SNYK_SCAN_REPOSITORY") is "true")
    {
        var iacSkip = GetEnvironmentVariable("SNYK_HAS_TERRAFORM") is "true" ? string.Empty : "No Terraform files.";

        scans.Add((Code, ".", string.Empty, ".", string.Empty));
        scans.Add((Secrets, ".", string.Empty, ".", string.Empty));
        scans.Add((Infrastructure, ".", string.Empty, ".", iacSkip));
    }

    if (GetEnvironmentVariable("SNYK_SCAN_CONTAINER") is "true")
    {
        var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
        var containerSkip = File.Exists(Path.Combine(workspace, "Dockerfile")) ? string.Empty : "No Dockerfile.";

        scans.Add((Container, ".", "./Dockerfile", ".", containerSkip));
    }
}
else
{
    scans.Add((scanMode, scanTarget, scanOption, scanDirectory, scanSkipReason));
}

var findings = false;

foreach (var scan in scans)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(ScanTimeoutMinutes));
    findings |= await ScanAsync(scan.Mode, scan.Target, scan.Option, scan.Directory, scan.SkipReason, timeout.Token);
}

if (!findings)
{
    return Program.NoFindings;
}

if (GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 })
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(OutputTimeoutSeconds));
    await GitHubActions.SetOutputsAsync([("findings", "true")], timeout.Token);
}

GitHubActions.Error("Snyk reported findings. See the scan summaries.");

return Program.HasFindings;

static async Task<bool> ScanAsync(string mode, string target, string option, string directory, string skipReason, CancellationToken cancellationToken)
{
    var (title, showDetails) = DescribeScan(mode);
    GitHubActions.Step($"Running Snyk scan for {title}");
    var commentPath = ScanCommentPath(mode);

    if (skipReason.Length > 0)
    {
        GitHubActions.Skipped($"Snyk {title} skipped: {skipReason}");
        await Program.WriteSummaryAsync(title, ($"Skipped: {skipReason}", null), null, showDetails, false, ("⚪ Skipped", commentPath), cancellationToken);
        return false;
    }

    var workspace = GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
    var workingDirectory = Path.GetFullPath(directory, workspace);
    var destination = GetSnykDestination();
    var reportPath = Path.Combine(Path.GetTempPath(), $"snyk-{Guid.NewGuid():N}.sarif");

    if (mode is Container && await BuildContainerAsync(workingDirectory, option, target, cancellationToken) is not 0 and var buildExitCode)
    {
        var buildStatus = $"Image build failed (exit {buildExitCode}). The docker build output is in the job log.";
        await Program.WriteSummaryAsync(title, (buildStatus, null), null, showDetails, true, ("🟠 Scan failed", commentPath), cancellationToken);
        return false;
    }

    var scanArguments = CreateScanArguments(mode, target, option, reportPath, destination);

    try
    {
        // The secrets scan echoes nothing, so credential text and source snippets never reach the log.
        var (exitCode, failure) = await Program.RunSnykAsync(workingDirectory, [.. scanArguments], showDetails, cancellationToken);
        var (status, badge, warning) = DescribeScanResult(exitCode);
        WriteScanResult(title, exitCode, status);
        var (publicationStatus, publicationFailure, uploaded) = await PublishScanAsync(
            mode,
            exitCode,
            scanArguments,
            workingDirectory,
            workspace,
            destination,
            cancellationToken);

        await Program.WriteSummaryAsync(
            title,
            (status + publicationStatus, failure ?? publicationFailure),
            reportPath,
            showDetails,
            warning || !uploaded,
            (badge, commentPath),
            cancellationToken);
        return exitCode is Program.HasFindings;
    }
    finally
    {
        File.Delete(reportPath);
    }
}

static SnykDestination GetSnykDestination()
{
    var reportReference = GetEnvironmentVariable("SNYK_REPORT_REF") ?? string.Empty;
    var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") ?? string.Empty;
    var server = GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";
    return new(repository, $"{server}/{repository}", reportReference);
}

static string? ScanCommentPath(string mode) =>
    GetEnvironmentVariable("SNYK_PR_COMMENT") is "true" && GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } runnerTemp
        ? Path.Combine(runnerTemp, "snyk-pr-report", $"{mode}.md")
        : null;

static (string Title, bool ShowDetails) DescribeScan(string mode) =>
    mode switch
    {
        NuGet => ("NuGet vulnerabilities and licenses", true),
        Code => ("Source code", true),
        Secrets => ("Hardcoded secrets", false),
        Infrastructure => ("Infrastructure as code", true),
        Container => ("Container image", true),
        _ => throw new ArgumentException("Unknown Snyk scan mode.", nameof(mode)),
    };

static (string Status, string Badge, bool Warning) DescribeScanResult(int exitCode) =>
    exitCode switch
    {
        Program.NoFindings => ("Completed. No findings.", "🟢 No findings", false),
        Program.HasFindings => ("Completed with findings.", "🔴 Findings", true),
        Program.NothingToScan => ("Nothing to scan. Snyk found no supported files.", "⚪ Nothing to scan", false),
        Program.FeatureNotEnabled => ("Skipped: the Snyk organisation has not turned this scan on.", "⚪ Not enabled", false),
        _ => ($"Scan or report failed (exit {exitCode}).", "🟠 Scan failed", true),
    };

static void WriteScanResult(string title, int exitCode, string status)
{
    var line = $"Snyk {title}: {status}";
    switch (exitCode)
    {
        case Program.NoFindings:
        {
            GitHubActions.Success(line);
            break;
        }

        case Program.HasFindings:
        {
            GitHubActions.Failure(line);
            break;
        }

        case Program.NothingToScan or Program.FeatureNotEnabled:
        {
            GitHubActions.Skipped(line);
            break;
        }

        default:
        {
            GitHubActions.Caution(line);
            break;
        }
    }
}

static async Task<int> BuildContainerAsync(string workingDirectory, string dockerfile, string context, CancellationToken cancellationToken)
{
    var build = Program.Command("docker", workingDirectory, ["build", "--file", dockerfile, "--tag", Image, context]);
    _ = build.Environment.Remove("SNYK_TOKEN");
    _ = build.Environment.Remove("SNYK_CFG_ORG");
    return await GitHubActions.RunGroupAsync($"Build container image {Image}", build, reportFailure: false, cancellationToken: cancellationToken);
}

static List<string> CreateScanArguments(string mode, string target, string option, string reportPath, SnykDestination destination)
{
    List<string> scanArguments = mode switch
    {
        NuGet => ["test", target, "--dotnet-runtime-resolution"],
        Container => [Container, "test", Image, $"--file={option}"],
        _ => [mode, "test", target],
    };

    if (mode is NuGet && option.Length > 0)
    {
        scanArguments.Add($"--dotnet-target-framework={option}");
    }

    if (destination.Reference.Length > 0 && mode is not (NuGet or Container))
    {
        // Use the same target key as NuGet. A target name can override the URL.
        var remoteRepository = $"--remote-repo-url={destination.RemoteUrl}";
        string[] targetArguments = mode switch
        {
            Code => [remoteRepository, $"--project-name={destination.Repository}"],
            Infrastructure => [remoteRepository],
            _ => [$"--target-name={destination.Repository}"],
        };
        scanArguments.AddRange(["--report", $"--target-reference={destination.Reference}", .. targetArguments]);
    }

    scanArguments.Add($"--sarif-file-output={reportPath}");

    return scanArguments;
}

static async Task<(string Status, string? Failure, bool Uploaded)> PublishScanAsync(
    string mode,
    int scanExitCode,
    List<string> scanArguments,
    string workingDirectory,
    string workspace,
    SnykDestination destination,
    CancellationToken cancellationToken)
{
    const string Published = " Published to Snyk.";
    const string PublicationFailed = " Snyk publication failed.";

    if (destination.Reference.Length == 0 || scanExitCode is not (Program.NoFindings or Program.HasFindings))
    {
        return (string.Empty, null, true);
    }

    if (mode is NuGet)
    {
        var graphs = Program.Command("snyk", workingDirectory, [.. scanArguments[..^1], "--print-graph"]);
        var (published, failure) = await Program.PublishDependenciesAsync(graphs, workspace, destination, cancellationToken);
        return failure is null
            ? ($" Published {published} Snyk projects, one per project file.", null, true)
            : (PublicationFailed, failure, false);
    }

    if (mode is not Container)
    {
        return (Published, null, true);
    }

    scanArguments.RemoveAt(scanArguments.Count - 1);
    scanArguments[1] = "monitor";
    scanArguments.Add($"--target-reference={destination.Reference}");
    scanArguments.Add($"--project-name={destination.Repository}");
    var (monitorExitCode, monitorFailure) = await Program.RunSnykAsync(workingDirectory, [.. scanArguments], true, cancellationToken);
    return monitorExitCode is Program.NoFindings ? (Published, null, true) : (PublicationFailed, monitorFailure, false);
}

/// <summary>Runs scan tools and renders their results as GitHub job output.</summary>
internal static partial class Program
{
    /// <summary>Snyk's exit code when the scan finished without findings.</summary>
    internal const int NoFindings = 0;

    /// <summary>Snyk's exit code when the scan finished with findings.</summary>
    internal const int HasFindings = 1;

    /// <summary>Snyk's exit code when it found no files it can scan.</summary>
    internal const int NothingToScan = 3;

    /// <summary>Stands for a scan of a product the Snyk organisation has not turned on. Snyk has no exit code of its own for it.</summary>
    internal const int FeatureNotEnabled = -1;

    /// <summary>The code of Snyk's "Feature not enabled" error.</summary>
    private const string FeatureNotEnabledCode = "SNYK-CLI-0016";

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

    /// <summary>Precedes a dependency graph in <c>--print-graph</c> output.</summary>
    private const string GraphMarker = "DepGraph data:";

    /// <summary>Precedes the manifest path in <c>--print-graph</c> output.</summary>
    private const string TargetMarker = "DepGraph target:";

    /// <summary>The restore output that names the project file it belongs to.</summary>
    private const string AssetsFileName = "project.assets.json";

    /// <summary>Lines from the graph marker to the manifest path.</summary>
    private const int TargetOffset = 3;

    /// <summary>Attempts for a request Snyk asks to be repeated.</summary>
    private const int MaxAttempts = 4;

    /// <summary>Seconds added to the wait before each repeat.</summary>
    private const int RetrySeconds = 5;

    /// <summary>The version Snyk expects on the project's own package.</summary>
    private const string RootVersion = "1.0.0";

    /// <summary>The node every dependency graph starts from.</summary>
    private const string RootNode = "root-node";

    /// <summary>The Snyk property that names a graph node.</summary>
    private const string NodeIdProperty = "nodeId";

    /// <summary>The Snyk property that names a node's package.</summary>
    private const string PackageIdProperty = "pkgId";

    /// <summary>The Snyk property that lists graph nodes.</summary>
    private const string NodesProperty = "nodes";

    /// <summary>The Snyk property that names a package manager.</summary>
    private const string PackageManagerProperty = "pkgManager";

    /// <summary>The Snyk property that holds a name.</summary>
    private const string NameProperty = "name";

    /// <summary>The Snyk property that holds a version.</summary>
    private const string VersionProperty = "version";

    /// <summary>The Snyk property that holds a dependency tree.</summary>
    private const string GraphProperty = "graph";

    /// <summary>Sends the publication requests.</summary>
    private static readonly HttpClient Client = new();

    /// <summary>Builds a process command without shell argument parsing.</summary>
    /// <param name="fileName">The tool executable.</param>
    /// <param name="workingDirectory">The checkout or project directory.</param>
    /// <param name="arguments">The separate command arguments.</param>
    /// <returns>The command to start.</returns>
    internal static ProcessStartInfo Command(string fileName, string workingDirectory, string[] arguments)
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
    /// <returns>
    /// The exit code and the Markdown description of the error, if the command failed. The exit code is
    /// <see cref="FeatureNotEnabled"/>, with no error, when Snyk reports that the organisation has not turned the product on.
    /// </returns>
    internal static async Task<(int ExitCode, string? Failure)> RunSnykAsync(
        string workingDirectory,
        string[] arguments,
        bool echo,
        CancellationToken cancellationToken)
    {
        var command = Command("snyk", workingDirectory, arguments);
        command.RedirectStandardOutput = true;
        command.RedirectStandardError = true;
        var result = await Process.RunAndCaptureTextAsync(command, cancellationToken);
        if (echo)
        {
            using var group = GitHubActions.Group("Snyk scan output");
            await Console.Out.WriteAsync(result.StandardOutput.AsMemory(), cancellationToken);
            await Console.Error.WriteAsync(result.StandardError.AsMemory(), cancellationToken);
        }

        var exitCode = result.ExitStatus.ExitCode;
        if (exitCode is NoFindings or HasFindings or NothingToScan)
        {
            return (exitCode, null);
        }

        // Snyk exits with the same code for every error, so only the error it names tells a product that is
        // turned off from a scan that broke.
        var output = $"{result.StandardOutput}\n{result.StandardError}";
        return output.Contains(FeatureNotEnabledCode, StringComparison.Ordinal)
            ? (FeatureNotEnabled, null)
            : (exitCode, DescribeFailure(output, echo));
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
        GitHubActions.Annotate(warning ? "warning" : "notice", status.Text, title: $"Snyk {title}");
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
                GitHubActions.Warning("Could not read the SARIF findings.", title: "Snyk summary");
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
            await GitHubActions.AppendSummaryAsync($"### Snyk: {title}\n\n{body}", cancellationToken);
        }

        if (comment.Path is not { } path)
        {
            return;
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $"<details>\n<summary>{comment.Badge} · {title}</summary>\n\n{body}</details>\n", cancellationToken);
    }

    /// <summary>Publishes one Snyk project per project file, holding the packages of all its target frameworks.</summary>
    /// <param name="graphs">The <c>snyk test --print-graph</c> command.</param>
    /// <param name="workspace">The checkout that project names are relative to.</param>
    /// <param name="destination">Where to publish.</param>
    /// <param name="cancellationToken">Cancels resolution and publication.</param>
    /// <returns>The number of projects published and the Markdown description of any failure.</returns>
    /// <remarks>
    /// <c>snyk monitor</c> creates a project for every target framework. This merges the graphs the CLI resolves
    /// for each project file and sends the result with the request <c>snyk monitor</c> itself makes, which is
    /// not part of Snyk's documented API.
    /// </remarks>
    internal static async Task<(int Published, string? Failure)> PublishDependenciesAsync(
        ProcessStartInfo graphs,
        string workspace,
        SnykDestination destination,
        CancellationToken cancellationToken)
    {
        graphs.RedirectStandardOutput = true;
        graphs.RedirectStandardError = true;
        var result = await Process.RunAndCaptureTextAsync(graphs, cancellationToken);
        if (result.ExitStatus.ExitCode is not NoFindings)
        {
            return (0, DescribeFailure($"{result.StandardOutput}\n{result.StandardError}", true));
        }

        var projects = await ReadGraphsAsync(result.StandardOutput, graphs.WorkingDirectory, workspace, cancellationToken);
        if (projects.Count is 0)
        {
            return (0, "Snyk printed no dependency graphs.");
        }

        var published = 0;
        var failures = new StringBuilder();
        foreach (var (manifest, graph) in projects)
        {
            var error = await SendAsync(destination, manifest, graph, cancellationToken);
            if (error is null)
            {
                published++;
                GitHubActions.Success($"Published {destination.Repository}:{manifest.Path}");
                continue;
            }

            GitHubActions.Warning($"{manifest.Path}: {error}", title: "Snyk publication", file: manifest.Path);
            _ = failures.AppendLine(CultureInfo.InvariantCulture, $"- {Escape(manifest.Path)}: {error}");
        }

        return (published, failures.Length is 0 ? null : failures.ToString());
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
        var lines = GitHubActions.StripAnsi(output).Split('\n', StringSplitOptions.TrimEntries);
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

    /// <summary>Reads every printed graph and merges those that belong to the same project file.</summary>
    /// <param name="output">The <c>--print-graph</c> output.</param>
    /// <param name="workingDirectory">The folder the printed paths are relative to.</param>
    /// <param name="workspace">The checkout that project names are relative to.</param>
    /// <param name="cancellationToken">Cancels reading the restore output.</param>
    /// <returns>The merged graph of each project file.</returns>
    private static async Task<Dictionary<SnykManifest, MergedGraph>> ReadGraphsAsync(
        string output,
        string workingDirectory,
        string workspace,
        CancellationToken cancellationToken)
    {
        var projects = new Dictionary<SnykManifest, MergedGraph>();
        var lines = output.Split('\n', StringSplitOptions.TrimEntries);
        for (var i = 0; i + TargetOffset < lines.Length; i++)
        {
            if (lines[i] is not GraphMarker || lines[i + TargetOffset - 1] is not TargetMarker)
            {
                continue;
            }

            using var graph = JsonDocument.Parse(lines[i + 1]);
            var path = await ProjectPathAsync(Path.GetFullPath(lines[i + TargetOffset], workingDirectory), workspace, cancellationToken);
            var manifest = new SnykManifest(graph.RootElement.GetProperty(PackageManagerProperty).GetProperty(NameProperty).GetString()!, path);
            ref var merged = ref CollectionsMarshal.GetValueRefOrAddDefault(projects, manifest, out _);
            merged ??= new();
            merged.Add(graph.RootElement);
        }

        return projects;
    }

    /// <summary>Names the project file behind a scanned manifest.</summary>
    /// <param name="manifestPath">The manifest Snyk scanned.</param>
    /// <param name="workspace">The checkout the result is relative to.</param>
    /// <param name="cancellationToken">Cancels reading the restore output.</param>
    /// <returns>The relative path, the same on every operating system.</returns>
    private static async Task<string> ProjectPathAsync(string manifestPath, string workspace, CancellationToken cancellationToken)
    {
        if (Path.GetFileName(manifestPath) is AssetsFileName)
        {
            await using var stream = File.OpenRead(manifestPath);
            using var assets = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            manifestPath = assets.RootElement.GetProperty("project").GetProperty("restore").GetProperty("projectPath").GetString()!;
        }

        return Path.GetRelativePath(workspace, manifestPath).Replace('\\', '/');
    }

    /// <summary>Creates or updates the Snyk project of one project file.</summary>
    /// <param name="destination">Where to publish.</param>
    /// <param name="manifest">The project.</param>
    /// <param name="graph">Its packages.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP status of a rejected request, or <see langword="null"/>.</returns>
    private static async Task<string?> SendAsync(
        SnykDestination destination,
        SnykManifest manifest,
        MergedGraph graph,
        CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        await using (var compressed = new GZipStream(buffer, CompressionLevel.Optimal, true))
        {
            await using var writer = new Utf8JsonWriter(compressed);
            WriteRequest(writer, destination, manifest, graph);
        }

        var body = buffer.ToArray();
        var api = (GetEnvironmentVariable("SNYK_API") is { Length: > 0 } configured ? configured : "https://api.snyk.io").TrimEnd('/');
        var version = api.EndsWith("/v1", StringComparison.Ordinal) ? string.Empty : "/v1";
        var address = new Uri($"{api}{version}/monitor/{manifest.PackageManager}/graph");
        var status = HttpStatusCode.OK;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, address);
            request.Headers.Authorization = new("token", GetEnvironmentVariable("SNYK_TOKEN"));
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
            request.Content.Headers.ContentEncoding.Add("gzip");
            using var response = await Client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            status = response.StatusCode;
            if (status is not (HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt * RetrySeconds), cancellationToken);
        }

        return $"HTTP {(int)status}";
    }

    /// <summary>Writes the monitor request.</summary>
    /// <param name="writer">The request body.</param>
    /// <param name="destination">Where to publish.</param>
    /// <param name="manifest">The project.</param>
    /// <param name="graph">Its packages.</param>
    private static void WriteRequest(Utf8JsonWriter writer, SnykDestination destination, SnykManifest manifest, MergedGraph graph)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("meta");
        writer.WriteString("method", "cli");
        writer.WriteString("id", destination.Repository);
        writer.WriteString(NameProperty, destination.Repository);
        writer.WriteString("projectName", destination.Repository);
        writer.WriteString(VersionProperty, RootVersion);
        if (GetEnvironmentVariable("SNYK_CFG_ORG") is { Length: > 0 } organisation)
        {
            writer.WriteString("org", organisation);
        }

        writer.WriteString("pluginName", $"snyk-{manifest.PackageManager}-plugin");
        writer.WriteBoolean("monitorGraph", true);
        writer.WriteBoolean("ci", true);
        writer.WriteEndObject();
        writer.WritePropertyName("depGraphJSON");
        graph.Write(writer, manifest.PackageManager, destination.Repository);
        writer.WriteStartObject("target");
        writer.WriteString("remoteUrl", destination.RemoteUrl);
        writer.WriteEndObject();
        writer.WriteString("targetFile", manifest.Path);
        writer.WriteString("targetReference", destination.Reference);
        writer.WriteEndObject();
    }

    /// <summary>The union of the dependency graphs of every target framework of one project file.</summary>
    private sealed class MergedGraph
    {
        /// <summary>Packages by package ID; two versions of a package are two entries.</summary>
        private readonly SortedDictionary<string, SnykPackage> _packages = new(StringComparer.Ordinal);

        /// <summary>Dependencies by node ID, which is the package ID for every node but the root.</summary>
        private readonly SortedDictionary<string, SortedSet<string>> _dependencies = new(StringComparer.Ordinal);

        /// <summary>Adds the packages and edges of one target framework.</summary>
        /// <param name="graph">A dependency graph.</param>
        internal void Add(JsonElement graph)
        {
            var tree = graph.GetProperty(GraphProperty);
            var rootNode = tree.GetProperty("rootNodeId").GetString()!;
            var packageByNode = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var node in tree.GetProperty(NodesProperty).EnumerateArray())
            {
                packageByNode[node.GetProperty(NodeIdProperty).GetString()!] = node.GetProperty(PackageIdProperty).GetString()!;
            }

            AddPackages(graph, packageByNode[rootNode]);
            foreach (var node in tree.GetProperty(NodesProperty).EnumerateArray())
            {
                var nodeId = node.GetProperty(NodeIdProperty).GetString()!;
                AddEdges(nodeId == rootNode ? RootNode : packageByNode[nodeId], node, packageByNode);
            }
        }

        /// <summary>Writes the merged graph in Snyk's dependency graph format.</summary>
        /// <param name="writer">The request body.</param>
        /// <param name="packageManager">The package manager.</param>
        /// <param name="rootName">The name of the project's own package.</param>
        internal void Write(Utf8JsonWriter writer, string packageManager, string rootName)
        {
            var rootPackage = $"{rootName}@{RootVersion}";
            writer.WriteStartObject();
            writer.WriteString("schemaVersion", "1.2.0");
            writer.WriteStartObject(PackageManagerProperty);
            writer.WriteString(NameProperty, packageManager);
            writer.WriteEndObject();
            writer.WriteStartArray("pkgs");
            WritePackage(writer, rootPackage, new(rootName, RootVersion));
            foreach (var (id, package) in _packages)
            {
                WritePackage(writer, id, package);
            }

            writer.WriteEndArray();
            WriteNodes(writer, rootPackage);
            writer.WriteEndObject();
        }

        /// <summary>Writes one entry of the package list.</summary>
        /// <param name="writer">The request body.</param>
        /// <param name="id">The package ID.</param>
        /// <param name="package">The package.</param>
        private static void WritePackage(Utf8JsonWriter writer, string id, SnykPackage package)
        {
            writer.WriteStartObject();
            writer.WriteString("id", id);
            writer.WriteStartObject("info");
            writer.WriteString(NameProperty, package.Name);
            writer.WriteString(VersionProperty, package.Version);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        /// <summary>Records every package of a graph except the project's own.</summary>
        /// <param name="graph">A dependency graph.</param>
        /// <param name="rootPackage">The project's own package ID.</param>
        private void AddPackages(JsonElement graph, string rootPackage)
        {
            foreach (var package in graph.GetProperty("pkgs").EnumerateArray())
            {
                var id = package.GetProperty("id").GetString()!;
                if (id == rootPackage)
                {
                    continue;
                }

                var info = package.GetProperty("info");
                _packages[id] = new(info.GetProperty(NameProperty).GetString()!, info.GetProperty(VersionProperty).GetString()!);
            }
        }

        /// <summary>Adds one node's dependencies to the merged node.</summary>
        /// <param name="from">The merged node ID.</param>
        /// <param name="node">The graph node.</param>
        /// <param name="packageByNode">The package ID of each node in the graph.</param>
        private void AddEdges(string from, JsonElement node, Dictionary<string, string> packageByNode)
        {
            if (!_dependencies.TryGetValue(from, out var dependencies))
            {
                dependencies = new(StringComparer.Ordinal);
                _dependencies.Add(from, dependencies);
            }

            foreach (var dependency in node.GetProperty("deps").EnumerateArray())
            {
                _ = dependencies.Add(packageByNode[dependency.GetProperty(NodeIdProperty).GetString()!]);
            }
        }

        /// <summary>Writes the merged nodes.</summary>
        /// <param name="writer">The request body.</param>
        /// <param name="rootPackage">The project's own package ID.</param>
        private void WriteNodes(Utf8JsonWriter writer, string rootPackage)
        {
            writer.WriteStartObject(GraphProperty);
            writer.WriteString("rootNodeId", RootNode);
            writer.WriteStartArray(NodesProperty);
            foreach (var (node, dependencies) in _dependencies)
            {
                writer.WriteStartObject();
                writer.WriteString(NodeIdProperty, node);
                writer.WriteString(PackageIdProperty, node is RootNode ? rootPackage : node);
                writer.WriteStartArray("deps");
                foreach (var dependency in dependencies)
                {
                    writer.WriteStartObject();
                    writer.WriteString(NodeIdProperty, dependency);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    /// <summary>Where a repository's dependency projects are published.</summary>
    /// <param name="Repository">The <c>owner/name</c> that starts every project name.</param>
    /// <param name="RemoteUrl">The repository address that identifies the Snyk target.</param>
    /// <param name="Reference">The target reference.</param>
    internal sealed record SnykDestination(string Repository, string RemoteUrl, string Reference);

    /// <summary>Identifies one Snyk project.</summary>
    /// <param name="PackageManager">The package manager Snyk resolved, such as <c>nuget</c>.</param>
    /// <param name="Path">The project file relative to the repository root, with forward slashes.</param>
    private sealed record SnykManifest(string PackageManager, string Path);

    /// <summary>A package in a dependency graph.</summary>
    /// <param name="Name">The package name.</param>
    /// <param name="Version">The package version.</param>
    private sealed record SnykPackage(string Name, string Version);
}
