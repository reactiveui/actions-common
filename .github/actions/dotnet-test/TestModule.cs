// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace ActionsCommon;

/// <summary>What MSBuild says about one test project built for one framework.</summary>
/// <param name="Project">The project file.</param>
/// <param name="TargetFramework">The framework.</param>
/// <param name="IsTestingPlatformApplication">False for a test project that dotnet test cannot run on this system.</param>
/// <param name="TargetPath">The built assembly.</param>
/// <param name="RunCommand">The app host, or the muxer.</param>
/// <param name="RunArguments">The arguments of the run command.</param>
/// <param name="RunWorkingDirectory">The folder the project wants to run in, or empty.</param>
/// <param name="TfmsInParallel">False when the project's frameworks must not run at the same time.</param>
/// <param name="HasLaunchSettings">True when the project has a launch profile dotnet test would apply.</param>
internal sealed record TestModule(
    string Project,
    string TargetFramework,
    bool IsTestingPlatformApplication,
    string TargetPath,
    string RunCommand,
    string RunArguments,
    string RunWorkingDirectory,
    bool TfmsInParallel,
    bool HasLaunchSettings);
