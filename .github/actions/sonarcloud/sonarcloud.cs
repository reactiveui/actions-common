#!/usr/bin/env -S dotnet run --file
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Unicode;
using System.Xml;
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

    /// <summary>The XML namespace of the scanner's ProjectInfo.xml files.</summary>
    private const string ProjectInfoNamespace = "http://www.sonarsource.com/msbuild/integration/2015/1";

    /// <summary>The folder the build writes its analysis into, under the folder begin ran in.</summary>
    private static readonly string AnalysisOutput = Path.Combine(".sonarqube", "out");

    /// <summary>The folder the build writes each project's settings into, its list of files among them.</summary>
    private static readonly string AnalysisSettings = Path.Combine(".sonarqube", "conf");

    /// <summary>Walks every subfolder, hidden ones included, when finding Cobertura reports.</summary>
    private static readonly EnumerationOptions RecursiveReports = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Reads scanner and coverage XML without layout whitespace. A document type is read, and nothing outside the file is fetched for it.</summary>
    private static readonly XmlReaderSettings ReportReader = new() { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Parse, XmlResolver = null };

    /// <summary>Writes a coverage report with one element on each line.</summary>
    private static readonly XmlWriterSettings ReportWriter = new() { Indent = true };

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
        int exitCode;
        try
        {
            exitCode = GitHubActions.RunGroup("SonarScanner end", ScannerPath(), ["end", $"/d:sonar.token={GetEnvironmentVariable(TokenVariable)}"]);
        }
        finally
        {
            foreach (var standIn in standIns)
            {
                File.Delete(standIn);
            }
        }

        WriteEndSummary(exitCode);
        return exitCode;
    }

    /// <summary>Writes the analysis result and a link to the SonarCloud report to the job summary.</summary>
    /// <param name="exitCode">The exit code of the scanner's end step.</param>
    private static void WriteEndSummary(int exitCode)
    {
        // The scanner waits for the quality gate, so a red gate is one of the reasons its end step fails.
        var result = exitCode is 0
            ? "analysis uploaded and the quality gate passed"
            : $"the scanner end step failed (exit {exitCode}). A red quality gate fails this step";
        var link = FindDashboardUrl() is { } url ? $"[Open the SonarCloud report]({url}).\n\n" : string.Empty;
        GitHubActions.AppendSummary($"### {GitHubActions.StatusIcon(exitCode is 0)} SonarCloud: {result}\n\n{link}");
    }

    /// <summary>Reads the report address the scanner recorded for this analysis.</summary>
    /// <returns>The dashboard URL, or null when the scanner did not record one.</returns>
    private static string? FindDashboardUrl()
    {
        const string key = "dashboardUrl=";
        if (!Directory.Exists(AnalysisOutput))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(AnalysisOutput, "report-task.txt", RecursiveReports))
        {
            foreach (var line in File.ReadLines(file))
            {
                if (line.StartsWith(key, StringComparison.Ordinal) && Uri.TryCreate(line[key.Length..].Trim(), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                {
                    return url.AbsoluteUri;
                }
            }
        }

        return null;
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
        if (File.Exists(configuration) && ReadProjectBaseDir(configuration) is { } baseDir)
        {
            return Path.GetFullPath(baseDir);
        }

        var current = Directory.GetCurrentDirectory();
        return AnalyzedProjects().TrueForAll(project => IsInside(current, project)) ? current : null;
    }

    /// <summary>Reads the sonar.projectBaseDir property from the scanner's configuration.</summary>
    /// <param name="configuration">The SonarQubeAnalysisConfig.xml file.</param>
    /// <returns>The property's value, or null when the configuration does not set it.</returns>
    private static string? ReadProjectBaseDir(string configuration)
    {
        using var reader = XmlReader.Create(configuration, ReportReader);
        while (reader.Read())
        {
            if (reader.NodeType is XmlNodeType.Element && reader.GetAttribute("Name") is "sonar.projectBaseDir")
            {
                return reader.ReadElementContentAsString();
            }
        }

        return null;
    }

    /// <summary>Reads the project path from one of the scanner's ProjectInfo.xml files.</summary>
    /// <param name="projectInfo">The ProjectInfo.xml file.</param>
    /// <returns>The project file's full path, or null when the file records none.</returns>
    private static string? ReadProjectPath(string projectInfo)
    {
        using var reader = XmlReader.Create(projectInfo, ReportReader);
        while (reader.Read())
        {
            if (reader is { NodeType: XmlNodeType.Element, Depth: 1, LocalName: "FullPath", NamespaceURI: ProjectInfoNamespace })
            {
                return reader.ReadElementContentAsString();
            }
        }

        return null;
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
            if (ReadProjectPath(projectInfo) is { } projectPath)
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
        // The report is copied node by node into a second file, which replaces the report only when a path changed.
        var rewritten = $"{reportPath}.rewritten";
        var changed = false;
        using (var reader = XmlReader.Create(reportPath, ReportReader))
        using (var writer = XmlWriter.Create(rewritten, ReportWriter))
        {
            while (reader.Read())
            {
                changed |= CopyReportNode(reader, writer, workspace, resolved);
            }
        }

        if (changed)
        {
            File.Move(rewritten, reportPath, overwrite: true);
            return;
        }

        File.Delete(rewritten);
    }

    /// <summary>Copies the reader's current node to the writer, with local paths in the filename attribute of class elements.</summary>
    /// <param name="reader">The report reader, on the node to copy.</param>
    /// <param name="writer">The writer of the copy.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <param name="resolved">Previously resolved raw paths.</param>
    /// <returns>Whether the copy differs from the node.</returns>
    private static bool CopyReportNode(XmlReader reader, XmlWriter writer, string workspace, Dictionary<string, string?> resolved)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Element:
            {
                return CopyReportElement(reader, writer, workspace, resolved);
            }

            case XmlNodeType.EndElement:
            {
                writer.WriteFullEndElement();
                return false;
            }

            case XmlNodeType.Text:
            {
                writer.WriteString(reader.Value);
                return false;
            }

            case XmlNodeType.CDATA:
            {
                writer.WriteCData(reader.Value);
                return false;
            }

            case XmlNodeType.Comment:
            {
                writer.WriteComment(reader.Value);
                return false;
            }

            case XmlNodeType.ProcessingInstruction:
            {
                writer.WriteProcessingInstruction(reader.Name, reader.Value);
                return false;
            }

            case XmlNodeType.DocumentType:
            {
                writer.WriteDocType(reader.Name, reader.GetAttribute("PUBLIC"), reader.GetAttribute("SYSTEM"), reader.Value);
                return false;
            }

            default:
            {
                // The writer adds its own XML declaration and indentation.
                return false;
            }
        }
    }

    /// <summary>Copies the reader's current element start and attributes to the writer.</summary>
    /// <param name="reader">The report reader, on an element.</param>
    /// <param name="writer">The writer of the copy.</param>
    /// <param name="workspace">The full path of GITHUB_WORKSPACE.</param>
    /// <param name="resolved">Previously resolved raw paths.</param>
    /// <returns>Whether a filename attribute changed.</returns>
    private static bool CopyReportElement(XmlReader reader, XmlWriter writer, string workspace, Dictionary<string, string?> resolved)
    {
        var isClass = reader.LocalName is "class";
        var isEmpty = reader.IsEmptyElement;
        var changed = false;
        writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
        while (reader.MoveToNextAttribute())
        {
            var value = reader.Value;
            if (isClass
                && reader.LocalName is "filename"
                && value.Length > 0
                && ResolveReportFile(value, workspace, resolved) is { } localPath
                && !string.Equals(value, localPath, StringComparison.Ordinal))
            {
                value = localPath;
                changed = true;
            }

            writer.WriteAttributeString(reader.Prefix, reader.LocalName, reader.NamespaceURI, value);
        }

        if (isEmpty)
        {
            writer.WriteEndElement();
        }

        return changed;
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
