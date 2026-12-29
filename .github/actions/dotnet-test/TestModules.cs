// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;

namespace ActionsCommon;

/// <summary>Lists the test applications of a build with MSBuild, so dotnet test can run them without loading MSBuild.</summary>
internal static class TestModules
{
    /// <summary>The longest argument list given to one dotnet test run. Windows limits a command line to 32767 characters.</summary>
    private const int MaxPatternLength = 28_000;

    /// <summary>The target each project runs to describe its test application.</summary>
    private const string ListTarget = "_ActionsCommonListTestModules";

    /// <summary>Imported after the common targets of a project that has one target framework, or of one framework's build.</summary>
    private const string ProjectTargets = """
        <Project>
          <Import Project="$(ActionsCommonChainedTargets)" Condition="'$(ActionsCommonChainedTargets)' != '' and Exists('$(ActionsCommonChainedTargets)')" />
          <Target Name="_ActionsCommonListTestModules">
            <CallTarget Targets="_ActionsCommonWriteTestModule" Condition="'$(IsTestingPlatformApplication)' == 'true' or '$(IsTestProject)' == 'true'" />
          </Target>
          <Target Name="_ActionsCommonWriteTestModule" DependsOnTargets="ComputeRunArguments">
            <PropertyGroup>
              <_ActionsCommonInParallel>$(TestTfmsInParallel)</_ActionsCommonInParallel>
              <_ActionsCommonInParallel Condition="'$(_ActionsCommonInParallel)' == ''">$(BuildInParallel)</_ActionsCommonInParallel>
              <_ActionsCommonDesigner>$(AppDesignerFolder)</_ActionsCommonDesigner>
              <_ActionsCommonDesigner Condition="'$(_ActionsCommonDesigner)' == ''">Properties</_ActionsCommonDesigner>
              <_ActionsCommonLaunchSettings>false</_ActionsCommonLaunchSettings>
              <_ActionsCommonLaunchSettings
                  Condition="Exists('$(MSBuildProjectDirectory)/$(_ActionsCommonDesigner)/launchSettings.json')
                             or Exists('$(MSBuildProjectDirectory)/$(MSBuildProjectName).run.json')">true</_ActionsCommonLaunchSettings>
            </PropertyGroup>
            <ItemGroup>
              <_ActionsCommonLine Include="Project=$([MSBuild]::Escape('$(MSBuildProjectFullPath)'))" />
              <_ActionsCommonLine Include="TargetFramework=$(TargetFramework)" />
              <_ActionsCommonLine Include="IsTestingPlatformApplication=$(IsTestingPlatformApplication)" />
              <_ActionsCommonLine Include="TargetPath=$([MSBuild]::Escape('$(TargetPath)'))" />
              <_ActionsCommonLine Include="RunCommand=$([MSBuild]::Escape('$(RunCommand)'))" />
              <_ActionsCommonLine Include="RunArguments=$([MSBuild]::Escape('$(RunArguments)'))" />
              <_ActionsCommonLine Include="RunWorkingDirectory=$([MSBuild]::Escape('$(RunWorkingDirectory)'))" />
              <_ActionsCommonLine Include="TfmsInParallel=$(_ActionsCommonInParallel)" />
              <_ActionsCommonLine Include="LaunchSettings=$(_ActionsCommonLaunchSettings)" />
            </ItemGroup>
            <WriteLinesToFile File="$(ActionsCommonModuleList)/$([System.Guid]::NewGuid().ToString('N')).module" Lines="@(_ActionsCommonLine)" />
          </Target>
        </Project>
        """;

    /// <summary>Imported after the targets of a multi-targeted project, to ask each framework in turn.</summary>
    private const string CrossTargetingTargets = """
        <Project>
          <Import Project="$(ActionsCommonChainedCrossTargetingTargets)" Condition="'$(ActionsCommonChainedCrossTargetingTargets)' != '' and Exists('$(ActionsCommonChainedCrossTargetingTargets)')" />
          <Target Name="_ActionsCommonListTestModules">
            <ItemGroup>
              <_ActionsCommonFramework Include="$(TargetFrameworks)" />
            </ItemGroup>
            <MSBuild Projects="$(MSBuildProjectFullPath)" Targets="_ActionsCommonListTestModules"
                     Properties="TargetFramework=%(_ActionsCommonFramework.Identity)" BuildInParallel="true" />
          </Target>
        </Project>
        """;

    /// <summary>Runs one MSBuild invocation over a solution, solution filter or project and reads what it lists.</summary>
    /// <param name="folder">The folder to run in.</param>
    /// <param name="solutionPath">The solution, filter or project; null lets MSBuild find the one in the folder.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The exit code of MSBuild and the modules, ordered by project and framework.</returns>
    internal static async Task<(int ExitCode, List<TestModule> Modules)> ListAsync(
        string folder,
        string? solutionPath,
        string configuration,
        CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("actions-common-test-modules-");
        try
        {
            var projectTargets = Path.Combine(scratch.FullName, "project.targets");
            var crossTargets = Path.Combine(scratch.FullName, "cross.targets");
            var list = scratch.CreateSubdirectory("modules").FullName;
            await File.WriteAllTextAsync(projectTargets, ProjectTargets, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(crossTargets, CrossTargetingTargets, cancellationToken).ConfigureAwait(false);

            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, UseShellExecute = false };
            string[] solution = solutionPath is null ? [] : [solutionPath];
            string[] arguments =
            [
                "msbuild",
                .. solution,
                $"-t:{ListTarget}",
                $"-p:Configuration={configuration}",
                $"-p:ActionsCommonModuleList={list}",
                $"-p:ActionsCommonChainedTargets={Environment.GetEnvironmentVariable("CustomAfterMicrosoftCommonTargets")}",
                $"-p:ActionsCommonChainedCrossTargetingTargets={Environment.GetEnvironmentVariable("CustomAfterMicrosoftCommonCrossTargetingTargets")}",
                $"-p:CustomAfterMicrosoftCommonTargets={projectTargets}",
                $"-p:CustomAfterMicrosoftCommonCrossTargetingTargets={crossTargets}",
                "-m",
                "-nodeReuse:false",
                "-nologo",
                "-verbosity:quiet",
            ];
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            // Every MSBuild process must be gone before the tests start.
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

            var exitCode = await GitHubActions.RunGroupAsync("List the test applications with MSBuild", start, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            List<TestModule> modules = [];
            foreach (var file in Directory.GetFiles(list, "*.module"))
            {
                modules.Add(Parse(await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false)));
            }

            modules.Sort(static (left, right) =>
            {
                var byProject = string.CompareOrdinal(left.Project, right.Project);
                return byProject != 0 ? byProject : string.CompareOrdinal(left.TargetFramework, right.TargetFramework);
            });
            return (exitCode, modules);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    /// <summary>Reads the Name=value lines one project wrote.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>The module.</returns>
    internal static TestModule Parse(string[] lines)
    {
        Dictionary<string, string> values = [with(StringComparer.Ordinal)];
        foreach (var line in lines)
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0)
            {
                values[line[..separator]] = line[(separator + 1)..];
            }
        }

        return new(
            values.GetValueOrDefault("Project", string.Empty),
            values.GetValueOrDefault("TargetFramework", string.Empty),
            IsTrue(values, "IsTestingPlatformApplication"),
            values.GetValueOrDefault("TargetPath", string.Empty),
            values.GetValueOrDefault("RunCommand", string.Empty),
            values.GetValueOrDefault("RunArguments", string.Empty),
            values.GetValueOrDefault("RunWorkingDirectory", string.Empty),
            !bool.TryParse(values.GetValueOrDefault("TfmsInParallel"), out var parallel) || parallel,
            IsTrue(values, "LaunchSettings"));
    }

    /// <summary>Finds why a module cannot run through --test-modules, which takes only a file to run.</summary>
    /// <param name="module">The module.</param>
    /// <param name="folder">The folder dotnet test runs in, which a module without its own working directory inherits.</param>
    /// <returns>The reason, or null when the module can run that way.</returns>
    internal static string? UnsupportedReason(TestModule module, string folder)
    {
        if (module.HasLaunchSettings)
        {
            return "has launch settings";
        }

        if (module.RunArguments.Length != 0 && !module.RunArguments.Equals($"exec \"{module.TargetPath}\"", StringComparison.Ordinal))
        {
            return "sets RunArguments";
        }

        return module.RunWorkingDirectory.Length != 0
            && !Path.TrimEndingDirectorySeparator(Path.GetFullPath(module.RunWorkingDirectory)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                StringComparison.Ordinal)
            ? "sets RunWorkingDirectory"
            : null;
    }

    /// <summary>Gets the file dotnet test runs for a module: its app host, or its assembly when the run command is the muxer.</summary>
    /// <param name="module">The module.</param>
    /// <returns>The full path.</returns>
    internal static string ModuleFile(TestModule module) => module.RunArguments.Length == 0 ? module.RunCommand : module.TargetPath;

    /// <summary>
    /// Splits the modules into runs. A project that sets TestTfmsInParallel to false has one framework in each run,
    /// and a run never makes a command line longer than Windows accepts.
    /// </summary>
    /// <param name="modules">The modules, ordered by project and framework.</param>
    /// <returns>The folder holding every module, and for each run the patterns relative to it, separated by ';'.</returns>
    internal static (string Root, List<string> Runs) PlanRuns(List<TestModule> modules)
    {
        SortedSet<string> files = [with(StringComparer.Ordinal)];
        var waves = SplitIntoWaves(modules, files);
        var root = CommonFolder(files);
        List<string> runs = [];
        foreach (var wave in waves)
        {
            AddRuns(runs, root, wave);
        }

        return (root, runs);
    }

    /// <summary>Groups the module files so two frameworks of a sequential project never share a group.</summary>
    /// <param name="modules">The modules, ordered by project and framework.</param>
    /// <param name="files">Receives every distinct module file.</param>
    /// <returns>The groups, in the order to run them.</returns>
    private static List<List<string>> SplitIntoWaves(List<TestModule> modules, SortedSet<string> files)
    {
        List<List<string>> waves = [[]];
        Dictionary<string, int> frameworksSeen = [with(StringComparer.Ordinal)];
        foreach (var module in modules)
        {
            var file = Path.GetFullPath(ModuleFile(module));
            if (!files.Add(file))
            {
                continue;
            }

            var wave = 0;
            if (!module.TfmsInParallel)
            {
                wave = frameworksSeen.GetValueOrDefault(module.Project);
                frameworksSeen[module.Project] = wave + 1;
            }

            while (waves.Count <= wave)
            {
                waves.Add([]);
            }

            waves[wave].Add(file);
        }

        return waves;
    }

    /// <summary>Adds one wave's pattern lists, starting another where the command line would get too long.</summary>
    /// <param name="runs">The pattern lists.</param>
    /// <param name="root">The folder the patterns are relative to.</param>
    /// <param name="files">The wave's module files.</param>
    private static void AddRuns(List<string> runs, string root, List<string> files)
    {
        var patterns = string.Empty;
        foreach (var file in files)
        {
            var pattern = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (patterns.Length != 0 && patterns.Length + pattern.Length >= MaxPatternLength)
            {
                runs.Add(patterns);
                patterns = string.Empty;
            }

            patterns = patterns.Length == 0 ? pattern : string.Create(CultureInfo.InvariantCulture, $"{patterns};{pattern}");
        }

        if (patterns.Length != 0)
        {
            runs.Add(patterns);
        }
    }

    /// <summary>Finds the deepest folder that holds every file.</summary>
    /// <param name="files">The full file paths.</param>
    /// <returns>The folder, or an empty string when there are no files.</returns>
    private static string CommonFolder(IEnumerable<string> files)
    {
        string? common = null;
        foreach (var file in files)
        {
            var folder = Path.GetDirectoryName(file)!;
            common ??= folder;
            while (!Holds(common, folder))
            {
                common = Path.GetDirectoryName(common)!;
            }
        }

        return common ?? string.Empty;
    }

    /// <summary>Checks whether a folder is another folder or holds it.</summary>
    /// <param name="parent">The possible parent.</param>
    /// <param name="folder">The folder.</param>
    /// <returns>True when it does.</returns>
    private static bool Holds(string parent, string folder) =>
        folder.Equals(parent, StringComparison.Ordinal)
        || folder.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Reads a true or false value.</summary>
    /// <param name="values">The values.</param>
    /// <param name="name">The value's name.</param>
    /// <returns>True only when the value says true.</returns>
    private static bool IsTrue(Dictionary<string, string> values, string name) =>
        bool.TryParse(values.GetValueOrDefault(name), out var value) && value;
}
