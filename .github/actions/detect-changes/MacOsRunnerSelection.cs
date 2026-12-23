// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Json;
using static System.Environment;

namespace ActionsCommon;

/// <summary>Chooses the hosted macOS runner that has the Xcode the .NET Apple workloads require.</summary>
internal static class MacOsRunnerSelection
{
    /// <summary>The folder of the runner image descriptions GitHub publishes for macOS.</summary>
    private const string ImageListUrl = "https://api.github.com/repos/actions/runner-images/contents/images/macos";

    /// <summary>The end of the file name of an Apple silicon image description. The rest of the name is the runner label.</summary>
    private const string ImageReadmeSuffix = "-arm64-Readme.md";

    /// <summary>The client for the image list and the image descriptions.</summary>
    private static readonly HttpClient Client = new();

    /// <summary>Reads comments and trailing commas, which workload manifests contain.</summary>
    private static readonly JsonDocumentOptions ManifestOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Finds the runner label for macOS jobs.</summary>
    /// <param name="cancellationToken">Cancels file reads and requests.</param>
    /// <returns>The label of a hosted image with the required Xcode.</returns>
    /// <exception cref="MacOsRunnerNotFoundException">No hosted image with the required Xcode could be found.</exception>
    internal static async Task<string> SelectAsync(CancellationToken cancellationToken)
    {
        var xcode = await RequiredXcodeVersionAsync(GetEnvironmentVariable("DOTNET_ROOT"), cancellationToken).ConfigureAwait(false)
            ?? throw new MacOsRunnerNotFoundException("The workload manifests of the installed .NET SDK name no Apple SDK pack, so the Xcode version the macOS jobs need is unknown.");
        try
        {
            var runner = await FindRunnerAsync(xcode, cancellationToken).ConfigureAwait(false)
                ?? throw new MacOsRunnerNotFoundException($"The .NET Apple workloads require Xcode {xcode}, and no hosted macOS runner image lists it.");
            GitHubActions.Success($"macOS jobs use {runner}, which has the Xcode {xcode} the .NET Apple workloads require.");
            return runner;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            throw new MacOsRunnerNotFoundException($"Could not read GitHub's hosted macOS runner images to find Xcode {xcode}: {exception.Message}", exception);
        }
    }

    /// <summary>Reads the Xcode version from the workload manifests of the installed .NET SDKs.</summary>
    /// <param name="dotnetRoot">The .NET installation folder, or null when it is unknown.</param>
    /// <param name="cancellationToken">Cancels file reads.</param>
    /// <returns>The highest Xcode version the manifests' SDK packs require, or null when there is none.</returns>
    internal static async Task<string?> RequiredXcodeVersionAsync(string? dotnetRoot, CancellationToken cancellationToken)
    {
        var manifests = dotnetRoot is { Length: > 0 } ? Path.Combine(dotnetRoot, "sdk-manifests") : null;
        if (manifests is null || !Directory.Exists(manifests))
        {
            return null;
        }

        List<string> packNames = [];
        foreach (var manifest in Directory.EnumerateFiles(manifests, "WorkloadManifest.json", SearchOption.AllDirectories))
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(manifest, cancellationToken).ConfigureAwait(false), ManifestOptions);
            if (!document.RootElement.TryGetProperty("packs", out var packs) || packs.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var pack in packs.EnumerateObject())
            {
                packNames.Add(pack.Name);
            }
        }

        return AppleWorkloads.HighestXcodeVersion(packNames);
    }

    /// <summary>Finds a hosted Apple silicon image whose description lists an Xcode version.</summary>
    /// <param name="xcode">The Xcode version, as major.minor.</param>
    /// <param name="cancellationToken">Cancels requests.</param>
    /// <returns>The runner label, or null when no image lists the version.</returns>
    private static async Task<string?> FindRunnerAsync(string xcode, CancellationToken cancellationToken)
    {
        using var list = JsonDocument.Parse(await GetAsync(ImageListUrl, cancellationToken).ConfigureAwait(false));
        var application = $"/Applications/Xcode_{xcode}.app";
        string? runner = null;
        foreach (var file in list.RootElement.EnumerateArray())
        {
            var name = file.GetProperty("name").GetString();
            if (name is null || !name.EndsWith(ImageReadmeSuffix, StringComparison.OrdinalIgnoreCase) || file.GetProperty("download_url").GetString() is not { } url)
            {
                continue;
            }

            var label = name[..^ImageReadmeSuffix.Length];
            var readme = await GetAsync(url, cancellationToken).ConfigureAwait(false);

            // The first image in name order wins, so the choice does not change between runs.
            if (readme.Contains(application, StringComparison.Ordinal) && (runner is null || string.CompareOrdinal(label, runner) < 0))
            {
                runner = label;
            }
        }

        return runner;
    }

    /// <summary>Requests text from GitHub, with the job's token when it has one.</summary>
    /// <param name="url">The address to read.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The response body.</returns>
    private static async Task<string> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new("reactiveui-actions-common", null));
        if (GetEnvironmentVariable("GH_TOKEN") is { Length: > 0 } token && url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
        {
            request.Headers.Authorization = new("Bearer", token);
        }

        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}
