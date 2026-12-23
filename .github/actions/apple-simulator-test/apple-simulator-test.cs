#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ActionsCommon;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Runs a .NET test project or watchOS Xcode scheme on its simulator.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing or invalid arguments.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code for a failed setup step.</summary>
    private const int SetupFailed = 1;

    /// <summary>The prefix of a runtime identifier in simctl's device list.</summary>
    private const string RuntimePrefix = "com.apple.CoreSimulator.SimRuntime.";

    /// <summary>The variable that tells the test project which simulator it runs on.</summary>
    private const string SimulatorVariable = "APPLE_SIMULATOR_UDID";

    /// <summary>The simctl state of a running simulator.</summary>
    private const string BootedState = "Booted";

    /// <summary>The simctl property that names a runtime or device type.</summary>
    private const string IdentifierProperty = "identifier";

    /// <summary>The simulator platforms, by target framework platform.</summary>
    private static readonly Dictionary<string, SimulatorPlatform> Platforms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ios"] = new("iOS", "iPhone", "iphonesimulator"),
        ["tvos"] = new("tvOS", "Apple TV", "appletvsimulator"),
        ["watchos"] = new("watchOS", "Apple Watch", "watchsimulator"),
    };

    /// <summary>Runs the tests on a booted simulator.</summary>
    /// <param name="args">The test project, target framework, configuration, device name and boot timeout in seconds.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var project, var framework, var configuration, var deviceName, var bootTimeout]
            || !int.TryParse(bootTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out var bootSeconds))
        {
            GitHubActions.Error("Expected the project, framework, configuration, device name and boot timeout arguments.");
            return UsageError;
        }

        if (!OperatingSystem.IsMacOS())
        {
            GitHubActions.Error("The Apple simulator test needs a macOS runner.");
            return UsageError;
        }

        // net11.0-ios26.0 -> ios
        var platformName = framework[(framework.IndexOf('-', StringComparison.Ordinal) + 1)..].TrimEnd("0123456789.".ToCharArray());
        if (!Platforms.TryGetValue(platformName, out var platform))
        {
            GitHubActions.Error($"Expected an iOS or tvOS target framework or watchos. Received '{framework}'.");
            return UsageError;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        if (await ChooseSimulatorAsync(platform, deviceName, cancellation.Token).ConfigureAwait(false) is not { } simulator)
        {
            return SetupFailed;
        }

        GitHubActions.Info($"Using {simulator.Name} on {platform.Name} {simulator.Version} ({simulator.Udid}).");

        // A hosted runner is discarded after the job, so nothing is shut down or deleted afterwards.
        if (!await BootAsync(simulator.Udid, TimeSpan.FromSeconds(bootSeconds), simulator.State != BootedState, cancellation.Token).ConfigureAwait(false))
        {
            return SetupFailed;
        }

        var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
        if (platformName.Equals("watchos", StringComparison.OrdinalIgnoreCase))
        {
            // watchOS has no .NET workload. Use the checkout's shared Xcode scheme.
            string[] arguments = ["test", "-scheme", project, "-configuration", configuration, "-destination", $"platform=watchOS Simulator,id={simulator.Udid}"];
            var start = new ProcessStartInfo("xcodebuild", arguments) { WorkingDirectory = workspace };
            var schemeExit = await GitHubActions.RunGroupAsync($"Run watchOS scheme {project} on {simulator.Name}", start, cancellationToken: cancellation.Token).ConfigureAwait(false);
            return await SummariseAsync(schemeExit, $"{project} on {simulator.Name} ({platform.Name} {simulator.Version})").ConfigureAwait(false);
        }

        var testExit = await TestAsync(Path.GetFullPath(project, workspace), framework, configuration, simulator.Udid, cancellation.Token).ConfigureAwait(false);
        return await SummariseAsync(testExit, $"{Path.GetFileName(project)} on {simulator.Name} ({platform.Name} {simulator.Version})").ConfigureAwait(false);
    }

    /// <summary>Writes the simulator test result to the job summary.</summary>
    /// <param name="exitCode">The exit code of the test run.</param>
    /// <param name="scope">The tested project or scheme and the simulator it ran on.</param>
    /// <returns>The exit code, unchanged.</returns>
    private static async Task<int> SummariseAsync(int exitCode, string scope)
    {
        var result = exitCode is 0 ? "passed" : $"failed (exit {exitCode})";
        await GitHubActions.AppendSummaryAsync(
            $"### {GitHubActions.StatusIcon(exitCode is 0)} Simulator tests {result}: {GitHubActions.EscapeMarkdownCell(scope)}\n\n",
            CancellationToken.None).ConfigureAwait(false);
        return exitCode;
    }

    /// <summary>Picks the simulator to test on: a device on the runtime that matches the selected Xcode's SDK, made when the image has none.</summary>
    /// <param name="platform">The simulator platform.</param>
    /// <param name="deviceName">The exact device name, or empty for the platform's first device.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The simulator, or <see langword="null"/> after reporting why none could be chosen.</returns>
    private static async Task<Simulator?> ChooseSimulatorAsync(SimulatorPlatform platform, string deviceName, CancellationToken cancellationToken)
    {
        if (await FindRuntimeAsync(platform, cancellationToken).ConfigureAwait(false) is not { } runtime)
        {
            return null;
        }

        var simulator = await FindSimulatorAsync(runtime, platform, deviceName, cancellationToken).ConfigureAwait(false)
            ?? await CreateSimulatorAsync(runtime, platform, deviceName, cancellationToken).ConfigureAwait(false);
        if (simulator is null)
        {
            GitHubActions.Error($"No available {platform.Name} {runtime.Version} simulator matches '{(deviceName is "" ? platform.DevicePrefix : deviceName)}'.");
        }

        return simulator;
    }

    /// <summary>
    /// Finds the simulator runtime that matches the selected Xcode's SDK, downloading it when the runner image does not have it. The image
    /// installs no simulator runtimes for an Xcode release candidate, and an Apple workload built for that SDK cannot deploy to another runtime.
    /// </summary>
    /// <param name="platform">The simulator platform.</param>
    /// <param name="cancellationToken">Cancels the lookup and download.</param>
    /// <returns>The runtime, or <see langword="null"/> when none matches even after the download.</returns>
    private static async Task<SimulatorRuntime?> FindRuntimeAsync(SimulatorPlatform platform, CancellationToken cancellationToken)
    {
        var sdk = Version.Parse((await ReadAsync(new("xcrun", ["--sdk", platform.SdkName, "--show-sdk-version"]), cancellationToken).ConfigureAwait(false)).Trim());
        return await ListRuntimeAsync(platform, sdk, cancellationToken).ConfigureAwait(false)
            ?? await DownloadRuntimeAsync(platform, sdk, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Retries the catalog download when Xcode cannot reach Apple's simulator service.</summary>
    /// <param name="platform">The selected simulator platform.</param>
    /// <param name="sdk">The SDK selected by Xcode.</param>
    /// <param name="cancellationToken">Cancels downloads and runtime checks.</param>
    /// <returns>The matching installed runtime, or null after reporting the failure.</returns>
    private static async Task<SimulatorRuntime?> DownloadRuntimeAsync(SimulatorPlatform platform, Version sdk, CancellationToken cancellationToken)
    {
        const int MaxAttempts = 3;
        const int DownloadFailure = 70;
        const int RetrySeconds = 15;
        var runtime = $"{platform.Name} {sdk} simulator runtime";
        var attempt = 0;
        while (true)
        {
            attempt++;
            var exitCode = await GitHubActions.RunGroupAsync(
                $"Download the {runtime} (attempt {attempt} of {MaxAttempts})",
                new("xcodebuild", ["-downloadPlatform", platform.Name]),
                reportFailure: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (exitCode == 0)
            {
                var installed = await ListRuntimeAsync(platform, sdk, cancellationToken).ConfigureAwait(false);
                if (installed is null)
                {
                    GitHubActions.Error($"Xcode finished downloading but simctl lists no available {runtime}.");
                }

                return installed;
            }

            if (exitCode != DownloadFailure || attempt == MaxAttempts)
            {
                GitHubActions.Error($"Xcode could not download the {runtime} (exit {exitCode}). See the download log for attempt {attempt}.");
                return null;
            }

            GitHubActions.Warning($"Xcode failed to download the {runtime} (exit {exitCode}). Retrying after a runtime check.");
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(RetrySeconds * attempt));
            _ = await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            if (await ListRuntimeAsync(platform, sdk, cancellationToken).ConfigureAwait(false) is { } available)
            {
                return available;
            }
        }
    }

    /// <summary>Lists the available simulator runtimes and picks the one of the platform whose major and minor version are the SDK's.</summary>
    /// <param name="platform">The simulator platform.</param>
    /// <param name="sdk">The SDK version.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The runtime, or <see langword="null"/> when none is installed.</returns>
    private static async Task<SimulatorRuntime?> ListRuntimeAsync(SimulatorPlatform platform, Version sdk, CancellationToken cancellationToken)
    {
        using var list = JsonDocument.Parse(await ReadAsync(Simctl("list", "runtimes", "available", "--json"), cancellationToken).ConfigureAwait(false));
        var runtimePrefix = $"{RuntimePrefix}{platform.Name}-";
        foreach (var runtime in list.RootElement.GetProperty("runtimes").EnumerateArray())
        {
            var identifier = runtime.GetProperty(IdentifierProperty).GetString() ?? string.Empty;
            if (!TryParseVersion(identifier, runtimePrefix, out var version) || version.Major != sdk.Major || version.Minor != sdk.Minor)
            {
                continue;
            }

            var types = new List<DeviceType>();
            foreach (var type in runtime.GetProperty("supportedDeviceTypes").EnumerateArray())
            {
                types.Add(new(type.GetProperty(IdentifierProperty).GetString() ?? string.Empty, type.GetProperty("name").GetString() ?? string.Empty));
            }

            return new(identifier, version, types);
        }

        return null;
    }

    /// <summary>Makes a simulator on the runtime when the runner image has no device for it.</summary>
    /// <param name="runtime">The runtime.</param>
    /// <param name="platform">The simulator platform.</param>
    /// <param name="deviceName">The exact device name, or empty for the platform's first device.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    /// <returns>The simulator, or <see langword="null"/> when no device type matches.</returns>
    private static async Task<Simulator?> CreateSimulatorAsync(SimulatorRuntime runtime, SimulatorPlatform platform, string deviceName, CancellationToken cancellationToken)
    {
        var match = deviceName is "" ? platform.DevicePrefix : deviceName;
        foreach (var type in runtime.DeviceTypes)
        {
            if (deviceName is "" ? !type.Name.StartsWith(match, StringComparison.Ordinal) : type.Name != match)
            {
                continue;
            }

            var udid = (await ReadAsync(Simctl("create", type.Name, type.Identifier, runtime.Identifier), cancellationToken).ConfigureAwait(false)).Trim();
            GitHubActions.Info($"Created simulator {type.Name} ({udid}) for {runtime.Identifier}.");
            return new(udid, type.Name, "Shutdown", runtime.Version);
        }

        return null;
    }

    /// <summary>Finds an available simulator on the runtime whose name matches.</summary>
    /// <param name="runtime">The runtime.</param>
    /// <param name="platform">The simulator platform.</param>
    /// <param name="deviceName">The exact device name, or empty for the platform's first device.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The simulator, or <see langword="null"/> when none matches.</returns>
    private static async Task<Simulator?> FindSimulatorAsync(SimulatorRuntime runtime, SimulatorPlatform platform, string deviceName, CancellationToken cancellationToken)
    {
        using var list = JsonDocument.Parse(await ReadAsync(Simctl("list", "devices", "available", "--json"), cancellationToken).ConfigureAwait(false));
        foreach (var devices in list.RootElement.GetProperty("devices").EnumerateObject())
        {
            if (devices.Name == runtime.Identifier)
            {
                return FindDevice(devices.Value, deviceName is "" ? platform.DevicePrefix : deviceName, deviceName is "", runtime.Version);
            }
        }

        return null;
    }

    /// <summary>Finds the first device of one runtime whose name matches.</summary>
    /// <param name="devices">The runtime's devices.</param>
    /// <param name="match">The device name, or the start of it.</param>
    /// <param name="prefix">Whether <paramref name="match"/> is the start of the name rather than all of it.</param>
    /// <param name="version">The runtime's version.</param>
    /// <returns>The simulator, or <see langword="null"/> when none matches.</returns>
    private static Simulator? FindDevice(JsonElement devices, string match, bool prefix, Version version)
    {
        foreach (var device in devices.EnumerateArray())
        {
            var name = device.GetProperty("name").GetString() ?? string.Empty;
            if (prefix ? !name.StartsWith(match, StringComparison.Ordinal) : name != match)
            {
                continue;
            }

            return new(device.GetProperty("udid").GetString() ?? string.Empty, name, device.GetProperty("state").GetString() ?? string.Empty, version);
        }

        return null;
    }

    /// <summary>Builds a simctl command.</summary>
    /// <param name="arguments">The simctl arguments.</param>
    /// <returns>The command.</returns>
    private static ProcessStartInfo Simctl(params string[] arguments) => new("xcrun", ["simctl", .. arguments]);

    /// <summary>Reads the version from a simctl runtime identifier such as com.apple.CoreSimulator.SimRuntime.iOS-26-0.</summary>
    /// <param name="runtime">The runtime identifier.</param>
    /// <param name="runtimePrefix">The identifier prefix of the wanted platform.</param>
    /// <param name="version">The version.</param>
    /// <returns>Whether the runtime belongs to the wanted platform.</returns>
    private static bool TryParseVersion(string runtime, string runtimePrefix, out Version version)
    {
        version = new();
        return runtime.StartsWith(runtimePrefix, StringComparison.Ordinal)
            && Version.TryParse(runtime[runtimePrefix.Length..].Replace('-', '.'), out version!);
    }

    /// <summary>Boots the simulator when it is not running and waits until it has finished booting.</summary>
    /// <param name="udid">The simulator.</param>
    /// <param name="timeout">How long the boot may take.</param>
    /// <param name="boot">Whether the simulator needs booting.</param>
    /// <param name="cancellationToken">Cancels the boot.</param>
    /// <returns>Whether the simulator booted in time.</returns>
    private static async Task<bool> BootAsync(string udid, TimeSpan timeout, bool boot, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return (!boot || await GitHubActions.TryRunGroupAsync("Boot the simulator", Simctl("boot", udid), deadline.Token).ConfigureAwait(false))
                && await GitHubActions.TryRunGroupAsync("Wait for the simulator to boot", Simctl("bootstatus", udid, "-b"), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            GitHubActions.Error($"The simulator did not boot within {timeout}.");
            return false;
        }
    }

    /// <summary>Runs dotnet test on the project with the simulator as its device.</summary>
    /// <param name="project">The test project.</param>
    /// <param name="framework">The iOS or tvOS target framework to test.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="udid">The simulator.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The dotnet test exit code.</returns>
    private static async Task<int> TestAsync(string project, string framework, string configuration, string udid, CancellationToken cancellationToken)
    {
        // The global.json nearest the working folder picks the test runner, so start beside the project.
        string[] arguments = ["test", "--project", project, "--framework", framework, "--configuration", configuration, "--device", udid];
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = Path.GetDirectoryName(project) ?? Directory.GetCurrentDirectory() };
        start.Environment[SimulatorVariable] = udid;
        return await GitHubActions.RunGroupAsync($"Run tests on simulator {udid} ({framework})", start, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a command and reads its output.</summary>
    /// <param name="start">The command to run.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The output.</returns>
    /// <exception cref="InvalidOperationException">The command did not start or failed.</exception>
    private static async Task<string> ReadAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var status = await process.WaitForExitStatusAsync(cancellationToken).ConfigureAwait(false);
        return status.ExitCode == 0 ? output : throw new InvalidOperationException($"{start.FileName} failed with exit code {status.ExitCode}.");
    }

    /// <summary>An available simulator.</summary>
    /// <param name="Udid">The simulator's identifier.</param>
    /// <param name="Name">The device name.</param>
    /// <param name="State">The simctl state, such as Shutdown or Booted.</param>
    /// <param name="Version">The version of its runtime.</param>
    private sealed record Simulator(string Udid, string Name, string State, Version Version);

    /// <summary>A simulator platform.</summary>
    /// <param name="Name">The platform name in simctl runtime identifiers, such as iOS.</param>
    /// <param name="DevicePrefix">The device name prefix chosen when no device name is given.</param>
    /// <param name="SdkName">The simulator SDK name that xcrun takes, such as iphonesimulator.</param>
    private sealed record SimulatorPlatform(string Name, string DevicePrefix, string SdkName);

    /// <summary>An installed simulator runtime.</summary>
    /// <param name="Identifier">The runtime identifier, such as com.apple.CoreSimulator.SimRuntime.iOS-27-3.</param>
    /// <param name="Version">The runtime version.</param>
    /// <param name="DeviceTypes">The device types the runtime can host.</param>
    private sealed record SimulatorRuntime(string Identifier, Version Version, List<DeviceType> DeviceTypes);

    /// <summary>A kind of simulated device.</summary>
    /// <param name="Identifier">The device type identifier.</param>
    /// <param name="Name">The device type name, such as iPhone 18 Pro Max.</param>
    private sealed record DeviceType(string Identifier, string Name);
}
