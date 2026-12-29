#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs
#:include ../MemoryPeakTracker.cs
#:include ../MemoryWatch.cs
#:include TestModule.cs
#:include TestModules.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#:package Microsoft.Extensions.FileSystemGlobbing

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using ActionsCommon;
using Microsoft.Extensions.FileSystemGlobbing;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Runs the solution's tests on Microsoft Testing Platform with native coverage.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code for a missing test configuration or an empty project selection.</summary>
    private const int Failure = 1;

    /// <summary>The dotnet test option that names the solution.</summary>
    private const string SolutionOption = "--solution";

    /// <summary>The attribute holding a project's path in a .slnx file.</summary>
    private const string ProjectPathAttribute = "Path";

    /// <summary>The most coverage reports listed in the job summary.</summary>
    private const int MaxCoverageRows = 40;

    /// <summary>The most assembly names shown for one coverage report.</summary>
    private const int MaxAssembliesShown = 4;

    /// <summary>Turns a fraction into a percentage.</summary>
    private const double Percent = 100.0;

    /// <summary>Finds coverage reports in the solution folder and below, hidden folders included.</summary>
    private static readonly EnumerationOptions CoverageSearch = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Finds solution files in the solution folder, hidden ones included.</summary>
    private static readonly EnumerationOptions SolutionSearch = new() { AttributesToSkip = 0 };

    /// <summary>Runs dotnet test over the solution or the chosen projects.</summary>
    /// <param name="args">
    /// The source folder, solution file, configuration, detailed logging flag, test timeout, test project globs, crash dump flag
    /// and whether to run the built test applications directly.
    /// </param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var srcFolder, var solutionFile, var configuration, var detailedLogging, var testTimeout, var testProjects, var collectCrashDumps, var runDirectly])
        {
            GitHubActions.Error("Expected the source folder, solution file, configuration, detailed logging, test timeout, test projects, crash dump and direct run arguments.");
            return UsageError;
        }

        if (WorkspaceFolder(srcFolder) is not { } folder)
        {
            return UsageError;
        }

        if (!File.Exists(Path.Combine(folder, "testconfig.json")))
        {
            GitHubActions.Error($"MTP requires '{srcFolder}/testconfig.json' (manages coverage and execution). "
                + "See https://learn.microsoft.com/en-us/dotnet/core/testing/microsoft-testing-platform-extensions-code-coverage");
            return Failure;
        }

        var solutionPath = solutionFile is not "" ? Path.GetFullPath(solutionFile, folder) : FindSolution(folder);
        var target = solutionPath;

        var patterns = testProjects.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns is not [])
        {
            if (solutionPath is null)
            {
                GitHubActions.Error("test-projects needs a solution to choose projects from; set solution-file.");
                return Failure;
            }

            if (WriteProjectFilter(solutionPath, patterns) is not { } filterPath)
            {
                return Failure;
            }

            target = filterPath;
        }

        // No --results-directory: parallel test hosts sharing one directory collide on log_<ts>.diag names.
        string[] options = [.. RunOptions(detailedLogging, testTimeout, collectCrashDumps), "--coverage", "--coverage-output-format", "cobertura"];
        var startedAt = TimeProvider.System.GetUtcNow().UtcDateTime;
        var started = Stopwatch.GetTimestamp();
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        List<string[]> memory = [];
        var exitCode = string.Equals(runDirectly, "true", StringComparison.OrdinalIgnoreCase)
            ? await RunTestsAsync(folder, target, configuration, options, memory, cancellation.Token).ConfigureAwait(false)
            : await RunSolutionAsync(folder, target, configuration, options, memory, cancellation.Token).ConfigureAwait(false);
        WriteSummary(folder, $"{srcFolder} ({configuration})", exitCode, Stopwatch.GetElapsedTime(started), startedAt);
        await GitHubActions.AppendSummaryAsync($"\n{GitHubActions.MarkdownTable(MemoryWatch.Headers, memory)}\n{MemoryWatch.Note}\n\n", cancellation.Token)
            .ConfigureAwait(false);
        return exitCode;
    }

    /// <summary>Runs dotnet test over the solution, which evaluates the projects itself and then starts them.</summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="target">The solution or solution filter to test, or null to find it in the folder.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="options">The test options.</param>
    /// <param name="memory">Receives the memory row of the step.</param>
    /// <param name="cancellationToken">Cancels the processes.</param>
    /// <returns>The exit code.</returns>
    private static async Task<int> RunSolutionAsync(
        string folder,
        string? target,
        string configuration,
        string[] options,
        List<string[]> memory,
        CancellationToken cancellationToken)
    {
        using var watch = MemoryWatch.Start(cancellationToken);
        var exitCode = await RunSolutionTestsAsync(folder, target, configuration, options, cancellationToken).ConfigureAwait(false);
        memory.Add(await watch.ReportAsync("Run the tests").ConfigureAwait(false));
        return exitCode;
    }

    /// <summary>Starts dotnet test over the solution without building it.</summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="target">The solution or solution filter to test, or null to find it in the folder.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="options">The test options.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The exit code.</returns>
    private static Task<int> RunSolutionTestsAsync(string folder, string? target, string configuration, string[] options, CancellationToken cancellationToken)
    {
        string[] solution = target is null ? [] : [SolutionOption, target];
        return RunDotnetTestAsync(
            folder,
            $"Run tests in {Path.GetFileName(folder)} ({configuration})",
            ["test", .. solution, "--no-build", "--configuration", configuration, .. options],
            cancellationToken);
    }

    /// <summary>
    /// Runs the built test applications with --test-modules, so dotnet test does not evaluate the projects itself. A project
    /// that needs more than a file to run makes the whole run go through dotnet test --solution.
    /// </summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="target">The solution or solution filter to test, or null to find it in the folder.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="options">The test options.</param>
    /// <param name="memory">Receives the memory row of each step.</param>
    /// <param name="cancellationToken">Cancels the processes.</param>
    /// <returns>The first exit code that is not success, or success.</returns>
    private static async Task<int> RunTestsAsync(
        string folder,
        string? target,
        string configuration,
        string[] options,
        List<string[]> memory,
        CancellationToken cancellationToken)
    {
        int listExit;
        List<TestModule> modules;
        using (var listWatch = MemoryWatch.Start(cancellationToken))
        {
            (listExit, modules) = await TestModules.ListAsync(folder, target, configuration, cancellationToken).ConfigureAwait(false);
            memory.Add(await listWatch.ReportAsync("List the test applications").ConfigureAwait(false));
        }

        if (listExit is not 0)
        {
            return listExit;
        }

        if (!CanRun(modules))
        {
            return Failure;
        }

        using var watch = MemoryWatch.Start(cancellationToken);
        var exitCode = await RunModulesAsync(folder, target, configuration, options, modules, cancellationToken).ConfigureAwait(false);
        memory.Add(await watch.ReportAsync("Run the tests").ConfigureAwait(false));
        return exitCode;
    }

    /// <summary>Runs the listed modules.</summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="target">The solution or solution filter, or null to find it in the folder.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="options">The test options.</param>
    /// <param name="modules">The listed modules.</param>
    /// <param name="cancellationToken">Cancels the processes.</param>
    /// <returns>The first exit code that is not success, or success.</returns>
    private static async Task<int> RunModulesAsync(
        string folder,
        string? target,
        string configuration,
        string[] options,
        List<TestModule> modules,
        CancellationToken cancellationToken)
    {
        if (NeedsProjectMode(modules, folder))
        {
            return await RunSolutionTestsAsync(folder, target, configuration, options, cancellationToken).ConfigureAwait(false);
        }

        var title = $"Run tests in {Path.GetFileName(folder)} ({configuration})";

        GitHubActions.Step($"Running {modules.Count} test application(s):");
        foreach (var module in modules)
        {
            GitHubActions.Detail(module.TargetFramework, TestModules.ModuleFile(module));
        }

        var (root, runs) = TestModules.PlanRuns(modules);
        var exitCode = 0;
        foreach (var patterns in runs)
        {
            var runExit = await RunDotnetTestAsync(folder, title, ["test", "--test-modules", patterns, "--root-directory", root, .. options], cancellationToken)
                .ConfigureAwait(false);
            exitCode = exitCode is 0 ? runExit : exitCode;
        }

        return exitCode;
    }

    /// <summary>Reports the listed projects that cannot run: none at all, a VSTest project, or one that is not built.</summary>
    /// <param name="modules">The listed modules.</param>
    /// <returns>True when every module can run.</returns>
    private static bool CanRun(List<TestModule> modules)
    {
        if (modules is [])
        {
            GitHubActions.Error("No test project was found to run.");
            return false;
        }

        foreach (var module in modules)
        {
            if (!module.IsTestingPlatformApplication)
            {
                GitHubActions.Error($"{module.Project} ({module.TargetFramework}) is a VSTest project. Only Microsoft Testing Platform projects run here.");
                return false;
            }

            if (File.Exists(TestModules.ModuleFile(module)))
            {
                continue;
            }

            GitHubActions.Error($"{module.Project} ({module.TargetFramework}) is not built: {TestModules.ModuleFile(module)} is missing.");
            return false;
        }

        return true;
    }

    /// <summary>Checks for a module that --test-modules cannot run as dotnet test would run its project.</summary>
    /// <param name="modules">The listed modules.</param>
    /// <param name="folder">The solution folder.</param>
    /// <returns>True when the run has to go through the solution.</returns>
    private static bool NeedsProjectMode(List<TestModule> modules, string folder)
    {
        foreach (var module in modules)
        {
            if (TestModules.UnsupportedReason(module, folder) is not { } reason)
            {
                continue;
            }

            GitHubActions.Caution($"{module.Project} {reason}, which --test-modules cannot apply. The tests run with dotnet test --solution instead.");
            return true;
        }

        return false;
    }

    /// <summary>Runs dotnet test in the solution folder, where global.json selects the test platform.</summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="title">The log group title.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The exit code.</returns>
    private static Task<int> RunDotnetTestAsync(string folder, string title, string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // An app host started from --test-modules finds the runtime through DOTNET_ROOT.
        if (GetEnvironmentVariable("DOTNET_ROOT") is not { Length: > 0 } && GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host)
        {
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        }

        return GitHubActions.RunGroupAsync(title, start, cancellationToken: cancellationToken);
    }

    /// <summary>Writes the test result and the coverage of each report from this run to the log and the job summary.</summary>
    /// <param name="folder">The solution folder the reports are under.</param>
    /// <param name="scope">The tested folder and configuration.</param>
    /// <param name="exitCode">The exit code of dotnet test.</param>
    /// <param name="elapsed">How long the tests ran.</param>
    /// <param name="startedAt">When the tests started, to leave out reports from earlier runs.</param>
    private static void WriteSummary(string folder, string scope, int exitCode, TimeSpan elapsed, DateTime startedAt)
    {
        var reports = Directory.GetFiles(folder, "*.cobertura.xml", CoverageSearch);
        Array.Sort(reports, StringComparer.Ordinal);
        List<string[]> rows = [];
        foreach (var report in reports)
        {
            if (File.GetLastWriteTimeUtc(report) < startedAt || ReadCoverage(report) is not { } coverage)
            {
                continue;
            }

            var (assemblies, lines, branches) = coverage;
            GitHubActions.Info($"Coverage of {assemblies}: lines {lines}, branches {branches}");
            rows.Add([assemblies, lines, branches]);
        }

        var runner = $"{GetEnvironmentVariable("RUNNER_OS")} {GetEnvironmentVariable("RUNNER_ARCH")}".Trim();
        var where = runner.Length == 0 ? string.Empty : $" on {runner}";
        var summary = new StringBuilder(
            $"### {GitHubActions.StatusIcon(exitCode is 0)} Tests: {GitHubActions.EscapeMarkdownCell(scope)}{where} in {GitHubActions.FormatDuration(elapsed)}\n\n");
        if (exitCode is not 0)
        {
            _ = summary.Append(CultureInfo.InvariantCulture, $"`dotnet test` exited with code {exitCode}. The job log and the test report list the failures.\n\n");
        }

        if (rows.Count > MaxCoverageRows)
        {
            _ = summary.Append(CultureInfo.InvariantCulture, $"Showing {MaxCoverageRows} of {rows.Count} coverage reports.\n\n");
            rows.RemoveRange(MaxCoverageRows, rows.Count - MaxCoverageRows);
        }

        GitHubActions.AppendSummary(summary.Append(GitHubActions.MarkdownTable(["Assemblies in the coverage report", "Lines", "Branches"], rows)).ToString());
    }

    /// <summary>Reads the covered assemblies and the line and branch coverage of a Cobertura report.</summary>
    /// <param name="report">The report path.</param>
    /// <returns>The assembly names and the formatted coverage, or null when the file is not a Cobertura report.</returns>
    private static (string Assemblies, string Lines, string Branches)? ReadCoverage(string report)
    {
        try
        {
            using var reader = XmlReader.Create(report, new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            if (reader.MoveToContent() is not XmlNodeType.Element || reader.LocalName is not "coverage")
            {
                return null;
            }

            var lines = FormatCoverage(reader, "line-rate", "lines-covered", "lines-valid");
            var branches = FormatCoverage(reader, "branch-rate", "branches-covered", "branches-valid");

            // Tests share one results folder, so the assemblies a report covers are what tells the reports apart.
            List<string> assemblies = [];
            var more = reader.Read();
            while (more)
            {
                if (reader.NodeType is not XmlNodeType.Element || reader.LocalName is not "package")
                {
                    more = reader.Read();
                    continue;
                }

                assemblies.Add(reader.GetAttribute("name") ?? string.Empty);

                // Skip leaves the reader on the node after the package, which can be the next package.
                reader.Skip();
                more = !reader.EOF;
            }

            return (DescribeAssemblies(assemblies), lines, branches);
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            GitHubActions.Caution($"Could not read the coverage report {report}: {exception.Message}");
            return null;
        }
    }

    /// <summary>Lists the first assemblies of a report and counts the rest.</summary>
    /// <param name="assemblies">The assembly names in report order.</param>
    /// <returns>The short list.</returns>
    private static string DescribeAssemblies(List<string> assemblies)
    {
        if (assemblies.Count is 0)
        {
            return "(no assemblies)";
        }

        var shown = string.Join(", ", assemblies[..Math.Min(assemblies.Count, MaxAssembliesShown)]);
        return assemblies.Count > MaxAssembliesShown ? $"{shown} and {assemblies.Count - MaxAssembliesShown} more" : shown;
    }

    /// <summary>Formats one coverage measure as a percentage with its counts when the report has them.</summary>
    /// <param name="reader">The reader positioned on the coverage element.</param>
    /// <param name="rate">The attribute holding the covered fraction.</param>
    /// <param name="covered">The attribute holding the covered count.</param>
    /// <param name="valid">The attribute holding the total count.</param>
    /// <returns>The coverage text, or a dash when the report does not hold the measure.</returns>
    private static string FormatCoverage(XmlReader reader, string rate, string covered, string valid)
    {
        if (long.TryParse(reader.GetAttribute(covered), NumberStyles.None, CultureInfo.InvariantCulture, out var coveredCount)
            && long.TryParse(reader.GetAttribute(valid), NumberStyles.None, CultureInfo.InvariantCulture, out var validCount))
        {
            return validCount is 0
                ? "-"
                : string.Create(CultureInfo.InvariantCulture, $"{Percent * coveredCount / validCount:0.0}% ({coveredCount:N0} of {validCount:N0})");
        }

        return double.TryParse(reader.GetAttribute(rate), NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)
            ? string.Create(CultureInfo.InvariantCulture, $"{Percent * fraction:0.0}%")
            : "-";
    }

    /// <summary>Chooses the optional test run arguments.</summary>
    /// <param name="detailedLogging">"true" to write diagnostic logs.</param>
    /// <param name="testTimeout">The global test timeout, or empty for none.</param>
    /// <param name="collectCrashDumps">"true" to write a dump when a test host crashes.</param>
    /// <returns>The arguments.</returns>
    private static string[] RunOptions(string detailedLogging, string testTimeout, string collectCrashDumps)
    {
        // --verbosity is VSTest-only and ignored by MTP. Synchronous writes keep the log when the runner kills a hung test.
        string[] diagnostics = detailedLogging is "true"
            ? ["--diagnostic", "--diagnostic-verbosity", "Trace", "--diagnostic-synchronous-write", "--log-level", "Trace", "--output", "Detailed"]
            : [];

        string[] timeout = testTimeout is "" ? [] : ["--timeout", testTimeout];

        // A mini dump keeps the artifact small and still holds the stacks of the thread that crashed.
        string[] crashDumps = collectCrashDumps is "true" ? ["--crashdump", "--crashdump-type", "Mini"] : [];

        return [.. diagnostics, .. timeout, .. crashDumps];
    }

    /// <summary>Writes a solution filter holding the solution's projects that match the globs.</summary>
    /// <param name="solutionPath">The solution or solution filter to choose from.</param>
    /// <param name="patterns">The globs; a leading '!' excludes.</param>
    /// <returns>The written filter's path, or null when no project matches.</returns>
    private static string? WriteProjectFilter(string solutionPath, string[] patterns)
    {
        var (baseSolution, listed) = ListProjects(solutionPath);
        var root = Path.GetDirectoryName(Path.GetFullPath(baseSolution))!;
        List<string> candidates = [with(listed.Count)];
        foreach (var path in listed.Keys)
        {
            candidates.Add(Path.Combine(root, path));
        }

        // Match the solution's own project list in memory; nothing is read from disk.
        List<string> projects = [];
        foreach (var match in CreateMatcher(patterns).Match(root, candidates).Files)
        {
            projects.Add(listed[match.Path]);
        }

        if (projects is [])
        {
            GitHubActions.Error($"No project in {baseSolution} matches test-projects: {string.Join(", ", patterns)}");
            return null;
        }

        // A solution filter keeps dotnet test running the chosen projects in parallel, as it does for the whole solution.
        var filterPath = Path.Combine(root, "ci-test-projects.slnf");
        File.WriteAllBytes(filterPath, JsonSerializer.SerializeToUtf8Bytes(new(new(Path.GetFileName(baseSolution), [.. projects])), SolutionFilterContext.Default.SolutionFilter));

        GitHubActions.Step($"Testing {projects.Count} project(s) matching test-projects:");
        foreach (var project in projects)
        {
            GitHubActions.Detail("Project", project);
        }

        return filterPath;
    }

    /// <summary>Builds a case-insensitive glob matcher.</summary>
    /// <param name="patterns">The globs; a leading '!' excludes.</param>
    /// <returns>The matcher.</returns>
    private static Matcher CreateMatcher(string[] patterns)
    {
        Matcher matcher = new(StringComparison.OrdinalIgnoreCase);
        foreach (var pattern in patterns)
        {
            _ = pattern.StartsWith('!', StringComparison.Ordinal) ? matcher.AddExclude(pattern[1..]) : matcher.AddInclude(pattern);
        }

        return matcher;
    }

    /// <summary>Lists the projects to choose from, keyed by their forward-slash path.</summary>
    /// <param name="solutionPath">The solution or solution filter.</param>
    /// <returns>The solution the project paths are relative to, and the projects as listed.</returns>
    private static (string BaseSolution, Dictionary<string, string> Projects) ListProjects(string solutionPath)
    {
        // A solution filter lists its projects relative to its base solution, so match against that solution.
        List<string>? filtered = null;
        if (solutionPath.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
        {
            var filter = JsonSerializer.Deserialize(File.ReadAllBytes(solutionPath), SolutionFilterContext.Default.SolutionFilter)!;
            filtered = [.. filter.Solution.Projects];
            solutionPath = Path.Combine(Path.GetDirectoryName(solutionPath) ?? string.Empty, filter.Solution.Path);
        }

        Dictionary<string, string> listed = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var project in filtered ?? SolutionProjects(solutionPath))
        {
            listed[project.Replace('\\', '/')] = project;
        }

        return (solutionPath, listed);
    }

    /// <summary>Lists the project paths as the solution lists them, relative to the solution's folder.</summary>
    /// <param name="solutionPath">The .slnx or .sln file.</param>
    /// <returns>The project paths.</returns>
    private static List<string> SolutionProjects(string solutionPath)
    {
        List<string> projects = [];
        if (solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = XmlReader.Create(solutionPath, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
            {
                if (reader is { NodeType: XmlNodeType.Element, LocalName: "Project" } && reader.GetAttribute(ProjectPathAttribute) is { } path)
                {
                    projects.Add(path);
                }
            }

            return projects;
        }

        for (var match = SlnProject().Match(File.ReadAllText(solutionPath)); match.Success; match = match.NextMatch())
        {
            projects.Add(match.Groups[1].Value);
        }

        return projects;
    }

    /// <summary>Finds the solution in the source folder, preferring .slnx over .sln.</summary>
    /// <param name="folder">The source folder.</param>
    /// <returns>The first solution in ordinal order, or null when there is none.</returns>
    private static string? FindSolution(string folder)
    {
        foreach (var pattern in (ReadOnlySpan<string>)["*.slnx", "*.sln"])
        {
            string? first = null;
            foreach (var file in Directory.EnumerateFiles(folder, pattern, SolutionSearch))
            {
                if (first is null || string.CompareOrdinal(file, first) < 0)
                {
                    first = file;
                }
            }

            if (first is not null)
            {
                return first;
            }
        }

        return null;
    }

    /// <summary>Matches a project line in a .sln file, capturing the project path.</summary>
    /// <returns>The regular expression.</returns>
    [GeneratedRegex("^Project\\(\"[^\"]*\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"([^\"]+\\.[a-z]+proj)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SlnProject();

    /// <summary>Resolves a folder inside the workspace.</summary>
    /// <param name="relative">The folder, relative to GITHUB_WORKSPACE.</param>
    /// <returns>The full folder path, or null if it is outside the workspace.</returns>
    private static string? WorkspaceFolder(string relative)
    {
        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        var folder = Path.GetFullPath(relative, workspace);
        var inside = Path.GetRelativePath(workspace, folder);
        if (inside == ".." || inside.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) || Path.IsPathRooted(inside))
        {
            GitHubActions.Error($"The folder '{relative}' is outside the workspace.");
            return null;
        }

        return folder;
    }

    /// <summary>Source-generated JSON metadata for solution filters.</summary>
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(SolutionFilter))]
    private sealed partial class SolutionFilterContext : JsonSerializerContext;

    /// <summary>A solution filter (.slnf) file.</summary>
    /// <param name="Solution">The base solution and the projects it keeps.</param>
    private sealed record SolutionFilter([property: JsonRequired] SolutionFilterSolution Solution);

    /// <summary>The solution section of a solution filter.</summary>
    /// <param name="Path">The base solution, relative to the filter.</param>
    /// <param name="Projects">The kept projects, relative to the base solution.</param>
    private sealed record SolutionFilterSolution([property: JsonRequired] string Path, [property: JsonRequired] string[] Projects);
}
