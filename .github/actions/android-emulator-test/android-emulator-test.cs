#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Boots an Android emulator, runs a test project on it with dotnet test, then shuts the emulator down.</summary>
internal static partial class Program
{
    /// <summary>The exit code for missing or invalid arguments.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code for a failed setup step.</summary>
    private const int SetupFailed = 1;

    /// <summary>The console port of the emulator, which fixes its adb serial.</summary>
    private const int EmulatorPort = 5554;

    /// <summary>The SDK package and folder of the emulator.</summary>
    private const string EmulatorPackage = "emulator";

    /// <summary>The SDK package and folder of adb.</summary>
    private const string PlatformToolsPackage = "platform-tools";

    /// <summary>The name of the virtual device this action creates.</summary>
    private const string DeviceName = "actions-common-test";

    /// <summary>The device profile the virtual device copies.</summary>
    private const string DeviceProfile = "pixel_7";

    /// <summary>The variable naming the folder of virtual devices, read by both avdmanager and the emulator.</summary>
    private const string AvdHomeVariable = "ANDROID_AVD_HOME";

    /// <summary>The KVM device the emulator needs for hardware acceleration.</summary>
    private const string KvmDevice = "/dev/kvm";

    /// <summary>The seconds between boot checks.</summary>
    private const int BootPollSeconds = 5;

    /// <summary>The seconds the emulator gets to exit after it is told to.</summary>
    private const int ShutdownSeconds = 60;

    /// <summary>The license prompts sdkmanager may ask; each answer accepts one.</summary>
    private const int LicenseAnswers = 32;

    /// <summary>The adb serial of the emulator.</summary>
    private static readonly string Serial = string.Create(CultureInfo.InvariantCulture, $"emulator-{EmulatorPort}");

    /// <summary>Runs the tests on a freshly booted emulator.</summary>
    /// <param name="args">The test project, target framework, configuration, API level, system image target, ABI and boot timeout in seconds.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var project, var framework, var configuration, var apiLevel, var target, var abi, var bootTimeout]
            || !int.TryParse(bootTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out var bootSeconds))
        {
            Console.WriteLine("::error::Expected the project, framework, configuration, API level, target, ABI and boot timeout arguments.");
            return UsageError;
        }

        if (!OperatingSystem.IsLinux() || (Environment.GetEnvironmentVariable("ANDROID_HOME") ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT")) is not { } sdk)
        {
            Console.WriteLine("::error::The Android emulator test needs a Linux runner with ANDROID_HOME or ANDROID_SDK_ROOT set.");
            return UsageError;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
        var image = $"system-images;android-{apiLevel};{target};{abi}";

        // avdmanager follows XDG_CONFIG_HOME, which the runners set, but the emulator does not, so both get the same folder.
        var avdHome = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), "android-avd")).FullName;
        if (!await PrepareAsync(sdk, image, avdHome, cancellation.Token).ConfigureAwait(false))
        {
            return SetupFailed;
        }

        using var emulator = StartEmulator(sdk, avdHome);
        try
        {
            return await WaitForBootAsync(sdk, emulator, TimeSpan.FromSeconds(bootSeconds), cancellation.Token).ConfigureAwait(false)
                ? await TestAsync(Path.GetFullPath(project, workspace), framework, configuration, workspace, cancellation.Token).ConfigureAwait(false)
                : SetupFailed;
        }
        finally
        {
            await StopEmulatorAsync(sdk, emulator).ConfigureAwait(false);
        }
    }

    /// <summary>Installs the emulator and the system image, creates the virtual device and makes sure this user can use KVM.</summary>
    /// <param name="sdk">The Android SDK folder.</param>
    /// <param name="image">The system image package.</param>
    /// <param name="avdHome">The folder the virtual device is created in.</param>
    /// <param name="cancellationToken">Cancels the setup.</param>
    /// <returns>Whether every step succeeded.</returns>
    private static async Task<bool> PrepareAsync(string sdk, string image, string avdHome, CancellationToken cancellationToken)
    {
        var tools = Path.Combine(sdk, "cmdline-tools", "latest", "bin");
        ProcessStartInfo install = new(Path.Combine(tools, "sdkmanager"), ["--install", EmulatorPackage, PlatformToolsPackage, image]);
        ProcessStartInfo create = new(Path.Combine(tools, "avdmanager"), ["create", "avd", "--force", "-n", DeviceName, "-k", image, "-d", DeviceProfile]);
        create.Environment[AvdHomeVariable] = avdHome;

        // sdkmanager asks to accept each license it has not seen; avdmanager asks whether to make a custom hardware profile.
        return await RunAnsweredAsync("Install the emulator and system image", install, "y", LicenseAnswers, cancellationToken).ConfigureAwait(false)
            && await RunAnsweredAsync("Create the virtual device", create, "no", 1, cancellationToken).ConfigureAwait(false)
            && await AllowKvmAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives this user read and write access to KVM, and nobody else, when it does not have it already.</summary>
    /// <param name="cancellationToken">Cancels the change.</param>
    /// <returns>Whether this user can use KVM.</returns>
    private static async Task<bool> AllowKvmAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var probe = new FileStream(KvmDevice, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.Asynchronous);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return await RunStepAsync("Allow this user to use KVM", new("sudo", ["setfacl", "-m", $"u:{Environment.UserName}:rw", KvmDevice]), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Starts the emulator without a window, audio or snapshots.</summary>
    /// <param name="sdk">The Android SDK folder.</param>
    /// <param name="avdHome">The folder holding the virtual device.</param>
    /// <returns>The emulator process.</returns>
    /// <exception cref="InvalidOperationException">The emulator did not start.</exception>
    private static Process StartEmulator(string sdk, string avdHome)
    {
        Console.WriteLine($"Starting {DeviceName} as {Serial}.");
        string[] options = ["-avd", DeviceName, "-port", EmulatorPort.ToString(CultureInfo.InvariantCulture)];

        // Guest rendering needs no host graphics libraries; swiftshader_indirect crashes on some hosts.
        string[] headless = ["-no-window", "-no-audio", "-no-boot-anim", "-no-snapshot", "-no-metrics", "-gpu", "guest"];
        var start = new ProcessStartInfo(Path.Combine(sdk, EmulatorPackage, EmulatorPackage), [.. options, .. headless]);
        start.Environment[AvdHomeVariable] = avdHome;
        return Process.Start(start) ?? throw new InvalidOperationException("The emulator did not start.");
    }

    /// <summary>Waits until Android reports that it has booted.</summary>
    /// <param name="sdk">The Android SDK folder.</param>
    /// <param name="emulator">The emulator process.</param>
    /// <param name="timeout">How long the boot may take.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>Whether the emulator booted in time.</returns>
    private static async Task<bool> WaitForBootAsync(string sdk, Process emulator, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(BootPollSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(deadline.Token).ConfigureAwait(false))
            {
                if (emulator.HasExited)
                {
                    Console.WriteLine("::error::The emulator exited before it booted.");
                    return false;
                }

                if (await ReadAdbAsync(sdk, ["shell", "getprop", "sys.boot_completed"], deadline.Token).ConfigureAwait(false) is not "1")
                {
                    continue;
                }

                Console.WriteLine($"{Serial} has booted.");
                return true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"::error::The emulator did not boot within {timeout}.");
        }

        return false;
    }

    /// <summary>Runs dotnet test on the project with the emulator as its device.</summary>
    /// <param name="project">The test project.</param>
    /// <param name="framework">The Android target framework to test.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="workspace">The checkout folder.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The dotnet test exit code.</returns>
    private static async Task<int> TestAsync(string project, string framework, string configuration, string workspace, CancellationToken cancellationToken)
    {
        // The global.json nearest the working folder picks the test runner, so start beside the project.
        string[] arguments = ["test", "--project", project, "--framework", framework, "--configuration", configuration];
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = Path.GetDirectoryName(project) ?? workspace };

        // ANDROID_SERIAL tells adb, and the projects that check it, which device to use.
        start.Environment["ANDROID_SERIAL"] = Serial;
        var status = await Process.RunAsync(start, cancellationToken).ConfigureAwait(false);
        return status.ExitCode;
    }

    /// <summary>Asks the emulator to exit and stops it if it does not.</summary>
    /// <param name="sdk">The Android SDK folder.</param>
    /// <param name="emulator">The emulator process.</param>
    /// <returns>A task that completes when the emulator has exited.</returns>
    private static async Task StopEmulatorAsync(string sdk, Process emulator)
    {
        if (emulator.HasExited)
        {
            return;
        }

        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownSeconds));
        try
        {
            _ = await ReadAdbAsync(sdk, ["emu", "kill"], shutdown.Token).ConfigureAwait(false);
            await emulator.WaitForExitAsync(shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            emulator.Kill(entireProcessTree: true);
        }
    }

    /// <summary>Runs an adb command against the emulator and reads its output.</summary>
    /// <param name="sdk">The Android SDK folder.</param>
    /// <param name="arguments">The adb arguments after the serial.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The trimmed output.</returns>
    /// <exception cref="InvalidOperationException">adb did not start.</exception>
    private static async Task<string> ReadAdbAsync(string sdk, string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(sdk, PlatformToolsPackage, "adb"), ["-s", Serial, .. arguments]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var adb = Process.Start(start) ?? throw new InvalidOperationException("adb did not start.");
        var error = adb.StandardError.ReadToEndAsync(cancellationToken);
        var output = await adb.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        _ = await error.ConfigureAwait(false);
        await adb.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return output.Trim();
    }

    /// <summary>Runs a command that asks questions, answering each the same way.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="start">The command to run.</param>
    /// <param name="answer">The answer to give.</param>
    /// <param name="answers">How many answers to give.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>Whether the command exited with 0.</returns>
    /// <exception cref="InvalidOperationException">The command did not start.</exception>
    private static async Task<bool> RunAnsweredAsync(string title, ProcessStartInfo start, string answer, int answers, CancellationToken cancellationToken)
    {
        Console.WriteLine($"::group::{title}");
        start.RedirectStandardInput = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start.");
        for (var index = 0; index < answers; index++)
        {
            await process.StandardInput.WriteLineAsync(answer.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        process.StandardInput.Close();
        var status = await process.WaitForExitStatusAsync(cancellationToken).ConfigureAwait(false);
        Console.WriteLine("::endgroup::");
        return Report(title, status.ExitCode);
    }

    /// <summary>Runs one command in a log group and reports a failure.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="start">The command to run.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>Whether the command exited with 0.</returns>
    private static async Task<bool> RunStepAsync(string title, ProcessStartInfo start, CancellationToken cancellationToken)
    {
        Console.WriteLine($"::group::{title}");
        var status = await Process.RunAsync(start, cancellationToken).ConfigureAwait(false);
        Console.WriteLine("::endgroup::");
        return Report(title, status.ExitCode);
    }

    /// <summary>Reports a failed step.</summary>
    /// <param name="title">The step title.</param>
    /// <param name="exitCode">The step's exit code.</param>
    /// <returns>Whether the step succeeded.</returns>
    private static bool Report(string title, int exitCode)
    {
        if (exitCode != 0)
        {
            Console.WriteLine($"::error::{title} failed with exit code {exitCode}.");
        }

        return exitCode == 0;
    }
}
