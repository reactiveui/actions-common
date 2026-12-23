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
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace ActionsCommon.Tests;

/// <summary>Verifies the SBOM files the sbom-generate composite action script writes for a release of two packages.</summary>
public sealed class SbomGenerateActionTests
{
    /// <summary>The version both sample packages are packed at.</summary>
    private const string PackedVersion = "1.2.3";

    /// <summary>The folder, inside the workspace, that holds the packed packages and receives the SBOM files.</summary>
    private const string PackagesFolder = "packages";

    /// <summary>The JSON property that holds an SBOM's components.</summary>
    private const string ComponentsProperty = "components";

    /// <summary>The JSON property that holds a component's reference.</summary>
    private const string ReferenceProperty = "bom-ref";

    /// <summary>The parts a text splits into around a separator it holds once.</summary>
    private const int PartsAroundOneMatch = 2;

    /// <summary>The package URL of the sample package referenced directly.</summary>
    private const string GammaReference = "pkg:nuget/Gamma@1.0.0";

    /// <summary>The package URL of the sample package referenced only through another package.</summary>
    private const string DeltaReference = "pkg:nuget/Delta@2.0.0";

    /// <summary>The package URL of the sample package that only builds the project.</summary>
    private const string ToolReference = "pkg:nuget/Tool@3.0.0";

    /// <summary>The package URL of the sample package the other sample package references.</summary>
    private const string AlphaReference = "pkg:nuget/Alpha@1.2.3";

    /// <summary>The package URL of the sample package with dependencies.</summary>
    private const string BetaReference = "pkg:nuget/Beta@1.2.3";

    /// <summary>The relative path of the action script inside the repository.</summary>
    private static readonly string ActionScriptRelativePath = Path.Combine(".github", "actions", "sbom-generate", "sbom-generate.cs");

    /// <summary>Holds the compiled action output folder for this test class.</summary>
    private static string? _buildDirectory;

    /// <summary>Holds the workspace the action ran in.</summary>
    private static string? _workspace;

    /// <summary>Gets the folder the action wrote the SBOM files to.</summary>
    private static string Packages => Path.Combine(_workspace!, PackagesFolder);

    /// <summary>Compiles sbom-generate.cs, builds a workspace with two packed packages and runs the action on it twice.</summary>
    /// <param name="cancellationToken">Cancels the build, the file writes and the runs.</param>
    /// <returns>A task representing the asynchronous setup.</returns>
    [Before(Class)]
    public static async Task RunActionAsync(CancellationToken cancellationToken)
    {
        _buildDirectory = Directory.CreateTempSubdirectory("sbom-action-bin-").FullName;
        _workspace = Directory.CreateTempSubdirectory("sbom-ws-").FullName;
        var scriptPath = Path.Combine(FindRepositoryRoot(), ActionScriptRelativePath);
        var build = await Process.RunAsync(
            "dotnet",
            ["build", scriptPath, "-p:PublishAot=false", "-p:DeterministicSourcePaths=false", "-o", _buildDirectory, "-v", "q", "--nologo"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await Assert.That(build.ExitCode).IsEqualTo(0);

        await WriteWorkspaceAsync(_workspace, cancellationToken).ConfigureAwait(false);

        // The second run meets packages that already hold an SBOM, as a re-run of a release job does.
        await Assert.That(await RunAsync(cancellationToken).ConfigureAwait(false)).IsEqualTo(0);
        await Assert.That(await RunAsync(cancellationToken).ConfigureAwait(false)).IsEqualTo(0);
    }

    /// <summary>Deletes the compiled action and the workspace.</summary>
    [After(Class)]
    public static void CleanUp()
    {
        foreach (var directory in (ReadOnlySpan<string?>)[_buildDirectory, _workspace])
        {
            if (directory is not null && Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>Verifies that a package's SBOM lists direct, transitive and project components at their packed versions.</summary>
    /// <param name="cancellationToken">Cancels the file read.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PackageSbomListsTheResolvedGraph(CancellationToken cancellationToken)
    {
        using var sbom = await ReadAsync(Path.Combine(Packages, $"Beta.{PackedVersion}.cdx.json"), cancellationToken).ConfigureAwait(false);
        var root = sbom.RootElement;

        await Assert.That(root.GetProperty("specVersion").GetString()).IsEqualTo("1.6");
        await Assert.That(root.GetProperty("metadata").GetProperty("component").GetProperty(ReferenceProperty).GetString()).IsEqualTo(BetaReference);

        // Alpha restored as 1.0.0; the packed nuspec declares the version it shipped at.
        string[] expected = [AlphaReference, DeltaReference, GammaReference, ToolReference];
        await Assert.That(References(root)).IsEquivalentTo(expected);

        string[] direct = [AlphaReference, GammaReference, ToolReference];
        await Assert.That(DependsOn(root, BetaReference)).IsEquivalentTo(direct);
        await Assert.That(DependsOn(root, GammaReference)).IsEquivalentTo((string[])[DeltaReference]);
    }

    /// <summary>Verifies that only the package referenced with private assets is marked as excluded, and that nuspec metadata is copied.</summary>
    /// <param name="cancellationToken">Cancels the file read.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PackageSbomMarksBuildOnlyComponentsAndCopiesMetadata(CancellationToken cancellationToken)
    {
        using var sbom = await ReadAsync(Path.Combine(Packages, $"Beta.{PackedVersion}.cdx.json"), cancellationToken).ConfigureAwait(false);
        List<string> excluded = [];
        foreach (var component in sbom.RootElement.GetProperty(ComponentsProperty).EnumerateArray())
        {
            if (component.TryGetProperty("scope", out var scope) && scope.GetString() is "excluded")
            {
                excluded.Add(component.GetProperty(ReferenceProperty).GetString()!);
            }
        }

        await Assert.That(excluded).IsEquivalentTo((string[])[ToolReference]);

        var gamma = Component(sbom.RootElement, GammaReference);
        await Assert.That(gamma.GetProperty("licenses")[0].GetProperty("expression").GetString()).IsEqualTo("MIT");
        await Assert.That(gamma.GetProperty("hashes")[0].GetProperty("content").GetString()).IsEqualTo(Convert.ToHexStringLower(new byte[64]));
    }

    /// <summary>Verifies that each package holds its own SBOM once, with the json extension registered once.</summary>
    /// <param name="cancellationToken">Cancels the file reads.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task PackageHoldsItsSbomOnce(CancellationToken cancellationToken)
    {
        var attached = await File.ReadAllBytesAsync(Path.Combine(Packages, $"Beta.{PackedVersion}.cdx.json"), cancellationToken).ConfigureAwait(false);
        await using var archive = await ZipFile.OpenReadAsync(Path.Combine(Packages, $"Beta.{PackedVersion}.nupkg"), cancellationToken).ConfigureAwait(false);

        var embedded = 0;
        foreach (var entry in archive.Entries)
        {
            embedded += entry.FullName is "sbom/bom.cdx.json" ? 1 : 0;
        }

        await Assert.That(embedded).IsEqualTo(1);
        await Assert.That(await ReadEntryAsync(archive, "sbom/bom.cdx.json", cancellationToken).ConfigureAwait(false)).IsEquivalentTo(attached);

        var contentTypes = Encoding.UTF8.GetString(await ReadEntryAsync(archive, "[Content_Types].xml", cancellationToken).ConfigureAwait(false));
        await Assert.That(contentTypes.Split("Extension=\"json\"").Length).IsEqualTo(PartsAroundOneMatch);
        await Assert.That(contentTypes).Contains("Extension=\"nuspec\"");
    }

    /// <summary>Verifies that the release SBOM lists both packages once and joins their graphs.</summary>
    /// <param name="cancellationToken">Cancels the file read.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ReleaseSbomCoversEveryPackage(CancellationToken cancellationToken)
    {
        using var sbom = await ReadAsync(Path.Combine(Packages, "release.cdx.json"), cancellationToken).ConfigureAwait(false);
        var root = sbom.RootElement;
        var release = root.GetProperty("metadata").GetProperty("component");

        await Assert.That(release.GetProperty("type").GetString()).IsEqualTo("application");
        await Assert.That(release.GetProperty("version").GetString()).IsEqualTo(PackedVersion);
        await Assert.That(release.TryGetProperty("purl", out _)).IsFalse();

        // Alpha is a released package and a project Beta references; it appears once.
        string[] expected = [AlphaReference, BetaReference, DeltaReference, GammaReference, ToolReference];
        await Assert.That(References(root)).IsEquivalentTo(expected);

        var releaseReference = release.GetProperty(ReferenceProperty).GetString()!;
        await Assert.That(DependsOn(root, releaseReference)).IsEquivalentTo((string[])[AlphaReference, BetaReference]);
        await Assert.That(DependsOn(root, AlphaReference)).IsEmpty();
        await Assert.That(DependsOn(root, BetaReference)).Contains(AlphaReference);
    }

    /// <summary>Runs the compiled action on the workspace.</summary>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns>The exit code.</returns>
    private static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        string[] arguments = [Path.Combine(_buildDirectory!, "sbom-generate.dll"), "src", PackagesFolder, PackagesFolder, "true", "release"];
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = _workspace! };
        start.Environment["GITHUB_WORKSPACE"] = _workspace!;
        start.Environment["GITHUB_REPOSITORY"] = "example/sample";
        _ = start.Environment.Remove("GITHUB_STEP_SUMMARY");
        _ = start.Environment.Remove("GITHUB_SHA");
        var result = await Process.RunAsync(start, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode;
    }

    /// <summary>Parses a JSON file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The document.</returns>
    private static async Task<JsonDocument> ReadAsync(string path, CancellationToken cancellationToken) =>
        JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));

    /// <summary>Reads one entry of a package.</summary>
    /// <param name="archive">The package.</param>
    /// <param name="name">The entry's full name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The entry's bytes.</returns>
    private static async Task<byte[]> ReadEntryAsync(ZipArchive archive, string name, CancellationToken cancellationToken)
    {
        await using var stream = await archive.GetEntry(name)!.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>Lists the references of an SBOM's components.</summary>
    /// <param name="root">The SBOM.</param>
    /// <returns>The bom-ref of each component.</returns>
    private static List<string> References(JsonElement root)
    {
        List<string> references = [];
        foreach (var component in root.GetProperty(ComponentsProperty).EnumerateArray())
        {
            references.Add(component.GetProperty(ReferenceProperty).GetString()!);
        }

        return references;
    }

    /// <summary>Finds one component of an SBOM.</summary>
    /// <param name="root">The SBOM.</param>
    /// <param name="reference">The component's bom-ref.</param>
    /// <returns>The component.</returns>
    /// <exception cref="KeyNotFoundException">The SBOM has no such component.</exception>
    private static JsonElement Component(JsonElement root, string reference)
    {
        foreach (var component in root.GetProperty(ComponentsProperty).EnumerateArray())
        {
            if (component.GetProperty(ReferenceProperty).GetString() == reference)
            {
                return component;
            }
        }

        throw new KeyNotFoundException(reference);
    }

    /// <summary>Lists what one entry of an SBOM's dependency graph depends on.</summary>
    /// <param name="root">The SBOM.</param>
    /// <param name="reference">The entry's ref.</param>
    /// <returns>The references it depends on.</returns>
    /// <exception cref="KeyNotFoundException">The graph has no such entry.</exception>
    private static List<string> DependsOn(JsonElement root, string reference)
    {
        foreach (var dependency in root.GetProperty("dependencies").EnumerateArray())
        {
            if (dependency.GetProperty("ref").GetString() != reference)
            {
                continue;
            }

            List<string> targets = [];
            foreach (var item in dependency.GetProperty("dependsOn").EnumerateArray())
            {
                targets.Add(item.GetString()!);
            }

            return targets;
        }

        throw new KeyNotFoundException(reference);
    }

    /// <summary>Writes two restored projects, the package folder their restore used and their two packed packages.</summary>
    /// <param name="workspace">The workspace folder.</param>
    /// <param name="cancellationToken">Cancels the file writes.</param>
    /// <returns>A task representing the asynchronous writes.</returns>
    /// <remarks>Beta references the Alpha project, the Gamma package, which needs Delta, and the Tool package with private assets.</remarks>
    private static async Task WriteWorkspaceAsync(string workspace, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(workspace, "nuget");
        await WriteNuspecAsync(Path.Combine(folder, "gamma", "1.0.0", "gamma.nuspec"), "Gamma", "1.0.0", string.Empty, cancellationToken).ConfigureAwait(false);
        await WriteNuspecAsync(Path.Combine(folder, "delta", "2.0.0", "delta.nuspec"), "Delta", "2.0.0", string.Empty, cancellationToken).ConfigureAwait(false);
        await WriteNuspecAsync(Path.Combine(folder, "tool", "3.0.0", "tool.nuspec"), "Tool", "3.0.0", string.Empty, cancellationToken).ConfigureAwait(false);

        var packageFolder = JsonEncodedText.Encode(folder + Path.DirectorySeparatorChar).ToString();
        await WriteTextAsync(Path.Combine(workspace, "src", "Alpha", "obj", "project.assets.json"), AlphaAssets(packageFolder), cancellationToken).ConfigureAwait(false);
        await WriteTextAsync(Path.Combine(workspace, "src", "Beta", "obj", "project.assets.json"), BetaAssets(packageFolder), cancellationToken).ConfigureAwait(false);

        const string betaDependencies =
            """<dependencies><group targetFramework="net11.0"><dependency id="Alpha" version="1.2.3" /><dependency id="Gamma" version="1.0.0" /></group></dependencies>""";
        await WritePackageAsync(Path.Combine(workspace, PackagesFolder), "Alpha", string.Empty, cancellationToken).ConfigureAwait(false);
        await WritePackageAsync(Path.Combine(workspace, PackagesFolder), "Beta", betaDependencies, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds the restore output of the Alpha project, which has no dependencies.</summary>
    /// <param name="packageFolder">The package folder the restore used, escaped for JSON.</param>
    /// <returns>The project.assets.json text.</returns>
    private static string AlphaAssets(string packageFolder) =>
        $$"""
            {
              "version": 3,
              "targets": { "net11.0": {} },
              "libraries": {},
              "projectFileDependencyGroups": { "net11.0": [] },
              "packageFolders": { "{{packageFolder}}": {} },
              "project": {
                "version": "1.0.0",
                "restore": {
                  "projectName": "Alpha",
                  "projectStyle": "PackageReference",
                  "originalTargetFrameworks": [ "net11.0" ],
                  "frameworks": { "net11.0": { "targetAlias": "net11.0", "projectReferences": {} } }
                },
                "frameworks": { "net11.0": { "targetAlias": "net11.0", "dependencies": {} } }
              }
            }
            """;

    /// <summary>Builds the restore output of the Beta project.</summary>
    /// <param name="packageFolder">The package folder the restore used, escaped for JSON.</param>
    /// <returns>The project.assets.json text.</returns>
    private static string BetaAssets(string packageFolder)
    {
        var hash = Convert.ToBase64String(new byte[64]);
        return $$"""
            {
              "version": 3,
              "targets": {
                "net11.0": {
                  "Delta/2.0.0": { "type": "package" },
                  "Gamma/1.0.0": { "type": "package", "dependencies": { "Delta": "2.0.0" } },
                  "Tool/3.0.0": { "type": "package" },
                  "Alpha/1.0.0": { "type": "project", "framework": ".NETCoreApp,Version=v11.0" }
                }
              },
              "libraries": {
                "Delta/2.0.0": { "sha512": "{{hash}}", "type": "package", "path": "delta/2.0.0", "files": [] },
                "Gamma/1.0.0": { "sha512": "{{hash}}", "type": "package", "path": "gamma/1.0.0", "files": [] },
                "Tool/3.0.0": { "sha512": "{{hash}}", "type": "package", "path": "tool/3.0.0", "files": [] },
                "Alpha/1.0.0": { "type": "project", "path": "../Alpha/Alpha.csproj", "msbuildProject": "../Alpha/Alpha.csproj" }
              },
              "projectFileDependencyGroups": { "net11.0": [ "Alpha >= 1.0.0", "Gamma >= 1.0.0", "Tool >= 3.0.0" ] },
              "packageFolders": { "{{packageFolder}}": {} },
              "project": {
                "version": "1.0.0",
                "restore": {
                  "projectName": "Beta",
                  "projectStyle": "PackageReference",
                  "originalTargetFrameworks": [ "net11.0" ],
                  "frameworks": { "net11.0": { "targetAlias": "net11.0", "projectReferences": {} } }
                },
                "frameworks": {
                  "net11.0": {
                    "targetAlias": "net11.0",
                    "dependencies": {
                      "Gamma": { "target": "Package", "version": "[1.0.0, )" },
                      "Tool": { "suppressParent": "All", "target": "Package", "version": "[3.0.0, )" }
                    }
                  }
                }
              }
            }
            """;
    }

    /// <summary>Writes a packed package that holds a nuspec and the content types part.</summary>
    /// <param name="folder">The packages folder.</param>
    /// <param name="id">The package ID.</param>
    /// <param name="dependencies">The nuspec's dependencies element, or empty.</param>
    /// <param name="cancellationToken">Cancels the file writes.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static async Task WritePackageAsync(string folder, string id, string dependencies, CancellationToken cancellationToken)
    {
        const string contentTypes =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="nuspec" ContentType="application/octet" />
            </Types>
            """;
        _ = Directory.CreateDirectory(folder);
        await using var archive = await ZipFile.OpenAsync(Path.Combine(folder, $"{id}.{PackedVersion}.nupkg"), ZipArchiveMode.Create, cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, $"{id}.nuspec", Nuspec(id, PackedVersion, dependencies), cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, "[Content_Types].xml", contentTypes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes one text entry into a package.</summary>
    /// <param name="archive">The package.</param>
    /// <param name="name">The entry's full name.</param>
    /// <param name="text">The entry's text.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static async Task WriteEntryAsync(ZipArchive archive, string name, string text, CancellationToken cancellationToken)
    {
        await using var stream = await archive.CreateEntry(name).OpenAsync(cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a nuspec file into a package folder.</summary>
    /// <param name="path">The nuspec path.</param>
    /// <param name="id">The package ID.</param>
    /// <param name="version">The package version.</param>
    /// <param name="dependencies">The dependencies element, or empty.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static Task WriteNuspecAsync(string path, string id, string version, string dependencies, CancellationToken cancellationToken) =>
        WriteTextAsync(path, Nuspec(id, version, dependencies), cancellationToken);

    /// <summary>Builds a nuspec with an MIT licence expression.</summary>
    /// <param name="id">The package ID.</param>
    /// <param name="version">The package version.</param>
    /// <param name="dependencies">The dependencies element, or empty.</param>
    /// <returns>The nuspec XML.</returns>
    private static string Nuspec(string id, string version, string dependencies) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
          <metadata>
            <id>{id}</id>
            <version>{version}</version>
            <authors>Sample</authors>
            <description>{id} sample</description>
            <license type="expression">MIT</license>
            {dependencies}
          </metadata>
        </package>
        """;

    /// <summary>Writes a text file, creating its folder.</summary>
    /// <param name="path">The file.</param>
    /// <param name="text">The text.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static async Task WriteTextAsync(string path, string text, CancellationToken cancellationToken)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds the repository root by walking up to the folder that holds the action script.</summary>
    /// <param name="sourceFile">The path of this file, which the compiler supplies.</param>
    /// <returns>The repository root.</returns>
    /// <exception cref="DirectoryNotFoundException">No parent folder holds the action script.</exception>
    private static string FindRepositoryRoot([CallerFilePath] string sourceFile = "")
    {
        string?[] starts = [Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"), Directory.GetCurrentDirectory(), Path.GetDirectoryName(sourceFile)];
        foreach (var start in starts)
        {
            for (var current = start is { Length: > 0 } ? new DirectoryInfo(start) : null; current is not null; current = current.Parent)
            {
                if (File.Exists(Path.Combine(current.FullName, ActionScriptRelativePath)))
                {
                    return current.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not find the actions-common repository root.");
    }
}
