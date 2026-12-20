#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Unicode;
using System.Xml.Linq;
using ActionsCommon;
using static System.Environment;

return Program.Run(args);

/// <summary>Checks the SonarCloud token and runs the begin and end steps of a SonarScanner for .NET analysis.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing arguments.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code when SONAR_TOKEN is not set.</summary>
    private const int MissingToken = 1;

    /// <summary>The environment variable the caller maps the SonarCloud token into.</summary>
    private const string TokenVariable = "SONAR_TOKEN";

    /// <summary>The suffix the .NET SDK adds to a file-based app's path to name its in-memory project.</summary>
    private const string FileBasedAppProjectSuffix = ".csproj";

    /// <summary>Test run output, such as TUnit's HTML report, which lands under the scanned folder before the analysis ends.</summary>
    private const string TestOutputExclusion = "**/TestResults/**";

    /// <summary>JSON files for tests that belong to no test project: those in test folders, and the test runner's shared settings.</summary>
    /// <remarks>
    /// Sonar runs no JSON rules on these files, and warns that sonar.tests should name them. The scanner for .NET discards
    /// sonar.tests, so leaving the files out is the only way to say so.
    /// </remarks>
    private const string TestJsonExclusion = "**/test/**/*.json,**/tests/**/*.json,**/Test/**/*.json,**/Tests/**/*.json,**/testconfig.json";

    /// <summary>The scanner variable that holds options for its Java process.</summary>
    private const string JavaOptionsVariable = "SONAR_SCANNER_JAVA_OPTS";

    /// <summary>Allows the Java calls Sonar's own plugins make, which JDK 24 and later warn about. JDK 23 and later accept it.</summary>
    private const string AllowUnsafeMemory = "--sun-misc-unsafe-memory-access=allow";

    /// <summary>The folder the build writes its analysis into, under the folder begin ran in.</summary>
    private static readonly string AnalysisOutput = Path.Combine(".sonarqube", "out");

    /// <summary>The folder the build writes each project's settings into, its list of files among them.</summary>
    private static readonly string AnalysisSettings = Path.Combine(".sonarqube", "conf");

    /// <summary>The XML namespace of the scanner's ProjectInfo.xml files.</summary>
    private static readonly XNamespace ProjectInfoNamespace = "http://www.sonarsource.com/msbuild/integration/2015/1";

    /// <summary>Walks every subfolder, hidden ones included, when finding Cobertura reports.</summary>
    private static readonly EnumerationOptions RecursiveReports = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Rules ignored in every analysis.</summary>
    /// <remarks>
    /// Sonar analyzes one target framework, so these flag code another target needs: null-forgiving operators and null
    /// checks whose nullability differs between targets, and loops kept where LINQ costs more or is missing.
    /// </remarks>
    private static readonly string[] DefaultIgnoredRules = ["csharpsquid:S8969", "csharpsquid:S2589", "csharpsquid:S3267"];

    /// <summary>Runs the validate, begin or end command.</summary>
    /// <param name="args">validate; begin followed by the eleven begin arguments; or end followed by the working directory.</param>
    /// <returns>The process exit code.</returns>
    internal static int Run(string[] args)
    {
        if (args is ["validate"])
        {
            return Validate();
        }

        if (args is ["end", var endWorkingDirectory])
        {
            return End(endWorkingDirectory);
        }

        if (args is not
            [
                "begin", var workingDirectory, var projectKey, var organization, var hostUrl, var version, var coverageGlob,
                var extraBeginArgs, var exclusions, var coverageExclusions, var cpdExclusions, var testExclusions, var ignoreRules,
            ])
        {
            GitHubActions.Error("Expected validate, begin and the twelve SonarScanner begin arguments, or end and the working directory.");
            return UsageError;
        }

        if (!TryEnterWorkspaceFolder(workingDirectory))
        {
            return UsageError;
        }

        ImportTargetsIntoBuilds();
        return GitHubActions.RunGroup(
            $"SonarScanner begin ({projectKey})",
            ScannerPath(),
            MergeProperties([
                "begin",
                $"/k:{projectKey}",
                .. Switch("/o:", organization),
                $"/d:sonar.host.url={hostUrl}",
                $"/d:sonar.token={GetEnvironmentVariable(TokenVariable)}",
                "/d:sonar.scanner.skipJreProvisioning=true",
                "/d:sonar.qualitygate.wait=true",

                // Analyzers a project wants already run in its own build and fail it there; Sonar re-reporting them only adds noise.
                "/d:sonar.cs.roslyn.ignoreIssues=true",
                "/d:sonar.vbnet.roslyn.ignoreIssues=true",
                $"/d:sonar.cs.cobertura.reportsPaths={coverageGlob}",
                .. IgnoreRuleSwitches(ignoreRules),
                $"/d:sonar.exclusions={(exclusions is "" ? string.Empty : $"{exclusions},")}{TestOutputExclusion},{TestJsonExclusion}",
                .. Switch("/d:sonar.coverage.exclusions=", coverageExclusions),
                .. Switch("/d:sonar.cpd.exclusions=", cpdExclusions),
                .. Switch("/d:sonar.test.exclusions=", testExclusions),
                .. Switch("/v:", version),
                .. extraBeginArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ]));
    }

    /// <summary>Finds the scanner installed for this job.</summary>
    /// <returns>The full path of the scanner executable.</returns>
    private static string ScannerPath() =>
        Path.Combine(GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), "dotnet-tools", OperatingSystem.IsWindows() ? "dotnet-sonarscanner.exe" : "dotnet-sonarscanner");

    /// <summary>Finishes the analysis and uploads it to SonarCloud.</summary>
    /// <param name="workingDirectory">The folder begin ran in, relative to GITHUB_WORKSPACE.</param>
    /// <returns>The scanner's exit code.</returns>
    private static int End(string workingDirectory)
    {
        if (!TryEnterWorkspaceFolder(workingDirectory))
        {
            return UsageError;
        }

        RewriteCoberturaPaths();
        RemoveUnreadableFiles();
        SetEnvironmentVariable(JavaOptionsVariable, $"{GetEnvironmentVariable(JavaOptionsVariable)} {AllowUnsafeMemory}".TrimStart());
        var standIns = CreateFileBasedAppProjectStandIns();
        try
        {
            return GitHubActions.RunGroup("SonarScanner end", ScannerPath(), ["end", $"/d:sonar.token={GetEnvironmentVariable(TokenVariable)}"]);
        }
        finally
        {
            foreach (var standIn in standIns)
            {
                File.Delete(standIn);
            }
        }
    }

    /// <summary>Creates an empty file at the project path of each file-based app the build recorded.</summary>
    /// <returns>The files created, for removal after the scan.</returns>
    /// <remarks>
    /// The scanner drops any project whose project file is not on disk. A file-based app (dotnet run app.cs) builds an
    /// in-memory project named app.cs.csproj that never exists, so its C# would never be analyzed. The scanner only checks
    /// that the file exists; the sources and results come from the build's own analysis output.
    /// </remarks>
    private static List<string> CreateFileBasedAppProjectStandIns()
    {
        var created = new List<string>();
        foreach (var projectPath in AnalyzedProjects())
        {
            if (!projectPath.EndsWith($".cs{FileBasedAppProjectSuffix}", StringComparison.OrdinalIgnoreCase)
                || File.Exists(projectPath)
                || !File.Exists(projectPath[..^FileBasedAppProjectSuffix.Length]))
            {
                continue;
            }

            File.WriteAllBytes(projectPath, []);
            created.Add(projectPath);
            GitHubActions.Info($"File-based app {projectPath[..^FileBasedAppProjectSuffix.Length]}: created an empty {Path.GetFileName(projectPath)} so the scanner analyzes it.");
        }

        return created;
    }

    /// <summary>Imports sonarcloud.targets into every later build of the job, through the hook MSBuild has for it.</summary>
    private static void ImportTargetsIntoBuilds()
    {
        if (GetEnvironmentVariable("GITHUB_ACTION_PATH") is not { Length: > 0 } actionFolder)
        {
            return;
        }

        GitHubActions.ExportVariable("CustomAfterMicrosoftCommonTargets", Path.Combine(actionFolder, "sonarcloud.targets"));
    }

    /// <summary>Takes the files Sonar cannot analyze out of each project's list, as it warns about every one of them.</summary>
    /// <remarks>
    /// The build lists every item of a project: fonts and pictures it embeds, a README and icon it packs from the repository root, and
    /// files it generates later. Those are not text, outside the analyzed folder, or missing.
    /// </remarks>
    private static void RemoveUnreadableFiles()
    {
        if (!Directory.Exists(AnalysisSettings))
        {
            return;
        }

        var analyzedFolder = FindAnalyzedFolder();
        foreach (var list in Directory.EnumerateFiles(AnalysisSettings, "FilesToAnalyze.txt", SearchOption.AllDirectories))
        {
            var files = File.ReadAllLines(list);
            var kept = Array.FindAll(files, file => File.Exists(file) && (analyzedFolder is null || IsInside(analyzedFolder, file)) && IsText(file));
            if (kept.Length == files.Length)
            {
                continue;
            }

            File.WriteAllLines(list, kept);
            GitHubActions.Info($"{list}: left out {files.Length - kept.Length} file(s) that are missing, outside the analyzed folder or not text.");
        }
    }

    /// <summary>Finds the folder the scanner analyzes.</summary>
    /// <returns>The folder, or null when a project outside the current one makes the scanner pick a common parent.</returns>
    private static string? FindAnalyzedFolder()
    {
        var configuration = Path.Combine(".sonarqube", "conf", "SonarQubeAnalysisConfig.xml");
        if (File.Exists(configuration))
        {
            foreach (var property in XDocument.Load(configuration).Descendants())
            {
                if ((string?)property.Attribute("Name") == "sonar.projectBaseDir")
                {
                    return Path.GetFullPath(property.Value);
                }
            }
        }

        var current = Directory.GetCurrentDirectory();
        return AnalyzedProjects().TrueForAll(project => IsInside(current, project)) ? current : null;
    }

    /// <summary>Lists the projects the build recorded.</summary>
    /// <returns>The full path of each project file.</returns>
    private static List<string> AnalyzedProjects()
    {
        var projects = new List<string>();
        if (!Directory.Exists(AnalysisOutput))
        {
            return projects;
        }

        foreach (var projectInfo in Directory.EnumerateFiles(AnalysisOutput, "ProjectInfo.xml", SearchOption.AllDirectories))
        {
            if (XDocument.Load(projectInfo).Root?.Element(ProjectInfoNamespace + "FullPath")?.Value is { } projectPath)
            {
                projects.Add(projectPath);
            }
        }

        return projects;
    }

    /// <summary>Gets whether Sonar can read a file as text: UTF-8, or UTF-16 with a byte order mark. Source code always counts.</summary>
    /// <param name="file">The file.</param>
    /// <returns>Whether it is text.</returns>
    private static bool IsText(string file)
    {
        if (Path.GetExtension(file) is ".cs" or ".vb")
        {
            return true;
        }

        var content = File.ReadAllBytes(file);
        return content is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] || Utf8.IsValid(content);
    }

    /// <summary>Gets whether a path is a folder or something in it.</summary>
    /// <param name="folder">The full path of the folder.</param>
    /// <param name="path">The path.</param>
    /// <returns>Whether it is inside.</returns>
    private static bool IsInside(string folder, string path)
    {
        var inside = Path.GetRelativePath(folder, path);
        return inside != ".." && !inside.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !Path.IsPathRooted(inside);
    }

    /// <summary>Applies extra property values over defaults without repeating scanner switches.</summary>
    /// <param name="arguments">The scanner arguments in precedence order.</param>
    /// <returns>The arguments with each property supplied once.</returns>
    private static string[] MergeProperties(string[] arguments)
    {
        const string propertyPrefix = "/d:";
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var otherArguments = new List<string>(arguments.Length);
        foreach (var argument in arguments)
        {
            if (argument.StartsWith(propertyPrefix, StringComparison.OrdinalIgnoreCase) && argument.IndexOf('=', StringComparison.Ordinal) is var separator && separator > propertyPrefix.Length)
            {
                properties[argument[..separator]] = argument;
            }
            else
            {
                otherArguments.Add(argument);
            }
        }

        return [.. otherArguments, .. properties.Values];
    }

    /// <summary>Builds the switches that ignore the default rules and the caller's extra rules in every C# file.</summary>
    /// <param name="extraRules">Extra rule keys, such as csharpsquid:S5542, separated by new lines, commas or spaces.</param>
    /// <returns>The scanner switches.</returns>
    private static List<string> IgnoreRuleSwitches(string extraRules)
    {
        var rules = new List<string>(DefaultIgnoredRules);
        var seen = new HashSet<string>(DefaultIgnoredRules, StringComparer.Ordinal);
        foreach (var rule in extraRules.Split(['\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(rule))
            {
                rules.Add(rule);
            }
        }

        var switches = new List<string>();
        var names = new string[rules.Count];
        for (var index = 0; index < rules.Count; index++)
        {
            names[index] = $"rule{index}";
            switches.Add($"/d:sonar.issue.ignore.multicriteria.rule{index}.ruleKey={rules[index]}");
            switches.Add($"/d:sonar.issue.ignore.multicriteria.rule{index}.resourceKey=**/*.cs");
        }

        switches.Insert(0, $"/d:sonar.issue.ignore.multicriteria={string.Join(',', names)}");
        return switches;
    }

    /// <summary>Checks that the caller mapped the SONAR_TOKEN secret into the environment.</summary>
    /// <returns>Zero when the token is set.</returns>
    private static int Validate()
    {
        if (GetEnvironmentVariable(TokenVariable) is { Length: > 0 })
        {
            GitHubActions.Success("SONAR_TOKEN is configured.");
            return 0;
        }

        GitHubActions.Error("SONAR_TOKEN is not set in the job/step env. Map the SONAR_TOKEN secret into env on the calling job/step (see this action's description).");
        return MissingToken;
    }

    /// <summary>Builds a scanner switch, leaving it out when the value is empty.</summary>
    /// <param name="name">The switch prefix.</param>
    /// <param name="value">The switch value.</param>
    /// <returns>The switch, or nothing.</returns>
    private static string[] Switch(string name, string value) => value is "" ? [] : [name + value];

    /// <summary>Makes a folder inside the workspace the current directory.</summary>
    /// <param name="relative">The folder, relative to GITHUB_WORKSPACE.</param>
    /// <returns>Whether the folder is inside the workspace.</returns>
    private static bool TryEnterWorkspaceFolder(string relative)
    {
        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        var folder = Path.GetFullPath(relative, workspace);
        if (!IsInside(workspace, folder))
        {
            GitHubActions.Error($"The folder '{relative}' is outside the workspace.");
            return false;
        }

        Directory.SetCurrentDirectory(folder);
        return true;
    }

    /// <summary>Rewrites cross-runner file paths in Cobertura reports under the current folder to local workspace paths.</summary>
    private static void RewriteCoberturaPaths()
    {
        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        Dictionary<string, string?> resolved = [with(StringComparer.Ordinal)];
        foreach (var report in Directory.EnumerateFiles(".", "*.cobertura.xml", RecursiveReports))
        {
            RewriteCoberturaReport(report, workspace, resolved);
        }
    }

    /// <summary>Updates class file paths in one Cobertura report when they map to files in the local workspace.</summary>
    /// <param name="reportPath">The Cobertura XML file.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <param name="resolved">Previously resolved raw paths.</param>
    private static void RewriteCoberturaReport(string reportPath, string workspace, Dictionary<string, string?> resolved)
    {
        var document = XDocument.Load(reportPath);
        var changed = false;
        foreach (var element in document.Descendants("class"))
        {
            if (element.Attribute("filename") is not { Value.Length: > 0 } attribute
                || ResolveReportFile(attribute.Value, workspace, resolved) is not { } localPath
                || string.Equals(attribute.Value, localPath, StringComparison.Ordinal))
            {
                continue;
            }

            attribute.Value = localPath;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        document.Save(reportPath);
    }

    /// <summary>Finds the local workspace file corresponding to a Cobertura filename from any runner operating system.</summary>
    /// <param name="rawPath">The path recorded in the Cobertura report.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <param name="resolved">Previously resolved raw paths.</param>
    /// <returns>The full path inside the local workspace, or null when no workspace file matches.</returns>
    private static string? ResolveReportFile(string rawPath, string workspace, Dictionary<string, string?> resolved)
    {
        if (resolved.TryGetValue(rawPath, out var cached))
        {
            return cached;
        }

        var localPath = FindWorkspaceFile(rawPath, workspace);
        resolved[rawPath] = localPath;
        return localPath;
    }

    /// <summary>Matches a raw report path or its repository-relative suffix against files inside the workspace.</summary>
    /// <param name="rawPath">The path recorded in the Cobertura report.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <returns>The full path inside the local workspace, or null when no workspace file matches.</returns>
    private static string? FindWorkspaceFile(string rawPath, string workspace)
    {
        if (Path.IsPathFullyQualified(rawPath) && TryExistingWorkspaceFile(rawPath, workspace) is { } direct)
        {
            return direct;
        }

        var normalized = rawPath.Replace('\\', '/');
        if (!normalized.StartsWith('/', StringComparison.Ordinal)
            && !normalized.Contains(':', StringComparison.Ordinal)
            && TryExistingWorkspaceFile(Path.GetFullPath(normalized, workspace), workspace) is { } relative)
        {
            return relative;
        }

        for (var slash = normalized.IndexOf('/', StringComparison.Ordinal);
             slash >= 0 && slash + 1 < normalized.Length;
             slash = normalized.IndexOf('/', slash + 1, StringComparison.Ordinal))
        {
            if (TryExistingWorkspaceFile(Path.GetFullPath(normalized[(slash + 1)..], workspace), workspace) is { } matched)
            {
                return matched;
            }
        }

        return null;
    }

    /// <summary>Returns the full path when it stays inside the workspace and names an existing file.</summary>
    /// <param name="candidate">The candidate path.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <returns>The full path, or null when outside the workspace or missing on disk.</returns>
    private static string? TryExistingWorkspaceFile(string candidate, string workspace)
    {
        var full = Path.GetFullPath(candidate);
        return IsInside(workspace, full) && File.Exists(full) ? full : null;
    }
}
