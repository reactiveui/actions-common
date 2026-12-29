#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:include ../actions/GitHubActions.cs
#:include ../actions/dotnet-test/TestModule.cs
#:include ../actions/dotnet-test/TestModules.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;

namespace ActionsCommon.Tests;

/// <summary>Verifies how the .NET test action lists test applications and plans the dotnet test runs.</summary>
public sealed class TestModulesTests
{
    /// <summary>The older framework of the sample projects.</summary>
    private const string Net10 = "net10.0";

    /// <summary>The newer framework of the sample projects.</summary>
    private const string Net11 = "net11.0";

    /// <summary>The project the sample modules belong to.</summary>
    private const string SampleProject = "Sample.csproj";

    /// <summary>The module name of the sample project.</summary>
    private const string SampleName = "Sample";

    /// <summary>The fixture project that forbids parallel frameworks.</summary>
    private const string SingleProject = "Single";

    /// <summary>The number of modules that makes one command line too long.</summary>
    private const int ManyModules = 600;

    /// <summary>The longest command line Windows accepts.</summary>
    private const int WindowsCommandLineLimit = 32_767;

    /// <summary>Verifies that every line a project writes is read back, separators in values included.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ParseReadsEveryValue()
    {
        var module = TestModules.Parse(
        [
            "Project=/src/a=b/Sample.csproj",
            "TargetFramework=net11.0",
            "IsTestingPlatformApplication=true",
            "TargetPath=/src/out/Sample.dll",
            "RunCommand=/src/out/Sample",
            "RunArguments=",
            "RunWorkingDirectory=",
            "TfmsInParallel=false",
            "LaunchSettings=True",
        ]);

        await Assert.That(module).IsEqualTo(new("/src/a=b/Sample.csproj", Net11, true, "/src/out/Sample.dll", "/src/out/Sample", string.Empty, string.Empty, false, true));
    }

    /// <summary>Verifies that frameworks run in parallel unless the project says otherwise.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ParseRunsFrameworksInParallelByDefault()
    {
        var module = TestModules.Parse(["TfmsInParallel="]);

        using (Assert.Multiple())
        {
            await Assert.That(module.TfmsInParallel).IsTrue();
            await Assert.That(module.IsTestingPlatformApplication).IsFalse();
        }
    }

    /// <summary>Verifies that a module needing more than a file to run is reported with the reason.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task UnsupportedReasonNamesWhatTestModulesCannotApply()
    {
        var folder = Path.GetTempPath();
        var module = Module(SampleProject, Net11, Path.Combine(folder, SampleName));
        var muxer = module with { RunCommand = "dotnet", RunArguments = $"exec \"{module.TargetPath}\"" };

        using (Assert.Multiple())
        {
            await Assert.That(TestModules.UnsupportedReason(module, folder)).IsNull();
            await Assert.That(TestModules.UnsupportedReason(module with { RunWorkingDirectory = folder }, folder)).IsNull();
            await Assert.That(TestModules.UnsupportedReason(muxer, folder)).IsNull();
            await Assert.That(TestModules.ModuleFile(muxer)).IsEqualTo(module.TargetPath);
            await Assert.That(TestModules.UnsupportedReason(module with { HasLaunchSettings = true }, folder)).IsEqualTo("has launch settings");
            await Assert.That(TestModules.UnsupportedReason(module with { RunArguments = "--extra" }, folder)).IsEqualTo("sets RunArguments");
            await Assert.That(TestModules.UnsupportedReason(module with { RunWorkingDirectory = Path.Combine(folder, "data") }, folder)).IsEqualTo("sets RunWorkingDirectory");
        }
    }

    /// <summary>Verifies that one run holds every module once, with patterns relative to the folder that holds them all.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PlanRunsNamesEachModuleOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "plan");
        var first = Module("A.csproj", Net11, Path.Combine(root, "a", Net11, "A"));
        var second = Module("B.csproj", Net11, Path.Combine(root, "b", "B"));

        var (folder, runs) = TestModules.PlanRuns([first, second, first]);

        using (Assert.Multiple())
        {
            await Assert.That(folder).IsEqualTo(root);
            await Assert.That(runs).IsEquivalentTo(["a/net11.0/A;b/B"]);
        }
    }

    /// <summary>Verifies that frameworks of a project that forbids parallel runs go into separate runs.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PlanRunsSeparatesFrameworksThatMustNotRunTogether()
    {
        var root = Path.Combine(Path.GetTempPath(), "plan");
        var older = Module(SampleProject, Net10, Path.Combine(root, Net10, SampleName)) with { TfmsInParallel = false };
        var newer = Module(SampleProject, Net11, Path.Combine(root, Net11, SampleName)) with { TfmsInParallel = false };
        var other = Module("Other.csproj", Net11, Path.Combine(root, "Other"));

        var (_, runs) = TestModules.PlanRuns([older, newer, other]);

        await Assert.That(runs).IsEquivalentTo(["net10.0/Sample;Other", "net11.0/Sample"]);
    }

    /// <summary>Verifies that a long module list is split so that no command line is too long for Windows.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PlanRunsKeepsEveryCommandLineShortEnoughForWindows()
    {
        var root = Path.Combine(Path.GetTempPath(), "plan");
        List<TestModule> modules = [];
        for (var i = 0; i < ManyModules; i++)
        {
            var name = $"Sample.Long.Project.Name.Number{i}.Tests";
            modules.Add(Module(name, Net11, Path.Combine(root, name, "bin", "Release", Net11, name)));
        }

        var (_, runs) = TestModules.PlanRuns(modules);
        HashSet<string> patterns = [with(StringComparer.Ordinal)];
        var longest = 0;
        foreach (var run in runs)
        {
            patterns.UnionWith(run.Split(';'));
            longest = Math.Max(longest, run.Length);
        }

        using (Assert.Multiple())
        {
            await Assert.That(runs.Count).IsGreaterThan(1);
            await Assert.That(longest).IsLessThan(WindowsCommandLineLimit);
            await Assert.That(patterns.Count).IsEqualTo(ManyModules);
        }
    }

    /// <summary>
    /// Verifies the listing against MSBuild: each framework of a test application is listed, while a library and a
    /// project the solution leaves out of the configuration are not.
    /// </summary>
    /// <param name="cancellationToken">Cancels the restore and the file writes.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ListReturnsTheTestApplicationsTheSolutionBuilds(CancellationToken cancellationToken)
    {
        var folder = Directory.CreateTempSubdirectory("test-modules-").FullName;
        try
        {
            const string testProperties = "<IsTestProject>true</IsTestProject><IsTestingPlatformApplication>true</IsTestingPlatformApplication><OutputType>Exe</OutputType>";
            await WriteProjectAsync(folder, "Multi", $"<TargetFrameworks>{Net10};{Net11}</TargetFrameworks>{testProperties}", cancellationToken);
            await WriteProjectAsync(folder, SingleProject, $"<TargetFramework>{Net11}</TargetFramework><TestTfmsInParallel>false</TestTfmsInParallel>{testProperties}", cancellationToken);
            await WriteProjectAsync(folder, "Library", $"<TargetFramework>{Net11}</TargetFramework>", cancellationToken);
            await WriteProjectAsync(folder, "LeftOut", $"<TargetFramework>{Net11}</TargetFramework>{testProperties}", cancellationToken);
            var solution = Path.Combine(folder, "Sample.slnx");
            await File.WriteAllTextAsync(
                solution,
                """
                <Solution>
                  <Project Path="Multi/Multi.csproj" />
                  <Project Path="Single/Single.csproj" />
                  <Project Path="Library/Library.csproj" />
                  <Project Path="LeftOut/LeftOut.csproj">
                    <Build Solution="Release|Any CPU" Project="false" />
                  </Project>
                </Solution>
                """,
                cancellationToken);
            var restore = await Process.RunAsync("dotnet", ["restore", solution], cancellationToken: cancellationToken);
            await Assert.That(restore.ExitCode).IsEqualTo(0);

            var (exitCode, modules) = await TestModules.ListAsync(folder, solution, "Release", cancellationToken);
            List<string> listed = [];
            var sequential = string.Empty;
            foreach (var module in modules)
            {
                listed.Add($"{Path.GetFileNameWithoutExtension(module.Project)} {module.TargetFramework}");
                sequential = module.TfmsInParallel ? sequential : Path.GetFileName(module.TargetPath);
            }

            using (Assert.Multiple())
            {
                await Assert.That(exitCode).IsEqualTo(0);
                await Assert.That(listed).IsEquivalentTo([$"Multi {Net10}", $"Multi {Net11}", $"{SingleProject} {Net11}"]);
                await Assert.That(modules.TrueForAll(static m => m.IsTestingPlatformApplication && m.RunCommand.Length != 0)).IsTrue();
                await Assert.That(sequential).IsEqualTo($"{SingleProject}.dll");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Makes a module whose app host is the given file.</summary>
    /// <param name="project">The project.</param>
    /// <param name="framework">The framework.</param>
    /// <param name="file">The app host.</param>
    /// <returns>The module.</returns>
    private static TestModule Module(string project, string framework, string file) =>
        new(project, framework, true, $"{file}.dll", file, string.Empty, string.Empty, true, false);

    /// <summary>Writes an SDK project with the given properties.</summary>
    /// <param name="folder">The solution folder.</param>
    /// <param name="name">The project name.</param>
    /// <param name="properties">The property elements.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static async Task WriteProjectAsync(string folder, string name, string properties, CancellationToken cancellationToken)
    {
        var project = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(project, $"{name}.csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{properties}</PropertyGroup></Project>",
            cancellationToken);
    }
}
