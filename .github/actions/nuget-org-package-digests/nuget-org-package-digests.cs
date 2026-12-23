#!/usr/bin/env -S dotnet run --file
#:package NuGet.Packaging
#:package System.Security.Cryptography.Pkcs
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

// nuget.org adds its own signature to every package it accepts, so the file it serves has another SHA-256 than the
// file that was pushed. This waits for nuget.org to serve each released package, checks that its content is the content
// that was pushed, and writes the digests of the nuget.org files so they can be attested. System.Security.Cryptography.Pkcs
// is referenced directly because NuGet.Packaging asks for a version with known vulnerabilities.
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ActionsCommon;
using NuGet.Packaging;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Finds the nuget.org copy of each released package and records its SHA-256.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The seconds between two looks at nuget.org.</summary>
    private const int PollSeconds = 30;

    /// <summary>The seconds one download may take.</summary>
    private const int DownloadSeconds = 120;

    /// <summary>The package part that holds the signatures, which nuget.org rewrites.</summary>
    private const string SignatureEntry = ".signature.p7s";

    /// <summary>The summary column that holds the digest as inline code.</summary>
    private const int DigestColumn = 2;

    /// <summary>The summary cell of a value that does not apply.</summary>
    private const string NoValue = "-";

    /// <summary>The nuget.org client.</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(DownloadSeconds) };

    /// <summary>Waits for nuget.org, compares each package and writes the checksums file.</summary>
    /// <param name="args">The folder that holds the pushed packages, and the minutes nuget.org may take.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [{ } packagesFolder, { } timeoutText] || !int.TryParse(timeoutText, CultureInfo.InvariantCulture, out var timeoutMinutes))
        {
            GitHubActions.Error("Expected the packages folder and the timeout in minutes.");
            return UsageError;
        }

        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());
        var folder = Path.GetFullPath(packagesFolder, workspace);
        var packages = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.nupkg") : [];
        Array.Sort(packages, StringComparer.Ordinal);
        var temp = Directory.CreateDirectory(Path.Combine(GetEnvironmentVariable("RUNNER_TEMP") ?? Path.GetTempPath(), "nuget-org-packages")).FullName;

        GitHubActions.Step($"Waiting up to {timeoutMinutes} minute(s) for nuget.org to serve {packages.Length} package(s)...");
        List<string[]> rows = [];
        StringBuilder checksums = new();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(timeoutMinutes));
        List<string> pending = [.. packages];
        var found = await PollAsync(pending, temp, rows, checksums, timeout.Token).ConfigureAwait(false);
        foreach (var package in pending)
        {
            var name = Path.GetFileName(package);
            rows.Add([GitHubActions.SkippedIcon, name, NoValue, "nuget.org did not serve it in time"]);
            GitHubActions.Caution($"{name}: nuget.org did not serve it within {timeoutMinutes} minute(s)");
            GitHubActions.Warning($"nuget.org did not serve {name} within {timeoutMinutes} minute(s), so its nuget.org copy is not attested.", title: "nuget.org");
        }

        var checksumsPath = Path.Combine(temp, "nuget-org.sha256");
        await File.WriteAllTextAsync(checksumsPath, checksums.ToString(), CancellationToken.None).ConfigureAwait(false);
        WriteOutputs(found, checksumsPath, folder);

        rows.Sort(static (left, right) => string.CompareOrdinal(left[1], right[1]));
        await GitHubActions.AppendSummaryAsync(
            $"### nuget.org copies of the released packages: {found} of {packages.Length} found\n\n"
                + GitHubActions.MarkdownTable(["Result", "Package", "SHA-256 on nuget.org", "Note"], rows, 0, DigestColumn),
            CancellationToken.None).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Looks at nuget.org until it serves every package or the time is over.</summary>
    /// <param name="pending">The pushed packages still to find; each found package is removed.</param>
    /// <param name="temp">The folder for the downloaded copies.</param>
    /// <param name="rows">Receives a summary row for each package nuget.org serves.</param>
    /// <param name="checksums">Receives a checksum line for each copy whose content matches.</param>
    /// <param name="cancellationToken">Ends the wait when the time nuget.org may take is over.</param>
    /// <returns>The number of copies whose content matches.</returns>
    private static async Task<int> PollAsync(List<string> pending, string temp, List<string[]> rows, StringBuilder checksums, CancellationToken cancellationToken)
    {
        var found = 0;
        while (true)
        {
            for (var index = pending.Count - 1; index >= 0; index--)
            {
                if (await TryDescribeAsync(pending[index], temp, cancellationToken).ConfigureAwait(false) is not { } result)
                {
                    continue;
                }

                rows.Add(result.Row);
                if (result.Digest.Length > 0)
                {
                    found++;
                    _ = checksums.Append(result.Digest).Append("  ").Append(Path.GetFileName(pending[index])).Append('\n');
                }

                pending.RemoveAt(index);
            }

            if (pending is [] || !await WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                return found;
            }
        }
    }

    /// <summary>Writes the step outputs the attestation steps read.</summary>
    /// <param name="found">The number of nuget.org copies with a digest.</param>
    /// <param name="checksumsPath">The checksums file.</param>
    /// <param name="folder">The folder that holds the pushed packages and, with them, the release SBOM.</param>
    private static void WriteOutputs(int found, string checksumsPath, string folder)
    {
        if (GetEnvironmentVariable("GITHUB_OUTPUT") is not { Length: > 0 } output)
        {
            return;
        }

        var releaseSboms = Directory.GetFiles(folder, "release*.cdx.json");
        Array.Sort(releaseSboms, StringComparer.Ordinal);
        File.AppendAllLines(
            output,
            [
                $"count={found.ToString(CultureInfo.InvariantCulture)}",
                $"checksums={checksumsPath}",
                $"release-sbom={(releaseSboms is [var first, ..] ? first : string.Empty)}",
            ]);
    }

    /// <summary>Waits before the next look at nuget.org.</summary>
    /// <param name="cancellationToken">Ends the wait when the time nuget.org may take is over.</param>
    /// <returns>Whether there is time for another look.</returns>
    private static async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(PollSeconds), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Downloads the nuget.org copy of a package when nuget.org serves it, and compares it with the pushed package.</summary>
    /// <param name="package">The pushed package.</param>
    /// <param name="temp">The folder for the downloaded copy.</param>
    /// <param name="cancellationToken">Cancels the download when the time nuget.org may take is over.</param>
    /// <returns>The digest and summary row, with an empty digest when the content differs; null when nuget.org does not serve the package yet.</returns>
    private static async Task<(string Digest, string[] Row)?> TryDescribeAsync(string package, string temp, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(package);
        string id;
        string version;
        using (var reader = new PackageArchiveReader(package))
        {
            var identity = reader.GetIdentity();
            id = identity.Id.ToLowerInvariant();
            version = identity.Version.ToNormalizedString().ToLowerInvariant();
        }

        var copy = Path.Combine(temp, name);
        try
        {
            using var response = await Http.GetAsync(
                new Uri($"https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg"),
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not HttpStatusCode.OK)
            {
                return null;
            }

            await using var file = File.Create(copy);
            await response.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            // A failed download is tried again on the next look.
            return null;
        }

        if (await FindDifferenceAsync(package, copy).ConfigureAwait(false) is { } difference)
        {
            GitHubActions.Caution($"{name}: the nuget.org copy differs ({difference})");
            GitHubActions.Warning(
                $"nuget.org serves a {name} whose content is not the package this run built ({difference}), so it is not attested. "
                    + "An earlier run pushed this version, and a push that skips duplicates kept that earlier package.",
                title: "nuget.org");
            return (string.Empty, [GitHubActions.CautionIcon, name, NoValue, $"Content differs: {difference}"]);
        }

        await using var served = File.OpenRead(copy);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(served, CancellationToken.None).ConfigureAwait(false));
        GitHubActions.Success($"{name}: nuget.org serves the pushed content as sha256:{digest}");
        return (digest, [GitHubActions.PassedIcon, name, $"`{digest}`", "Same content as the pushed package"]);
    }

    /// <summary>Compares every part of two packages except the signature part.</summary>
    /// <param name="pushed">The package this run pushed.</param>
    /// <param name="served">The package nuget.org serves.</param>
    /// <returns>The first difference, or null when the content is the same.</returns>
    private static async Task<string?> FindDifferenceAsync(string pushed, string served)
    {
        var ours = await HashEntriesAsync(pushed).ConfigureAwait(false);
        var theirs = await HashEntriesAsync(served).ConfigureAwait(false);
        foreach (var (entry, hash) in ours)
        {
            if (!theirs.Remove(entry, out var other))
            {
                return $"{entry} is missing";
            }

            if (!CryptographicOperations.FixedTimeEquals(other, hash))
            {
                return $"{entry} has other content";
            }
        }

        return theirs.Count is 0 ? null : $"{theirs.Count} part(s) were added";
    }

    /// <summary>Hashes every part of a package except the signature part.</summary>
    /// <param name="package">The package.</param>
    /// <returns>The SHA-256 of each part by its name.</returns>
    private static async Task<SortedDictionary<string, byte[]>> HashEntriesAsync(string package)
    {
        SortedDictionary<string, byte[]> hashes = [with(StringComparer.Ordinal)];
        await using var archive = await ZipFile.OpenReadAsync(package, CancellationToken.None).ConfigureAwait(false);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName is SignatureEntry)
            {
                continue;
            }

            await using var stream = await entry.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            hashes[entry.FullName] = await SHA256.HashDataAsync(stream, CancellationToken.None).ConfigureAwait(false);
        }

        return hashes;
    }
}
