// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Xml.Linq;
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
            Console.WriteLine("::error::Expected validate, begin and the twelve SonarScanner begin arguments, or end and the working directory.");
            return UsageError;
        }

        return WorkspaceFolder(workingDirectory) is not { } folder ? UsageError : Scan(
            folder,
            MergeProperties([
                "begin",
                $"/k:{projectKey}",
                .. Switch("/o:", organization),
                $"/d:sonar.host.url={hostUrl}",
                $"/d:sonar.token={GetEnvironmentVariable(TokenVariable)}",
                "/d:sonar.scanner.skipJreProvisioning=true",

                // The end step fails when the quality gate fails, so ci-result alone covers SonarCloud and a ruleset needs no separate SonarCloud status.
                "/d:sonar.qualitygate.wait=true",

                // Analyzers a project wants already run in its own build and fail it there; Sonar re-reporting them only adds noise.
                "/d:sonar.cs.roslyn.ignoreIssues=true",
                "/d:sonar.vbnet.roslyn.ignoreIssues=true",
                $"/d:sonar.cs.cobertura.reportsPaths={coverageGlob}",
                .. IgnoreRuleSwitches(ignoreRules),
                $"/d:sonar.exclusions={(exclusions is "" ? TestOutputExclusion : $"{exclusions},{TestOutputExclusion}")}",
                .. Switch("/d:sonar.coverage.exclusions=", coverageExclusions),
                .. Switch("/d:sonar.cpd.exclusions=", cpdExclusions),
                .. Switch("/d:sonar.test.exclusions=", testExclusions),
                .. Switch("/v:", version),
                .. extraBeginArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ]));
    }

    /// <summary>Finishes the analysis and uploads it to SonarCloud.</summary>
    /// <param name="workingDirectory">The folder begin ran in, relative to GITHUB_WORKSPACE.</param>
    /// <returns>The scanner's exit code.</returns>
    private static int End(string workingDirectory)
    {
        if (WorkspaceFolder(workingDirectory) is not { } folder)
        {
            return UsageError;
        }

        RewriteCoberturaPaths(folder);
        var standIns = CreateFileBasedAppProjectStandIns(folder);
        try
        {
            return Scan(folder, ["end", $"/d:sonar.token={GetEnvironmentVariable(TokenVariable)}"]);
        }
        finally
        {
            foreach (var standIn in standIns)
            {
                File.Delete(standIn);
            }
        }
    }

    /// <summary>Runs the scanner in the configured workspace folder.</summary>
    /// <param name="folder">The scanner working directory.</param>
    /// <param name="arguments">The scanner arguments.</param>
    /// <returns>The scanner's exit code.</returns>
    private static int Scan(string folder, string[] arguments)
    {
        var start = new ProcessStartInfo(ScannerPath()) { WorkingDirectory = folder, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Run(start).ExitCode;
    }

    /// <summary>Finds the SonarScanner for .NET that the action installs in its own tool folder.</summary>
    /// <returns>The full path of the scanner executable.</returns>
    private static string ScannerPath() =>
        Path.Combine(GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), "dotnet-tools", OperatingSystem.IsWindows() ? "dotnet-sonarscanner.exe" : "dotnet-sonarscanner");

    /// <summary>Creates an empty file at the project path of each file-based app the build recorded.</summary>
    /// <param name="folder">The scanner working directory.</param>
    /// <returns>The files created, for removal after the scan.</returns>
    /// <remarks>
    /// The scanner drops any project whose project file is not on disk. A file-based app (dotnet run app.cs) builds an
    /// in-memory project named app.cs.csproj that never exists, so its C# would never be analyzed. The scanner only checks
    /// that the file exists; the sources and results come from the build's own analysis output.
    /// </remarks>
    private static List<string> CreateFileBasedAppProjectStandIns(string folder)
    {
        var created = new List<string>();
        var outputDirectory = Path.Combine(folder, ".sonarqube", "out");
        if (!Directory.Exists(outputDirectory))
        {
            return created;
        }

        foreach (var projectInfo in Directory.EnumerateFiles(outputDirectory, "ProjectInfo.xml", SearchOption.AllDirectories))
        {
            var recordedPath = XDocument.Load(projectInfo).Root?.Element(ProjectInfoNamespace + "FullPath")?.Value;
            var projectPath = recordedPath is null ? null : Path.GetFullPath(recordedPath, folder);
            if (projectPath is null
                || !projectPath.EndsWith($".cs{FileBasedAppProjectSuffix}", StringComparison.OrdinalIgnoreCase)
                || File.Exists(projectPath)
                || !File.Exists(projectPath[..^FileBasedAppProjectSuffix.Length]))
            {
                continue;
            }

            File.WriteAllBytes(projectPath, []);
            created.Add(projectPath);
            Console.WriteLine($"File-based app {projectPath[..^FileBasedAppProjectSuffix.Length]}: created an empty {Path.GetFileName(projectPath)} so the scanner analyzes it.");
        }

        return created;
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
            return 0;
        }

        Console.WriteLine("::error::SONAR_TOKEN is not set in the job/step env. Map the SONAR_TOKEN secret into env on the calling job/step (see this action's description).");
        return MissingToken;
    }

    /// <summary>Builds a scanner switch, leaving it out when the value is empty.</summary>
    /// <param name="name">The switch prefix.</param>
    /// <param name="value">The switch value.</param>
    /// <returns>The switch, or nothing.</returns>
    private static string[] Switch(string name, string value) => value is "" ? [] : [name + value];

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
            Console.WriteLine($"::error::The folder '{relative}' is outside the workspace.");
            return null;
        }

        return folder;
    }

    /// <summary>Rewrites cross-runner file paths in Cobertura reports to local workspace paths.</summary>
    /// <param name="folder">The scanner working directory.</param>
    private static void RewriteCoberturaPaths(string folder)
    {
        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE")!);
        Dictionary<string, string?> resolved = [with(StringComparer.Ordinal)];
        foreach (var report in Directory.EnumerateFiles(folder, "*.cobertura.xml", RecursiveReports))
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
        var inside = Path.GetRelativePath(workspace, full);
        return inside == ".."
            || inside.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(inside)
            || !File.Exists(full)
            ? null
            : full;
    }
}
