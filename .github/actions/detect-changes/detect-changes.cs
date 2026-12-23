#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:package Microsoft.Build
#:package Microsoft.Extensions.FileSystemGlobbing
#:include ../GitHubActions.cs
#:include ../AppleWorkloads.cs
#:include MacOsRunnerSelection.cs
#:include MacOsRunnerNotFoundException.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ActionsCommon;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Extensions.FileSystemGlobbing;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Classifies changes between the event's baseline and the checked-out commit.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The longest to wait for Git and project metadata.</summary>
    private const int TimeoutSeconds = 60;

    /// <summary>The folder whose files count as workflow changes.</summary>
    private const string WorkflowFolder = ".github/";

    /// <summary>The ref checked out for the workflow.</summary>
    private const string Head = "HEAD";

    /// <summary>The macOS target platform name.</summary>
    private const string MacOs = "macos";

    /// <summary>The Mac Catalyst target platform name.</summary>
    private const string MacCatalyst = "maccatalyst";

    /// <summary>The macOS runtime identifier prefix.</summary>
    private const string Osx = "osx";

    /// <summary>The Darwin platform name.</summary>
    private const string Darwin = "darwin";

    /// <summary>The Apple mobile platform name.</summary>
    private const string Ios = "ios";

    /// <summary>The Apple TV platform name.</summary>
    private const string Tvos = "tvos";

    /// <summary>The Apple Watch platform name.</summary>
    private const string WatchOs = "watchos";

    /// <summary>The Android platform name and output key.</summary>
    private const string Android = "android";

    /// <summary>Compares the changed files and writes the actions outputs.</summary>
    /// <param name="args">The event, previous commit and the enabled platform checks.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var eventName, var before, var macOsInput, var analysisInput]
            || !bool.TryParse(macOsInput, out var detectMacOs) || !bool.TryParse(analysisInput, out var detectAnalysisRunner))
        {
            GitHubActions.Error("Expected the event name, previous commit and two true or false platform checks.");
            return UsageError;
        }

        Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        GitHubActions.Step($"Detecting repository changes for event '{eventName}'...");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        try
        {
            await DetectAndReportAsync(eventName, before, detectMacOs, detectAnalysisRunner, timeout.Token).ConfigureAwait(false);
            return 0;
        }
        catch (MacOsRunnerNotFoundException exception)
        {
            GitHubActions.Error(exception.Message, title: "macOS runner");
            return 1;
        }
    }

    /// <summary>Writes the change categories for the requested comparison.</summary>
    /// <param name="eventName">The workflow event.</param>
    /// <param name="before">The commit before a push.</param>
    /// <param name="detectMacOs">Whether to classify macOS changes.</param>
    /// <param name="detectAnalysisRunner">Whether to classify the platforms used by the checkout.</param>
    /// <param name="cancellationToken">Cancels Git and output writes.</param>
    /// <returns>The asynchronous operation.</returns>
    private static async Task DetectAndReportAsync(string eventName, string before, bool detectMacOs, bool detectAnalysisRunner, CancellationToken cancellationToken)
    {
        var baseline = await BaselineAsync(eventName, before, cancellationToken).ConfigureAwait(false);
        var files = baseline is null
            ? null
            : await GitPathsAsync(["diff", "--name-only", "-z", "--no-renames", "--end-of-options", baseline, Head], cancellationToken).ConfigureAwait(false);
        var code = true;
        var workflows = true;
        if (files is { Length: > 0 })
        {
            code = Array.Exists(files, static file => !IsWorkflow(file));
            workflows = Array.Exists(files, IsWorkflow);
        }

        var (macOs, simulators) = await SelectAppleJobsAsync(files, baseline, detectMacOs, cancellationToken).ConfigureAwait(false);
        var macOsRunner = await MacOsRunnerAsync(macOs, simulators, cancellationToken).ConfigureAwait(false);
        var android = await AffectsDeviceAsync("DETECT_ANDROID", files, baseline, HasAndroidTarget, HasAndroidName, cancellationToken).ConfigureAwait(false);
        var analysisRunner = detectAnalysisRunner && code
            ? await DetectAnalysisRunnerAsync(cancellationToken).ConfigureAwait(false)
            : string.Empty;

        var runnerDisplay = analysisRunner.Length == 0 ? "(default)" : analysisRunner;
        GitHubActions.Success(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Detected changes: Files={files?.Length ?? 0}, Code={code}, Workflows={workflows}, macOS={macOs}, Android={android}, Simulators={simulators}, Analysis runner={runnerDisplay}."));
        string[][] rows =
        [
            ["Files compared", ComparedFiles(files)],
            ["Code outside .github changed", YesNo(code)],
            ["Workflows or actions changed", YesNo(workflows)],
            ["macOS build needed", YesNo(macOs)],
            ["macOS runner", macOsRunner.Length == 0 ? "(not needed)" : macOsRunner],
            ["Android device tests needed", YesNo(android)],
            ["Apple simulator tests needed", Simulators(simulators)],
            ["Analysis runner", runnerDisplay],
        ];
        await GitHubActions.AppendSummaryAsync($"### Changed areas\n\n{GitHubActions.MarkdownTable(["Check", "Result"], rows)}", cancellationToken).ConfigureAwait(false);
        await GitHubActions.SetOutputsAsync(
            [
                ("code", Format(code)),
                ("workflows", Format(workflows)),
                (MacOs, Format(macOs)),
                ("macos-runner", macOsRunner),
                (Android, Format(android)),
                ("apple-simulators", simulators),
                ("analysis-runner", analysisRunner),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Chooses the macOS runner only when a macOS job will run, because the choice needs a network request.</summary>
    /// <param name="macOs">Whether the macOS build runs.</param>
    /// <param name="simulators">The JSON array of simulator platforms to test.</param>
    /// <param name="cancellationToken">Cancels file reads and requests.</param>
    /// <returns>The runner label, or empty when no macOS job runs.</returns>
    private static Task<string> MacOsRunnerAsync(bool macOs, string simulators, CancellationToken cancellationToken) =>
        macOs || simulators != "[]" ? MacOsRunnerSelection.SelectAsync(cancellationToken) : Task.FromResult(string.Empty);

    /// <summary>Finds the commit that precedes the changes under test.</summary>
    /// <param name="eventName">The event that started the workflow.</param>
    /// <param name="before">The commit before a push.</param>
    /// <param name="cancellationToken">Cancels Git commands.</param>
    /// <returns>The baseline, or null if it cannot be determined.</returns>
    private static async Task<string?> BaselineAsync(string eventName, string before, CancellationToken cancellationToken)
    {
        // Pull requests check out a test merge commit whose first parent is the tested base.
        if (eventName == "pull_request")
        {
            return "HEAD^1";
        }

        if (eventName != "push" || before.Trim('0') is "")
        {
            return null;
        }

        var result = await Process.RunAsync("git", ["fetch", "--no-tags", "--depth=1", "origin", before], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? before : null;
    }

    /// <summary>Only a device project's own name or target selects an opted-in device run.</summary>
    /// <param name="setting">The action input's environment variable.</param>
    /// <param name="files">The changed paths.</param>
    /// <param name="baseline">The previous revision.</param>
    /// <param name="target">Matches SDK targets.</param>
    /// <param name="name">Matches project names and package IDs.</param>
    /// <param name="cancellationToken">Cancels Git commands and XML reads.</param>
    /// <returns>Whether to run the device tests.</returns>
    private static async Task<bool> AffectsDeviceAsync(string setting, string[]? files, string? baseline, Func<string, bool> target, Func<string, bool> name, CancellationToken cancellationToken) =>
        string.Equals(GetEnvironmentVariable(setting), "true", StringComparison.OrdinalIgnoreCase)
        && await AffectsPlatformAsync(files, baseline, new(target, static _ => false, name, null), cancellationToken).ConfigureAwait(false);

    /// <summary>Checks the changed paths and their containing projects in both revisions.</summary>
    /// <param name="files">The changed paths.</param>
    /// <param name="baseline">The previous revision.</param>
    /// <param name="rules">The target platform declarations to recognise.</param>
    /// <param name="cancellationToken">Cancels Git commands and XML reads.</param>
    /// <returns>Whether the target platform may be affected.</returns>
    private static async Task<bool> AffectsPlatformAsync(string[]? files, string? baseline, PlatformRules rules, CancellationToken cancellationToken)
    {
        if (files is [])
        {
            return false;
        }

        return await RevisionUsesPlatformAsync(files, Head, rules, cancellationToken).ConfigureAwait(false)
            || (files is not null && baseline is not null
                && await RevisionUsesPlatformAsync(files, baseline, rules, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Selects one host for scanners that publish a single result for the checkout.</summary>
    /// <param name="cancellationToken">Cancels the platform checks.</param>
    /// <returns>The GitHub-hosted runner label.</returns>
    private static async Task<string> DetectAnalysisRunnerAsync(CancellationToken cancellationToken)
    {
        // Analysis runs on Windows or Ubuntu only. Windows builds every platform target framework.
        return await RevisionUsesPlatformAsync(null, Head, new(HasWindowsTarget, HasWindowsPackageName, null, null), cancellationToken).ConfigureAwait(false)
            || await RevisionUsesPlatformAsync(null, Head, new(HasMacOsTarget, HasMacOsPackageName, null, null), cancellationToken).ConfigureAwait(false)
            ? "windows-latest"
            : "ubuntu-latest";
    }

    /// <summary>Finds changed paths that can affect projects outside their local source directory.</summary>
    /// <param name="files">The changed paths.</param>
    /// <returns>The changed build configuration paths.</returns>
    private static List<FilePatternMatch> SharedBuildFiles(string[] files)
    {
        Matcher matcher = new(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(
            [
                "**/Directory.Build.*", "**/Directory.Packages.props", "**/Directory.Solution.*",
                "**/global.json", "**/NuGet.Config", "**/testconfig.json", "**/.editorconfig",
                "**/*.sln", "**/*.slnx", "**/*.slnf", ".github/workflows/**",
            ]);
        return [.. matcher.Match(files).Files];
    }

    /// <summary>Checks each affected project's own name before reading any MSBuild declarations.</summary>
    /// <param name="projects">The project files that own the changed sources.</param>
    /// <param name="matchesName">Tests the project's own name.</param>
    /// <returns>Whether a project name identifies the requested platform.</returns>
    private static bool HasPlatformProject(HashSet<string> projects, Func<string, bool> matchesName)
    {
        foreach (var project in projects)
        {
            var projectName = Path.GetFileNameWithoutExtension(project);
            if (matchesName(projectName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Recognizes Mac-specific paths and native build inputs.</summary>
    /// <param name="paths">The paths to match.</param>
    /// <returns>Whether a path names a Mac-specific project or native input.</returns>
    private static bool HasMacOsPaths(string[] paths)
    {
        Matcher matcher = new(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(["**/*.entitlements", "**/*.xcodeproj/**", "**/*.xcworkspace/**"]);
        matcher.AddExcludePatterns(["**/*.md", "**/*.markdown", "**/*.rst", "**/*.txt"]);
        foreach (var platform in new[] { MacOs, MacCatalyst, Osx, Darwin, "cocoa", "appkit", "metal" })
        {
            _ = matcher.AddInclude($"**/*{platform}*").AddInclude($"**/*{platform}*/**");
        }

        return matcher.Match(paths).HasMatches;
    }

    /// <summary>Reads the MSBuild files that contain or configure the changed paths in one revision.</summary>
    /// <param name="files">The changed paths.</param>
    /// <param name="revision">The revision containing the build files.</param>
    /// <param name="rules">The platform declarations to recognise.</param>
    /// <param name="cancellationToken">Cancels Git commands and XML reads.</param>
    /// <returns>Whether the files may affect the requested platform.</returns>
    private static async Task<bool> RevisionUsesPlatformAsync(
        string[]? files,
        string revision,
        PlatformRules rules,
        CancellationToken cancellationToken)
    {
        var tree = await GitPathsAsync(["ls-tree", "-r", "--name-only", "-z", revision], cancellationToken).ConfigureAwait(false);
        if (tree is null)
        {
            return true;
        }

        var candidates = CandidateProjects(tree, files);
        if ((rules.Name is { } name && HasPlatformProject(candidates, name))
            || (rules.Paths is { } paths && (paths(files ?? tree) || paths([.. candidates]))))
        {
            return true;
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        var snapshots = Directory.CreateTempSubdirectory();
        try
        {
            using var projects = new ProjectSnapshots(revision, snapshots.FullName);
            return await AnyPlatformProjectAsync(candidates, tree, projects, rules, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            snapshots.Delete(true);
        }
    }

    /// <summary>Checks changed projects and the MSBuild declarations that apply to them.</summary>
    /// <param name="candidates">The changed projects.</param>
    /// <param name="tree">The paths in the revision.</param>
    /// <param name="snapshots">The MSBuild files read from Git.</param>
    /// <param name="rules">The platform declarations to recognise.</param>
    /// <param name="cancellationToken">Cancels reads from Git.</param>
    /// <returns>Whether an affected project declares the requested platform.</returns>
    private static async Task<bool> AnyPlatformProjectAsync(
        HashSet<string> candidates,
        string[] tree,
        ProjectSnapshots snapshots,
        PlatformRules rules,
        CancellationToken cancellationToken)
    {
        HashSet<string> tracked = new(tree, StringComparer.Ordinal);
        foreach (var path in candidates)
        {
            var project = await snapshots.ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var imports = await ReadBuildFilesAsync(path, tracked, snapshots, cancellationToken).ConfigureAwait(false);
            if (project is null || imports is null || ProjectUsesPlatform(project, imports, rules))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads the standard build files in the project's ancestor directories.</summary>
    /// <param name="project">The project path.</param>
    /// <param name="tracked">The paths in the revision.</param>
    /// <param name="snapshots">The MSBuild files read from Git.</param>
    /// <param name="cancellationToken">Cancels reads from Git.</param>
    /// <returns>The build files, or null if a tracked file could not be read.</returns>
    private static async Task<List<ProjectRootElement>?> ReadBuildFilesAsync(
        string project,
        HashSet<string> tracked,
        ProjectSnapshots snapshots,
        CancellationToken cancellationToken)
    {
        List<ProjectRootElement> imports = [];
        string[] names = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];
        for (var folder = Parent(project); folder is not null; folder = Parent(folder))
        {
            foreach (var name in names)
            {
                var path = folder.Length == 0 ? name : $"{folder}/{name}";
                if (!tracked.Contains(path))
                {
                    continue;
                }

                var import = await snapshots.ReadAsync(path, cancellationToken).ConfigureAwait(false);
                if (import is null)
                {
                    return null;
                }

                imports.Add(import);
            }
        }

        return imports;
    }

    /// <summary>Finds project files covered by the change or the entire revision when there is no comparison.</summary>
    /// <param name="tree">Paths present in the revision.</param>
    /// <param name="files">The changed paths, or null for no comparison.</param>
    /// <returns>The project and build files to inspect.</returns>
    private static HashSet<string> CandidateProjects(string[] tree, string[]? files)
    {
        if (files is null)
        {
            HashSet<string> allProjects = [with(StringComparer.Ordinal)];
            AddProjectsUnder(tree, string.Empty, allProjects);
            return allProjects;
        }

        var candidates = ContainingProjects(tree, files);
        foreach (var input in SharedBuildFiles(files))
        {
            var folder = IsWorkflow(input.Path) ? string.Empty : Parent(input.Path) ?? string.Empty;
            var prefix = folder.Length == 0 ? folder : $"{folder}/";
            AddProjectsUnder(tree, prefix, candidates);
        }

        return candidates;
    }

    /// <summary>Includes project and build declarations under a changed configuration directory.</summary>
    /// <param name="tree">Paths present in the revision.</param>
    /// <param name="prefix">The directory prefix, or empty for the repository root.</param>
    /// <param name="projects">The project and build files to inspect.</param>
    private static void AddProjectsUnder(string[] tree, string prefix, HashSet<string> projects)
    {
        foreach (var path in tree)
        {
            if (IsProjectFile(path) && path.StartsWith(prefix, StringComparison.Ordinal))
            {
                _ = projects.Add(path);
            }
        }
    }

    /// <summary>Finds project and build files in the changed paths' ancestor directories.</summary>
    /// <param name="tree">Paths present in the revision.</param>
    /// <param name="files">The changed paths.</param>
    /// <returns>The project files to inspect.</returns>
    private static HashSet<string> ContainingProjects(string[] tree, string[] files)
    {
        Dictionary<string, List<string>> projects = [with(StringComparer.Ordinal)];
        foreach (var path in tree)
        {
            if (!IsProjectFile(path))
            {
                continue;
            }

            var directory = Parent(path) ?? string.Empty;
            ref var projectFiles = ref CollectionsMarshal.GetValueRefOrAddDefault(projects, directory, out _);
            (projectFiles ??= []).Add(path);
        }

        HashSet<string> candidates = [with(StringComparer.Ordinal)];
        foreach (var file in files)
        {
            for (var directory = Parent(file); directory is not null; directory = Parent(directory))
            {
                if (projects.TryGetValue(directory, out var projectFiles))
                {
                    candidates.UnionWith(projectFiles);
                }
            }
        }

        return candidates;
    }

    /// <summary>Copies the original project bytes from Git for MSBuild to open.</summary>
    /// <param name="revision">The source revision.</param>
    /// <param name="path">The project or build file relative to the repository.</param>
    /// <param name="snapshot">The private temporary file.</param>
    /// <param name="cancellationToken">Cancels the Git command and file copy.</param>
    /// <returns>Whether Git could read the file.</returns>
    /// <exception cref="InvalidOperationException">Git could not be started.</exception>
    private static async Task<bool> CopyGitFileAsync(string revision, string path, string snapshot, CancellationToken cancellationToken)
    {
        ProcessStartInfo start = new("git") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("cat-file");
        start.ArgumentList.Add("blob");
        start.ArgumentList.Add($"{revision}:{path}");
        using var git = Process.Start(start) ?? throw new InvalidOperationException("Could not start Git.");
        try
        {
            await using FileStream output = new(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, useAsync: true);
            await git.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return await git.WaitForExitStatusAsync(cancellationToken).ConfigureAwait(false) is { ExitCode: 0, Signal: null };
        }
        finally
        {
            if (!git.HasExited)
            {
                git.Kill(true);
            }
        }
    }

    /// <summary>Checks the project's platform and package declarations and the properties they reference.</summary>
    /// <param name="project">The project file.</param>
    /// <param name="imports">The inherited build files.</param>
    /// <param name="rules">The platform declarations to recognise.</param>
    /// <returns>Whether the project uses the requested platform.</returns>
    private static bool ProjectUsesPlatform(
        ProjectRootElement project,
        List<ProjectRootElement> imports,
        PlatformRules rules)
    {
        Dictionary<string, List<string>> properties = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> overridden = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var property in project.Properties)
        {
            if (property.Condition.Length == 0 && string.IsNullOrEmpty(property.Parent?.Condition))
            {
                _ = overridden.Add(property.Name);
            }
        }

        ReadProperties(project, properties);
        foreach (var import in imports)
        {
            ReadProperties(import, properties);
        }

        if (HasPlatformPackageId(properties, rules.Name) || ReferencesPlatform(project, properties, null, rules.Target, rules.Dependency))
        {
            return true;
        }

        foreach (var import in imports)
        {
            if (ReferencesPlatform(import, properties, overridden, rules.Target, rules.Dependency))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Collects property values from each conditional branch without loading SDKs.</summary>
    /// <param name="file">The MSBuild file.</param>
    /// <param name="properties">The possible values of each property.</param>
    private static void ReadProperties(ProjectRootElement file, Dictionary<string, List<string>> properties)
    {
        foreach (var property in file.Properties)
        {
            ref var values = ref CollectionsMarshal.GetValueRefOrAddDefault(properties, property.Name, out _);
            (values ??= []).Add(property.Value);
        }
    }

    /// <summary>Checks platform properties and package references in an MSBuild file.</summary>
    /// <param name="file">The declarations to check.</param>
    /// <param name="properties">The property values available to those declarations.</param>
    /// <param name="overridden">The inherited property names replaced by the project, when checking an import.</param>
    /// <param name="matchesTarget">Tests a framework, platform or runtime declaration.</param>
    /// <param name="matchesPackage">Tests a package identifier.</param>
    /// <returns>Whether the declarations use the requested platform.</returns>
    private static bool ReferencesPlatform(
        ProjectRootElement file,
        Dictionary<string, List<string>> properties,
        HashSet<string>? overridden,
        Func<string, bool> matchesTarget,
        Func<string, bool> matchesPackage)
    {
        foreach (var property in file.Properties)
        {
            if (IsTargetProperty(property.Name) && overridden?.Contains(property.Name) != true
                && ReferencesMatchingValue(property.Value, properties, matchesTarget))
            {
                return true;
            }
        }

        foreach (var item in file.Items)
        {
            if (item.ItemType is "PackageReference" or "GlobalPackageReference"
                && ReferencesMatchingValue(item.Include, properties, matchesPackage))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Checks the package produced by the project, independently of its dependencies.</summary>
    /// <param name="properties">The project's MSBuild properties.</param>
    /// <param name="matchesName">Tests the project's own name when enabled.</param>
    /// <returns>Whether the package ID identifies the requested platform.</returns>
    private static bool HasPlatformPackageId(Dictionary<string, List<string>> properties, Func<string, bool>? matchesName) =>
        matchesName is not null && properties.ContainsKey("PackageId") && ReferencesMatchingValue("$(PackageId)", properties, matchesName);

    /// <summary>Follows property references reachable from a target or package declaration.</summary>
    /// <param name="initial">The value declared by MSBuild.</param>
    /// <param name="properties">The declared values of referenced properties.</param>
    /// <param name="matches">Tests a value for one platform.</param>
    /// <returns>Whether the declaration or a referenced property matches.</returns>
    private static bool ReferencesMatchingValue(string initial, Dictionary<string, List<string>> properties, Func<string, bool> matches)
    {
        if (!initial.Contains("$(", StringComparison.Ordinal))
        {
            return matches(initial);
        }

        const int PropertyReferencePrefixLength = 2;
        Stack<string> pending = new();
        pending.Push(initial);
        HashSet<string> visited = [with(StringComparer.OrdinalIgnoreCase)];
        while (pending.TryPop(out var value))
        {
            if (matches(value))
            {
                return true;
            }

            foreach (var reference in PropertyReference().EnumerateMatches(value))
            {
                var name = value[(reference.Index + PropertyReferencePrefixLength)..(reference.Index + reference.Length - 1)];
                if (!visited.Add(name) || !properties.TryGetValue(name, out var values))
                {
                    continue;
                }

                foreach (var referenced in values)
                {
                    pending.Push(referenced);
                }
            }
        }

        return false;
    }

    /// <summary>Matches simple MSBuild property references in declared values.</summary>
    /// <returns>The pattern for property references.</returns>
    [GeneratedRegex(@"\$\([\w.-]+\)", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyReference();

    /// <summary>Checks whether the property declares frameworks, platforms or runtime identifiers.</summary>
    /// <param name="name">The MSBuild property name.</param>
    /// <returns>Whether this property selects a target.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTargetProperty(string name) =>
        name is "TargetFramework" or "TargetFrameworks" or "TargetPlatformIdentifier" or "RuntimeIdentifier" or "RuntimeIdentifiers";

    /// <summary>Checks whether a semicolon-separated framework or runtime list contains an Apple target.</summary>
    /// <param name="value">The declared value.</param>
    /// <returns>Whether the list includes an Apple target.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasMacOsTarget(string value) =>
        Array.Exists(value.Split(';', StringSplitOptions.TrimEntries), IsMacOsTarget);

    /// <summary>Matches Apple frameworks, platforms and runtime identifiers.</summary>
    /// <param name="value">The declared target.</param>
    /// <returns>Whether the value names a Mac target.</returns>
    private static bool IsMacOsTarget(string value) =>
        IsMacPlatform(value)
        || (value.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? IsAppleFramework(value) : IsAppleRuntime(value));

    /// <summary>Checks for an Apple operating system in a runtime identifier.</summary>
    /// <param name="value">The runtime identifier.</param>
    /// <returns>Whether the runtime targets an Apple platform.</returns>
    private static bool IsAppleRuntime(string value)
    {
        var separator = value.IndexOf('-', StringComparison.Ordinal);
        if (separator < 0)
        {
            return false;
        }

        var platform = value[..separator];
        return IsMacPlatform(platform)
            || platform.StartsWith($"{Osx}.", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("iossimulator", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("tvossimulator", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("watchossimulator", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks for an Apple platform suffix on a .NET target framework.</summary>
    /// <param name="value">The target framework.</param>
    /// <returns>Whether the framework targets an Apple platform.</returns>
    private static bool IsAppleFramework(string value) =>
        value.Contains($"-{MacOs}", StringComparison.OrdinalIgnoreCase)
        || value.Contains($"-{MacCatalyst}", StringComparison.OrdinalIgnoreCase)
        || value.Contains($"-{Ios}", StringComparison.OrdinalIgnoreCase)
        || value.Contains($"-{Tvos}", StringComparison.OrdinalIgnoreCase)
        || value.Contains($"-{WatchOs}", StringComparison.OrdinalIgnoreCase);

    /// <summary>Matches a standalone Mac platform name.</summary>
    /// <param name="name">The name to compare.</param>
    /// <returns>Whether the name identifies a Mac platform.</returns>
    private static bool IsMacPlatform(string name) =>
        name.Equals(MacOs, StringComparison.OrdinalIgnoreCase)
        || name.Equals(MacCatalyst, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Osx, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Darwin, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Ios, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Tvos, StringComparison.OrdinalIgnoreCase)
        || name.Equals(WatchOs, StringComparison.OrdinalIgnoreCase);

    /// <summary>Matches Apple name segments even when a project targets plain .NET.</summary>
    /// <param name="value">A project name, package identifier or alias.</param>
    /// <returns>Whether the name identifies an Apple platform.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAppleName(string value) =>
        Array.Exists(
            value.Split(['.', '-', '_', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            static name => IsMacPlatform(name)
                || name.Equals("Apple", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Mac", StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks whether a referenced NuGet package identifies a Mac platform.</summary>
    /// <param name="value">The package reference or an aliased package name.</param>
    /// <returns>Whether the package name targets a Mac platform.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasMacOsPackageName(string value) =>
        Array.Exists(value.Split(['.', '-', '_', ';'], StringSplitOptions.RemoveEmptyEntries), IsMacPlatform);

    /// <summary>Checks the checkout for an Apple target before scheduling a macOS runner for shared Apple code.</summary>
    /// <param name="files">The changed paths.</param>
    /// <param name="baseline">The previous revision.</param>
    /// <param name="detectMacOs">Whether to select a desktop build.</param>
    /// <param name="cancellationToken">Cancels Git and project reads.</param>
    /// <returns>The desktop build flag and simulator matrix.</returns>
    private static async Task<(bool MacOs, string Simulators)> SelectAppleJobsAsync(string[]? files, string? baseline, bool detectMacOs, CancellationToken cancellationToken)
    {
        var macOs = detectMacOs && await AffectsPlatformAsync(files, baseline, new(HasMacOsTarget, HasMacOsPackageName, HasAppleName, HasMacOsPaths), cancellationToken).ConfigureAwait(false);
        var simulators = await SelectSimulatorsAsync(files, baseline, cancellationToken).ConfigureAwait(false);
        if (!macOs && simulators == "[]")
        {
            return (false, simulators);
        }

        return await RevisionUsesPlatformAsync(null, Head, new(HasMacOsTarget, static _ => false, null, null), cancellationToken).ConfigureAwait(false)
            ? (macOs, simulators)
            : (false, "[]");
    }

    /// <summary>Builds a matrix of configured simulator platforms affected by this change.</summary>
    /// <param name="files">Changed paths.</param>
    /// <param name="baseline">The previous revision.</param>
    /// <param name="cancellationToken">Cancels project reads.</param>
    /// <returns>A JSON array of platform names.</returns>
    private static async Task<string> SelectSimulatorsAsync(string[]? files, string? baseline, CancellationToken cancellationToken)
    {
        var selected = new List<string>();
        foreach (var platform in new[] { Ios, Tvos, WatchOs })
        {
            if (await AffectsDeviceAsync(
                $"DETECT_{platform.ToUpperInvariant()}",
                files,
                baseline,
                value => HasSimulatorTarget(value, platform),
                value => HasSimulatorName(value, platform),
                cancellationToken).ConfigureAwait(false))
            {
                selected.Add($"\"{platform}\"");
            }
        }

        return $"[{string.Join(',', selected)}]";
    }

    /// <summary>Uses the last platform segment so Apple.tvOS.Tests selects only Apple TV.</summary>
    /// <param name="value">Project name or package ID.</param>
    /// <param name="platform">The simulator platform.</param>
    /// <returns>Whether the project targets this platform or shares Apple code.</returns>
    private static bool HasSimulatorName(string value, string platform)
    {
        var parts = value.Split(['.', '-', '_'], StringSplitOptions.TrimEntries);
        var suffix = Array.FindLast(parts, static part => IsMacPlatform(part) || part.Equals("Mac", StringComparison.OrdinalIgnoreCase));
        return suffix is null
            ? Array.Exists(parts, static part => part.Equals("Apple", StringComparison.OrdinalIgnoreCase))
            : suffix.Equals(platform, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks target frameworks, platform identifiers and device or simulator runtimes.</summary>
    /// <param name="value">The declared target list.</param>
    /// <param name="platform">The simulator platform.</param>
    /// <returns>Whether the list includes this platform.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSimulatorTarget(string value, string platform) =>
        Array.Exists(
            value.Split(';', StringSplitOptions.TrimEntries),
            target => target.Equals(platform, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith($"{platform}-", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith($"{platform}simulator-", StringComparison.OrdinalIgnoreCase)
                || (target.StartsWith("net", StringComparison.OrdinalIgnoreCase)
                    && target.AsSpan().TrimEnd("0123456789.").EndsWith($"-{platform}", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Matches Android as a whole project or package name segment.</summary>
    /// <param name="value">Project name or package ID.</param>
    /// <returns>Whether the name identifies Android.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAndroidName(string value) =>
        Array.Exists(value.Split(['.', '-', '_'], StringSplitOptions.TrimEntries), static part => part.Equals(Android, StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks Android target frameworks, platform identifiers and runtimes.</summary>
    /// <param name="value">The declared target list.</param>
    /// <returns>Whether the list includes Android.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasAndroidTarget(string value) =>
        Array.Exists(
            value.Split(';', StringSplitOptions.TrimEntries),
            static target => target.Equals(Android, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("android-", StringComparison.OrdinalIgnoreCase)
                || (target.StartsWith("net", StringComparison.OrdinalIgnoreCase) && target.Contains("-android", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Checks for Windows-specific framework or platform declarations.</summary>
    /// <param name="value">The declared target list.</param>
    /// <returns>Whether the list includes a Windows target.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasWindowsTarget(string value) =>
        Array.Exists(
            value.Split(';', StringSplitOptions.TrimEntries),
            static target => target.Equals("windows", StringComparison.OrdinalIgnoreCase)
                || (target.StartsWith("net", StringComparison.OrdinalIgnoreCase)
                    && target.Contains("-windows", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Recognizes packages that need the Windows App SDK.</summary>
    /// <param name="value">The package reference or alias.</param>
    /// <returns>Whether the package uses the Windows App SDK.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasWindowsPackageName(string value) =>
        value.StartsWith("Microsoft.WindowsAppSDK", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lists Git paths without interpreting escapes or whitespace in file names.</summary>
    /// <param name="arguments">The Git arguments for a null-delimited listing.</param>
    /// <param name="cancellationToken">Cancels Git.</param>
    /// <returns>The paths, or null if Git fails.</returns>
    private static async Task<string[]?> GitPathsAsync(string[] arguments, CancellationToken cancellationToken) =>
        await Process.RunAndCaptureTextAsync("git", arguments, cancellationToken).ConfigureAwait(false) switch
        {
            { ExitStatus.ExitCode: 0, StandardOutput: var output } => output.Split('\0', StringSplitOptions.RemoveEmptyEntries),
            _ => null,
        };

    /// <summary>Checks whether a path is an MSBuild project.</summary>
    /// <param name="path">The Git path.</param>
    /// <returns>Whether to inspect the file for platform declarations.</returns>
    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path) is ".csproj" or ".fsproj" or ".vbproj";

    /// <summary>Gets the parent of a Git path using Git's separator.</summary>
    /// <param name="path">The Git path, or an empty string for the repository root.</param>
    /// <returns>The parent path, or null for the root.</returns>
    private static string? Parent(string path)
    {
        if (path.Length == 0)
        {
            return null;
        }

        var separator = path.LastIndexOf('/', StringComparison.Ordinal);
        return separator >= 0 ? path[..separator] : string.Empty;
    }

    /// <summary>Checks whether a path is under the workflow folder.</summary>
    /// <param name="path">The Git path.</param>
    /// <returns>Whether the path is in the workflow folder.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWorkflow(string path) => path.StartsWith(WorkflowFolder, StringComparison.Ordinal);

    /// <summary>Formats a boolean for a GitHub Actions output.</summary>
    /// <param name="value">The boolean value.</param>
    /// <returns>The lowercase value.</returns>
    private static string Format(bool value) => value ? "true" : "false";

    /// <summary>Formats a flag for the job summary.</summary>
    /// <param name="value">The flag.</param>
    /// <returns>"yes" or "no".</returns>
    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>Describes how many files the comparison covered.</summary>
    /// <param name="files">The changed files, or null when the event has no comparison.</param>
    /// <returns>The count, or why there is none.</returns>
    private static string ComparedFiles(string[]? files) =>
        files is null ? "No comparison for this event, so everything counts as changed" : files.Length.ToString(CultureInfo.InvariantCulture);

    /// <summary>Describes the selected simulator platforms.</summary>
    /// <param name="simulators">The JSON array of platforms, or empty.</param>
    /// <returns>The platforms, or "no".</returns>
    private static string Simulators(string simulators) => simulators is "" or "[]" ? "no" : simulators;

    /// <summary>Reads MSBuild files once from a Git revision.</summary>
    /// <param name="revision">The revision to read.</param>
    /// <param name="folder">The temporary snapshot directory.</param>
    private sealed class ProjectSnapshots(string revision, string folder) : IDisposable
    {
        /// <summary>The MSBuild collection for this revision.</summary>
        private readonly ProjectCollection _projects = new();

        /// <summary>Files already read from the revision.</summary>
        private readonly Dictionary<string, ProjectRootElement> _files = [with(StringComparer.Ordinal)];

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _projects.Dispose();

        /// <summary>Reads a project or build file through the MSBuild project model.</summary>
        /// <param name="path">The path in the Git revision.</param>
        /// <param name="cancellationToken">Cancels the read from Git.</param>
        /// <returns>The MSBuild file, or null when the file could not be read.</returns>
        internal async Task<ProjectRootElement?> ReadAsync(string path, CancellationToken cancellationToken)
        {
            if (_files.TryGetValue(path, out var cached))
            {
                return cached;
            }

            var snapshot = Path.Combine(folder, Path.GetRandomFileName());
            if (!await CopyGitFileAsync(revision, path, snapshot, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                var project = ProjectRootElement.Open(snapshot, _projects);
                _files.Add(path, project);
                return project;
            }
            catch (InvalidProjectFileException)
            {
                return null;
            }
        }
    }

    /// <summary>Keeps project identity independent of dependency names and native input paths.</summary>
    /// <param name="Target">Matches a framework, runtime or platform identifier.</param>
    /// <param name="Dependency">Matches a NuGet dependency.</param>
    /// <param name="Name">Matches the owning project name and package ID when enabled.</param>
    /// <param name="Paths">Matches native inputs when enabled.</param>
    private sealed record PlatformRules(
        Func<string, bool> Target,
        Func<string, bool> Dependency,
        Func<string, bool>? Name,
        Func<string[], bool>? Paths);
}
