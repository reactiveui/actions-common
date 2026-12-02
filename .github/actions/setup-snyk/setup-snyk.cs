#!/usr/bin/env dotnet run
// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using static System.Environment;

const string DownloadBase = "https://downloads.snyk.io/cli";

const int InstallTimeoutMinutes = 5;

var architecture = RuntimeInformation.OSArchitecture;

var assetName = architecture switch
{
    // Windows 11 on Arm can run Snyk's x64 binary through emulation.
    Architecture.X64 or Architecture.Arm64 when OperatingSystem.IsWindows() => "snyk-win.exe",
    Architecture.X64 when OperatingSystem.IsLinux() => "snyk-linux",
    Architecture.Arm64 when OperatingSystem.IsLinux() => "snyk-linux-arm64",
    Architecture.X64 when OperatingSystem.IsMacOS() => "snyk-macos",
    Architecture.Arm64 when OperatingSystem.IsMacOS() => "snyk-macos-arm64",
    _ => throw new PlatformNotSupportedException($"No Snyk executable is available for {RuntimeInformation.OSDescription} ({architecture})."),
};

var runnerTemp = GetEnvironmentVariable("RUNNER_TEMP")
    ?? throw new InvalidOperationException("RUNNER_TEMP is not set.");

var githubPath = GetEnvironmentVariable("GITHUB_PATH")
    ?? throw new InvalidOperationException("GITHUB_PATH is not set.");

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(InstallTimeoutMinutes));

var cancellationToken = timeout.Token;

using var client = new HttpClient();

await using var manifestStream = await client.GetStreamAsync(new Uri($"{DownloadBase}/stable/release.json"), cancellationToken);

using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: cancellationToken);

var release = manifest.RootElement;

var version = release.GetProperty("version").GetString()
    ?? throw new InvalidDataException("The Snyk release has no version.");

var checksum = release.GetProperty("assets").GetProperty(assetName).GetProperty("sha256").GetString()
    ?? throw new InvalidDataException($"The Snyk release has no checksum for {assetName}.");

var expectedHash = Convert.FromHexString(checksum.Split(' ')[0]);

var installDirectory = Directory.CreateDirectory(Path.Combine(runnerTemp, $"snyk-{Guid.NewGuid():N}")).FullName;

var executablePath = Path.Combine(installDirectory, OperatingSystem.IsWindows() ? "snyk.exe" : "snyk");

// Use the manifest's version rather than the moving channel URL to download the matching binary.
await using (var destination = File.Create(executablePath))
{
    await using var download = await client.GetStreamAsync(new Uri($"{DownloadBase}/v{version}/{assetName}"), cancellationToken);
    await download.CopyToAsync(destination, cancellationToken);
}

await using var executable = File.OpenRead(executablePath);

var actualHash = await SHA256.HashDataAsync(executable, cancellationToken);

if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
{
    throw new InvalidDataException($"The SHA-256 checksum did not match for Snyk {version}.");
}

if (!OperatingSystem.IsWindows())
{
    File.SetUnixFileMode(executablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

await File.AppendAllLinesAsync(githubPath, [installDirectory], cancellationToken);

Console.WriteLine($"Installed Snyk {version} ({assetName}).");
