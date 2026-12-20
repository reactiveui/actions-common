#!/usr/bin/env -S dotnet run --file
#:package Refit
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ActionsCommon;
using Refit;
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
    _ => null,
};

if (assetName is null)
{
    GitHubActions.Error($"No Snyk executable is available for {RuntimeInformation.OSDescription} ({architecture}).");
    return 1;
}

var runnerTemp = GetEnvironmentVariable("RUNNER_TEMP")
    ?? throw new InvalidOperationException("RUNNER_TEMP is not set.");

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(InstallTimeoutMinutes));

var cancellationToken = timeout.Token;

GitHubActions.Step($"Resolving latest stable Snyk CLI release for {assetName}...");

var downloads = RestService.ForGenerated<IDownloadApi>(
    DownloadBase,
    new RefitSettings { HttpMessageHandlerFactory = static () => new HttpRetryHandler(new()) { InnerHandler = new HttpClientHandler() } });

await using var manifestStream = await downloads.StreamAsync(new($"{DownloadBase}/stable/release.json"), cancellationToken).ConfigureAwait(false);

using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: cancellationToken).ConfigureAwait(false);

var release = manifest.RootElement;

if (release.GetProperty("version").GetString() is not { Length: > 0 } version)
{
    GitHubActions.Error("The Snyk release manifest has no version.");
    return 1;
}

if (release.GetProperty("assets").GetProperty(assetName).GetProperty("sha256").GetString() is not { Length: > 0 } checksum)
{
    GitHubActions.Error($"The Snyk release manifest has no checksum for {assetName}.");
    return 1;
}

var expectedHash = Convert.FromHexString(checksum.Split(' ')[0]);

var installDirectory = Directory.CreateDirectory(Path.Combine(runnerTemp, $"snyk-{Guid.NewGuid():N}")).FullName;

var executablePath = Path.Combine(installDirectory, OperatingSystem.IsWindows() ? "snyk.exe" : "snyk");

GitHubActions.Info($"Downloading Snyk {version} ({assetName})...");

// Use the manifest's version rather than the moving channel URL to download the matching binary.
await using (var destination = File.Create(executablePath))
{
    await using var download = await downloads.StreamAsync(new($"{DownloadBase}/v{version}/{assetName}"), cancellationToken).ConfigureAwait(false);
    await download.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
}

await using var executable = File.OpenRead(executablePath);

var actualHash = await SHA256.HashDataAsync(executable, cancellationToken).ConfigureAwait(false);

if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
{
    GitHubActions.Error($"The SHA-256 checksum did not match for Snyk {version} ({assetName}).");
    return 1;
}

if (!OperatingSystem.IsWindows())
{
    File.SetUnixFileMode(executablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
}

await GitHubActions.AddPathAsync(installDirectory, cancellationToken).ConfigureAwait(false);

GitHubActions.Success($"Installed Snyk {version} ({assetName}).");

return 0;

/// <summary>Installs the checksum-verified Snyk CLI and adds it to the job's PATH.</summary>
internal static partial class Program
{
    /// <summary>Downloads the Snyk release manifest and CLI.</summary>
    [Headers("User-Agent: reactiveui-actions-common")]
    internal interface IDownloadApi
    {
        /// <summary>Opens a download as a stream.</summary>
        /// <param name="url">The absolute URL.</param>
        /// <param name="cancellationToken">The operation cancellation token.</param>
        /// <returns>The response body.</returns>
        [Get("")]
        Task<Stream> StreamAsync([Url] Uri url, CancellationToken cancellationToken);
    }
}
