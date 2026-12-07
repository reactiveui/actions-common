#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace ActionsCommon.Tests;

/// <summary>Verifies Cobertura report path rewriting in the SonarCloud composite action script.</summary>
public sealed class SonarCloudActionTests
{
    /// <summary>The sample project subfolder used inside temporary workspaces.</summary>
    private const string SampleFolder = "Sample";

    /// <summary>The relative path of the SonarCloud action script inside the repository.</summary>
    private static readonly string ActionScriptRelativePath = Path.Combine(".github", "actions", "sonarcloud", "sonarcloud.cs");

    /// <summary>Holds the compiled action output folder for this test class.</summary>
    private static string? _buildDirectory;

    /// <summary>Gets the compiled sonarcloud.dll path.</summary>
    private static string ActionDll => Path.Combine(_buildDirectory!, "sonarcloud.dll");

    /// <summary>Compiles sonarcloud.cs once with embedded symbols so child runs report coverage.</summary>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>A task representing the asynchronous setup.</returns>
    [Before(Class)]
    public static async Task BuildActionAsync(CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("sonarcloud-action-bin-").FullName;
        _buildDirectory = directory;
        var scriptPath = Path.Combine(FindRepositoryRoot(), ActionScriptRelativePath);
        var result = await Process.RunAsync(
            "dotnet",
            ["build", scriptPath, "-p:PublishAot=false", "-p:DeterministicSourcePaths=false", "-o", directory, "-v", "q", "--nologo"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(result.ExitCode).IsEqualTo(0);
    }

    /// <summary>Deletes the temporary compiled action output folder.</summary>
    [After(Class)]
    public static void CleanUpBuild()
    {
        if (_buildDirectory is { } directory && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Verifies that End rewrites Windows, macOS, Linux and relative Cobertura paths to local workspace files.</summary>
    /// <param name="cancellationToken">Cancels the child process and file operations.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task EndRewritesCrossPlatformAndRelativeCoberturaPaths(CancellationToken cancellationToken)
    {
        using var workspace = new TempWorkspace();
        var widgetPath = await workspace.CreateSourceFileAsync(Path.Combine("src", SampleFolder, "Widget.cs"), cancellationToken).ConfigureAwait(false);
        var gadgetPath = await workspace.CreateSourceFileAsync(Path.Combine("src", SampleFolder, "Gadget.cs"), cancellationToken).ConfigureAwait(false);
        var reportPath = await workspace.WriteReportAsync(
            "cross-platform.cobertura.xml",
            [
                @"D:\a\Repo\Repo\src\Sample\Widget.cs",
                @"D:\a\Repo\Repo\src\Sample\Widget.cs",
                "/Users/runner/work/Repo/Repo/src/Sample/Gadget.cs",
                @"src\Sample\Widget.cs",
                widgetPath,
            ],
            cancellationToken).ConfigureAwait(false);

        await workspace.RunEndAsync(ActionDll, cancellationToken).ConfigureAwait(false);

        var filenames = ReadClassFilenames(reportPath);
        await Assert.That(filenames).IsEquivalentTo([widgetPath, widgetPath, gadgetPath, widgetPath, widgetPath]);
    }

    /// <summary>Verifies that End leaves unmatched external paths and outside-workspace paths unchanged.</summary>
    /// <param name="cancellationToken">Cancels the child process and file operations.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task EndLeavesOutsideWorkspaceOrMissingFilesUnchanged(CancellationToken cancellationToken)
    {
        using var outside = new TempWorkspace();
        var outsideFile = await outside.CreateSourceFileAsync("Outside.cs", cancellationToken).ConfigureAwait(false);
        using var workspace = new TempWorkspace();
        var traversal = Path.Combine("..", Path.GetFileName(outside.Root), "Outside.cs");
        const string externalNuGet = @"C:\Users\runneradmin\.nuget\packages\Example\1.0.0\Example.cs";
        var reportPath = await workspace.WriteReportAsync(
            "unchanged.cobertura.xml",
            [outsideFile, traversal, externalNuGet, string.Empty],
            cancellationToken).ConfigureAwait(false);

        await workspace.RunEndAsync(ActionDll, cancellationToken).ConfigureAwait(false);

        var filenames = ReadClassFilenames(reportPath);
        await Assert.That(filenames).IsEquivalentTo([outsideFile, traversal, externalNuGet, string.Empty]);
    }

    /// <summary>Finds the actions-common repository root from GITHUB_WORKSPACE, the working directory, or this file's path.</summary>
    /// <param name="sourceFile">Filled in by the compiler with this file's path.</param>
    /// <returns>The repository root path.</returns>
    /// <exception cref="DirectoryNotFoundException">The repository root could not be located.</exception>
    private static string FindRepositoryRoot([CallerFilePath] string sourceFile = "")
    {
        string?[] starts =
        [
            Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"),
            Directory.GetCurrentDirectory(),
            Path.GetDirectoryName(sourceFile),
        ];

        foreach (var start in starts)
        {
            if (string.IsNullOrEmpty(start))
            {
                continue;
            }

            for (var current = new DirectoryInfo(start); current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, ActionScriptRelativePath)))
                {
                    return current.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not find the actions-common repository root.");
    }

    /// <summary>Reads the filename attributes of every class element in a Cobertura report.</summary>
    /// <param name="reportPath">The Cobertura XML file.</param>
    /// <returns>The recorded filename values in document order.</returns>
    private static List<string> ReadClassFilenames(string reportPath)
    {
        List<string> filenames = [];
        foreach (var element in XDocument.Load(reportPath).Descendants("class"))
        {
            filenames.Add((string?)element.Attribute("filename") ?? string.Empty);
        }

        return filenames;
    }

    /// <summary>Owns a temporary workspace directory for testing Cobertura path rewriting.</summary>
    private sealed class TempWorkspace : IDisposable
    {
        /// <summary>Initializes a new instance of the <see cref="TempWorkspace"/> class.</summary>
        internal TempWorkspace() => Root = Directory.CreateTempSubdirectory("sonarcloud-ws-").FullName;

        /// <summary>Gets the full path of the temporary workspace.</summary>
        internal string Root { get; }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }

        /// <summary>Creates an empty C# file inside the workspace.</summary>
        /// <param name="relativePath">The workspace-relative file path.</param>
        /// <param name="cancellationToken">Cancels the file write.</param>
        /// <returns>The full path of the created file.</returns>
        internal async Task<string> CreateSourceFileAsync(string relativePath, CancellationToken cancellationToken)
        {
            var fullPath = Path.Combine(Root, relativePath);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, "// sample", cancellationToken).ConfigureAwait(false);
            return fullPath;
        }

        /// <summary>Writes a minimal Cobertura report under TestResults/collected inside the workspace.</summary>
        /// <param name="fileName">The report file name.</param>
        /// <param name="classFiles">The class filename attributes to write.</param>
        /// <param name="cancellationToken">Cancels the file write.</param>
        /// <returns>The full path of the written Cobertura XML file.</returns>
        internal async Task<string> WriteReportAsync(string fileName, string[] classFiles, CancellationToken cancellationToken)
        {
            var directory = Path.Combine(Root, "src", "TestResults", "collected");
            _ = Directory.CreateDirectory(directory);
            var reportPath = Path.Combine(directory, fileName);
            var classes = new XElement("classes");
            foreach (var classFile in classFiles)
            {
                classes.Add(new XElement("class", new XAttribute("name", SampleFolder), new XAttribute("filename", classFile)));
            }

            var document = new XDocument(new XElement("coverage", new XElement("packages", new XElement("package", classes))));
            await File.WriteAllTextAsync(reportPath, document.ToString(), cancellationToken).ConfigureAwait(false);
            return reportPath;
        }

        /// <summary>Runs sonarcloud.dll end against the workspace's src directory.</summary>
        /// <param name="actionDll">The compiled sonarcloud.dll path.</param>
        /// <param name="cancellationToken">Cancels the process.</param>
        /// <returns>A task representing the asynchronous process execution.</returns>
        internal async Task RunEndAsync(string actionDll, CancellationToken cancellationToken)
        {
            _ = Directory.CreateDirectory(Path.Combine(Root, "src"));
            var start = new ProcessStartInfo("dotnet", [actionDll, "end", "src"]) { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GITHUB_WORKSPACE"] = Root;
            start.Environment["PATH"] = Path.GetDirectoryName(Environment.ProcessPath)!;
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
