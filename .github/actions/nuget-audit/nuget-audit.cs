#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ActionsCommon;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Lists the restored NuGet packages with known vulnerabilities or deprecations and reports them to GitHub.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code when a package is at or above the failing severity.</summary>
    private const int HasFindings = 1;

    /// <summary>The longest to wait for both package listings.</summary>
    private const int TimeoutMinutes = 15;

    /// <summary>The most rows each table shows in the job summary.</summary>
    private const int MaxRows = 50;

    /// <summary>The fail level that reports without failing.</summary>
    private const string NeverFail = "none";

    /// <summary>The title of this action's annotations.</summary>
    private const string Title = "NuGet audit";

    /// <summary>The JSON property that holds a package identifier.</summary>
    private const string IdProperty = "id";

    /// <summary>How the listing names a project that has not been restored.</summary>
    private const string Unrestored = "No assets file was found";

    /// <summary>The severities NuGet reports, from least to most severe.</summary>
    private static readonly string[] Severities = ["low", "moderate", "high", "critical"];

    /// <summary>Audits the packages of a solution, project or source folder.</summary>
    /// <param name="args">The source folder, the solution or project file, the failing severity and whether to skip unrestored projects.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var srcFolder, var solutionFile, var failLevelInput, var skipUnrestoredInput])
        {
            GitHubActions.Error("Expected the source folder, solution file, fail level and skip unrestored arguments.");
            return UsageError;
        }

        var failLevel = failLevelInput.Trim().ToLowerInvariant();
        if (failLevel is not NeverFail && Array.IndexOf(Severities, failLevel) < 0)
        {
            GitHubActions.Error($"The fail level '{failLevelInput}' is not one of low, moderate, high, critical or none.");
            return UsageError;
        }

        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());
        var folder = Path.GetFullPath(srcFolder, workspace);
        string[] target = solutionFile is "" ? [] : ["--project", Path.GetFullPath(solutionFile, folder)];
        var scope = solutionFile is "" ? srcFolder : solutionFile;
        var skipUnrestored = skipUnrestoredInput is "true";

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));
        GitHubActions.Step($"Auditing the NuGet packages of {scope}...");
        var vulnerable = await ListAsync(folder, target, ["--vulnerable", "--include-transitive"], skipUnrestored, timeout.Token).ConfigureAwait(false);
        var deprecated = await ListAsync(folder, target, ["--deprecated"], skipUnrestored, timeout.Token).ConfigureAwait(false);
        if (vulnerable is null || deprecated is null)
        {
            await GitHubActions.AppendSummaryAsync(
                $"### {GitHubActions.CautionIcon} NuGet audit: could not list the packages of {GitHubActions.EscapeMarkdownCell(scope)}\n\nSee the job log.\n\n",
                timeout.Token).ConfigureAwait(false);
            return HasFindings;
        }

        using (vulnerable)
        using (deprecated)
        {
            var findings = ReadVulnerabilities(vulnerable.RootElement, workspace);
            var deprecations = ReadDeprecations(deprecated.RootElement, workspace);
            var failing = Report(findings, deprecations, failLevel);
            await GitHubActions.AppendSummaryAsync(Summarise(scope, findings, deprecations, failLevel, failing), timeout.Token).ConfigureAwait(false);
            if (failing is 0)
            {
                return 0;
            }

            await GitHubActions.SetOutputsAsync([("findings", "true")], timeout.Token).ConfigureAwait(false);
            GitHubActions.Error($"{failing} NuGet package(s) have a known vulnerability of {failLevel} severity or above. See the job summary.", title: Title);
            return HasFindings;
        }
    }

    /// <summary>Runs one package listing and parses its JSON.</summary>
    /// <param name="folder">The folder that holds the solution or project.</param>
    /// <param name="target">The project option, or nothing to let dotnet find the solution.</param>
    /// <param name="options">The listing to produce.</param>
    /// <param name="skipUnrestored">Accepts a listing whose only errors are projects that were not restored.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The parsed listing, or null when the command failed or printed no JSON.</returns>
    private static async Task<JsonDocument?> ListAsync(
        string folder,
        string[] target,
        string[] options,
        bool skipUnrestored,
        CancellationToken cancellationToken)
    {
        var title = $"dotnet package list {string.Join(' ', options)}";

        // The build that precedes this step restored the packages, so the listing reads the existing assets.
        var start = new ProcessStartInfo("dotnet", ["package", "list", .. target, .. options, "--format", "json", "--no-restore"])
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var started = Stopwatch.GetTimestamp();
        var result = await Process.RunAndCaptureTextAsync(start, cancellationToken).ConfigureAwait(false);
        var duration = GitHubActions.FormatDuration(Stopwatch.GetElapsedTime(started));
        var exitCode = result.ExitStatus.ExitCode;
        if (ReadListing(result.StandardOutput, exitCode, skipUnrestored) is { } document)
        {
            ReportProblems(document.RootElement);
            GitHubActions.Success($"{title} ({duration})");
            return document;
        }

        using (GitHubActions.Group($"Output of {title}"))
        {
            await Console.Out.WriteLineAsync($"{result.StandardOutput}\n{result.StandardError}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        GitHubActions.Failure($"{title} failed with exit code {exitCode} ({duration})");
        GitHubActions.Error($"{title} did not produce a package listing (exit {exitCode}).", title: Title);
        return null;
    }

    /// <summary>Parses a listing that can be trusted.</summary>
    /// <param name="output">What the listing printed.</param>
    /// <param name="exitCode">Its exit code.</param>
    /// <param name="skipUnrestored">Accepts a failed listing whose only errors are projects that were not restored.</param>
    /// <returns>The listing, or null when it failed or printed no JSON.</returns>
    private static JsonDocument? ReadListing(string output, int exitCode, bool skipUnrestored)
    {
        if (exitCode is not 0 && !skipUnrestored)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            // The caller writes the output to the log.
            return null;
        }

        if (exitCode is 0 || HasOnlyUnrestoredErrors(document.RootElement))
        {
            return document;
        }

        document.Dispose();
        return null;
    }

    /// <summary>Checks that a failed listing failed only because some projects were not restored.</summary>
    /// <param name="listing">The parsed listing.</param>
    /// <returns>True when there is an error and every error is such a project.</returns>
    private static bool HasOnlyUnrestoredErrors(JsonElement listing)
    {
        var found = false;
        foreach (var problem in ReadArray(listing, "problems"))
        {
            if (ReadString(problem, "level") is not "error")
            {
                continue;
            }

            if (!ReadString(problem, "text").StartsWith(Unrestored, StringComparison.Ordinal))
            {
                return false;
            }

            found = true;
        }

        return found;
    }

    /// <summary>Writes the problems the listing reports, such as a project that was not restored.</summary>
    /// <param name="listing">The parsed listing.</param>
    private static void ReportProblems(JsonElement listing)
    {
        foreach (var problem in ReadArray(listing, "problems"))
        {
            GitHubActions.Warning(ReadString(problem, "text"), title: Title, file: ReadString(problem, "project"));
        }
    }

    /// <summary>Collects the vulnerable packages, one entry per package version and advisory.</summary>
    /// <param name="listing">The parsed vulnerable listing.</param>
    /// <param name="workspace">The checkout that project paths are shown relative to.</param>
    /// <returns>The findings, most severe first.</returns>
    private static List<Finding> ReadVulnerabilities(JsonElement listing, string workspace)
    {
        Dictionary<string, Finding> findings = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var (project, package, direct) in ReadPackages(listing, workspace))
        {
            var id = ReadString(package, IdProperty);
            var version = ReadString(package, "resolvedVersion");
            foreach (var vulnerability in ReadArray(package, "vulnerabilities"))
            {
                var advisory = ReadString(vulnerability, "advisoryurl");
                ref var finding = ref CollectionsMarshal.GetValueRefOrAddDefault(findings, $"{id}|{version}|{advisory}", out _);
                finding ??= new(id, version, ReadString(vulnerability, "severity"), advisory);
                finding.AddUse(project, direct);
            }
        }

        List<Finding> ordered = [.. findings.Values];
        ordered.Sort(static (left, right) =>
            Rank(right.Detail) is var rank && rank != Rank(left.Detail)
                ? rank.CompareTo(Rank(left.Detail))
                : string.CompareOrdinal(left.Id, right.Id));
        return ordered;
    }

    /// <summary>Collects the deprecated packages, one entry per package version.</summary>
    /// <param name="listing">The parsed deprecated listing.</param>
    /// <param name="workspace">The checkout that project paths are shown relative to.</param>
    /// <returns>The deprecated packages, by name.</returns>
    private static List<Finding> ReadDeprecations(JsonElement listing, string workspace)
    {
        Dictionary<string, Finding> findings = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var (project, package, direct) in ReadPackages(listing, workspace))
        {
            List<string> reasons = [];
            foreach (var reason in ReadArray(package, "deprecationReasons"))
            {
                reasons.Add(reason.GetString() ?? string.Empty);
            }

            if (reasons.Count is 0)
            {
                continue;
            }

            var id = ReadString(package, IdProperty);
            var version = ReadString(package, "resolvedVersion");
            var alternative = package.TryGetProperty("alternativePackage", out var replacement) && replacement.ValueKind is JsonValueKind.Object
                ? $"{ReadString(replacement, IdProperty)} {ReadString(replacement, "versionRange")}".Trim()
                : string.Empty;
            ref var finding = ref CollectionsMarshal.GetValueRefOrAddDefault(findings, $"{id}|{version}", out _);
            finding ??= new(id, version, string.Join(", ", reasons), alternative);
            finding.AddUse(project, direct);
        }

        List<Finding> ordered = [.. findings.Values];
        ordered.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        return ordered;
    }

    /// <summary>Walks every package of every project and target framework in a listing.</summary>
    /// <param name="listing">The parsed listing.</param>
    /// <param name="workspace">The checkout that project paths are shown relative to.</param>
    /// <returns>Each package with its project and whether the project references it directly.</returns>
    private static List<(string Project, JsonElement Package, bool Direct)> ReadPackages(JsonElement listing, string workspace)
    {
        List<(string Project, JsonElement Package, bool Direct)> packages = [];
        foreach (var project in ReadArray(listing, "projects"))
        {
            var path = GitHubActions.NormalizeFilePath(ReadString(project, "path"), workspace);
            foreach (var framework in ReadArray(project, "frameworks"))
            {
                foreach (var package in ReadArray(framework, "topLevelPackages"))
                {
                    packages.Add((path, package, true));
                }

                foreach (var package in ReadArray(framework, "transitivePackages"))
                {
                    packages.Add((path, package, false));
                }
            }
        }

        return packages;
    }

    /// <summary>Writes each finding to the log and annotates the vulnerable packages.</summary>
    /// <param name="findings">The vulnerable packages.</param>
    /// <param name="deprecations">The deprecated packages.</param>
    /// <param name="failLevel">The lowest severity that fails the audit, or none.</param>
    /// <returns>The number of vulnerable packages at or above the failing severity.</returns>
    private static int Report(List<Finding> findings, List<Finding> deprecations, string failLevel)
    {
        var failing = 0;
        var threshold = Array.IndexOf(Severities, failLevel);
        foreach (var finding in findings)
        {
            var fails = threshold >= 0 && Rank(finding.Detail) >= threshold;
            var message = $"{finding.Id} {finding.Version} has a known {finding.Detail.ToLowerInvariant()} severity vulnerability: {finding.Link}";
            GitHubActions.Annotate(fails ? "error" : "warning", message, title: "Vulnerable NuGet package", new(First(finding.Projects)));
            if (fails)
            {
                GitHubActions.Failure(message);
                failing++;
                continue;
            }

            GitHubActions.Caution(message);
        }

        foreach (var deprecation in deprecations)
        {
            var alternative = deprecation.Link.Length is 0 ? string.Empty : $" Use {deprecation.Link}.";
            GitHubActions.Caution($"{deprecation.Id} {deprecation.Version} is deprecated ({deprecation.Detail}).{alternative}");
        }

        if (findings.Count is 0)
        {
            GitHubActions.Success("No package has a known vulnerability.");
        }

        if (deprecations.Count is 0)
        {
            GitHubActions.Success("No directly referenced package is deprecated.");
        }

        return failing;
    }

    /// <summary>Builds the job summary for the audit.</summary>
    /// <param name="scope">The audited solution, project or folder.</param>
    /// <param name="findings">The vulnerable packages.</param>
    /// <param name="deprecations">The deprecated packages.</param>
    /// <param name="failLevel">The lowest severity that fails the audit, or none.</param>
    /// <param name="failing">The number of packages at or above the failing severity.</param>
    /// <returns>The Markdown summary.</returns>
    private static string Summarise(string scope, List<Finding> findings, List<Finding> deprecations, string failLevel, int failing)
    {
        var icon = findings.Count + deprecations.Count > 0 ? GitHubActions.CautionIcon : GitHubActions.PassedIcon;
        if (failing > 0)
        {
            icon = GitHubActions.FailedIcon;
        }

        var summary = new StringBuilder().Append(
            CultureInfo.InvariantCulture,
            $"### {icon} NuGet audit: {findings.Count} vulnerable and {deprecations.Count} deprecated package(s) in {GitHubActions.EscapeMarkdownCell(scope)}\n\n");
        _ = failLevel is NeverFail
            ? summary.Append("Findings are reported and do not fail the job.\n\n")
            : summary.Append(CultureInfo.InvariantCulture, $"Vulnerabilities of {failLevel} severity or above fail the job: {failing} found.\n\n");

        List<string[]> rows = [];
        foreach (var finding in findings)
        {
            rows.Add(
            [
                GitHubActions.EscapeMarkdownCell(finding.Detail),
                $"`{GitHubActions.EscapeMarkdownCell(finding.Id)}`",
                GitHubActions.EscapeMarkdownCell(finding.Version),
                finding.Direct ? "direct" : "transitive",
                Uri.TryCreate(finding.Link, UriKind.Absolute, out var advisory) && advisory.Scheme == Uri.UriSchemeHttps ? $"[advisory]({advisory.AbsoluteUri})" : "-",
                finding.Projects.Count.ToString(CultureInfo.InvariantCulture),
            ]);
        }

        AppendTable(summary, ["Severity", "Package", "Version", "Reference", "Advisory", "Projects"], rows);
        rows = [];
        foreach (var deprecation in deprecations)
        {
            rows.Add(
            [
                $"`{GitHubActions.EscapeMarkdownCell(deprecation.Id)}`",
                GitHubActions.EscapeMarkdownCell(deprecation.Version),
                GitHubActions.EscapeMarkdownCell(deprecation.Detail),
                deprecation.Link.Length is 0 ? "-" : GitHubActions.EscapeMarkdownCell(deprecation.Link),
                deprecation.Projects.Count.ToString(CultureInfo.InvariantCulture),
            ]);
        }

        AppendTable(summary, ["Deprecated package", "Version", "Reason", "Use instead", "Projects"], rows);
        return summary.ToString();
    }

    /// <summary>Appends a table of already escaped cells, cut to the row limit.</summary>
    /// <param name="summary">The summary to append to.</param>
    /// <param name="headers">The column titles.</param>
    /// <param name="rows">The escaped rows.</param>
    private static void AppendTable(StringBuilder summary, string[] headers, List<string[]> rows)
    {
        var total = rows.Count;
        if (total > MaxRows)
        {
            rows.RemoveRange(MaxRows, total - MaxRows);
        }

        int[] raw = [.. Enumerable.Range(0, headers.Length)];
        _ = summary.Append(GitHubActions.MarkdownTable(headers, rows, raw));
        if (total > MaxRows)
        {
            _ = summary.Append(CultureInfo.InvariantCulture, $"Showing {MaxRows} of {total}. The job log lists the rest.\n\n");
        }
    }

    /// <summary>Ranks a severity so that a higher rank is more severe.</summary>
    /// <param name="severity">The severity NuGet reported.</param>
    /// <returns>The rank, or the highest rank for a severity this script does not know.</returns>
    private static int Rank(string severity) =>
        Array.IndexOf(Severities, severity.ToLowerInvariant()) is var rank and >= 0 ? rank : Severities.Length;

    /// <summary>Picks the first project in ordinal order, so the annotation lands on the same file every run.</summary>
    /// <param name="projects">The projects that use a package.</param>
    /// <returns>The first project path, or null when there is none.</returns>
    private static string? First(SortedSet<string> projects) => projects.Count is 0 ? null : projects.Min;

    /// <summary>Reads an array property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The array items, or nothing when the property is missing or not an array.</returns>
    private static JsonElement.ArrayEnumerator ReadArray(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind is JsonValueKind.Array
            ? array.EnumerateArray()
            : default;

    /// <summary>Reads a string property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The text, or empty when the property is missing or not a string.</returns>
    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>One vulnerable or deprecated package version.</summary>
    /// <param name="id">The package identifier.</param>
    /// <param name="version">The resolved version.</param>
    /// <param name="detail">The severity of a vulnerability, or the reasons for a deprecation.</param>
    /// <param name="link">The advisory address of a vulnerability, or the replacement for a deprecated package.</param>
    private sealed class Finding(string id, string version, string detail, string link)
    {
        /// <summary>Gets the package identifier.</summary>
        public string Id { get; } = id;

        /// <summary>Gets the resolved version.</summary>
        public string Version { get; } = version;

        /// <summary>Gets the severity of a vulnerability, or the reasons for a deprecation.</summary>
        public string Detail { get; } = detail;

        /// <summary>Gets the advisory address of a vulnerability, or the replacement for a deprecated package.</summary>
        public string Link { get; } = link;

        /// <summary>Gets the projects that use the package.</summary>
        public SortedSet<string> Projects { get; } = [with(StringComparer.Ordinal)];

        /// <summary>Gets a value indicating whether any project references the package directly.</summary>
        public bool Direct { get; private set; }

        /// <summary>Records one more project that uses the package.</summary>
        /// <param name="project">The project path.</param>
        /// <param name="direct">Whether that project references the package directly.</param>
        public void AddUse(string project, bool direct)
        {
            Direct |= direct;
            _ = Projects.Add(project);
        }
    }
}
