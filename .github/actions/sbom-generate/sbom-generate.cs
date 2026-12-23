#!/usr/bin/env -S dotnet run --file
#:package NuGet.Packaging
#:package NuGet.ProjectModel
#:package System.Security.Cryptography.Pkcs
#:include ../GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

// Writes one CycloneDX SBOM for each packed NuGet package from the resolved NuGet graph: the project.assets.json files
// of the restore plus the nuspec files in the local package folders, both read with NuGet's own libraries. It makes no
// network request. System.Security.Cryptography.Pkcs is referenced directly because NuGet.Packaging asks for a version
// with known vulnerabilities.
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using ActionsCommon;
using NuGet.LibraryModel;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Versioning;
using static System.Environment;

return await Program.RunAsync(args).ConfigureAwait(false);

/// <summary>Generates a CycloneDX software bill of materials for each NuGet package and stores it inside the package.</summary>
internal static partial class Program
{
    /// <summary>The exit code for invalid action inputs.</summary>
    private const int UsageError = 2;

    /// <summary>The exit code when a package could not be given an SBOM.</summary>
    private const int Failed = 1;

    /// <summary>The longest to wait for all packages.</summary>
    private const int TimeoutMinutes = 15;

    /// <summary>The CycloneDX version written.</summary>
    private const string SpecVersion = "1.6";

    /// <summary>Where the SBOM sits inside a package.</summary>
    private const string EmbeddedPath = "sbom/bom.cdx.json";

    /// <summary>The Open Packaging Conventions part that lists the content type of each file extension in a package.</summary>
    private const string ContentTypesPath = "[Content_Types].xml";

    /// <summary>The element that gives a file extension its content type.</summary>
    private const string DefaultElement = "Default";

    /// <summary>The attribute that names the file extension of a content type.</summary>
    private const string ExtensionAttribute = "Extension";

    /// <summary>The file extension of the embedded SBOM.</summary>
    private const string SbomExtension = "json";

    /// <summary>The restore output that holds a project's resolved package graph.</summary>
    private const string AssetsFileName = "project.assets.json";

    /// <summary>The assets file value that marks a restored NuGet package.</summary>
    private const string PackageType = "package";

    /// <summary>The assets file value that marks a referenced project.</summary>
    private const string ProjectType = "project";

    /// <summary>The CycloneDX type of every component written.</summary>
    private const string LibraryType = "library";

    /// <summary>The JSON property that holds a component's or tool's type.</summary>
    private const string TypeProperty = "type";

    /// <summary>The JSON property that holds a name.</summary>
    private const string NameProperty = "name";

    /// <summary>The JSON property that holds a version.</summary>
    private const string VersionProperty = "version";

    /// <summary>The JSON property that holds an address.</summary>
    private const string UrlProperty = "url";

    /// <summary>The JSON property that holds a component list.</summary>
    private const string ComponentsProperty = "components";

    /// <summary>The environment variable that holds the commit the run builds.</summary>
    private const string CommitVariable = "GITHUB_SHA";

    /// <summary>The scheme that starts every package URL.</summary>
    private const string PurlScheme = "pkg:";

    /// <summary>The JSON property that holds a licence list.</summary>
    private const string LicensesProperty = "licenses";

    /// <summary>Finds restore outputs in the source folder and below, hidden folders included.</summary>
    private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Writes compact JSON without escaping characters that are safe in a file.</summary>
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Reads a package's content types without fetching anything outside the package.</summary>
    private static readonly XmlReaderSettings ContentTypesReader = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    /// <summary>Writes a package's content types as UTF-8 without a byte order mark.</summary>
    private static readonly XmlWriterSettings ContentTypesWriter = new() { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) };

    /// <summary>Generates and embeds the SBOMs.</summary>
    /// <param name="args">The source folder, the packages folder, the SBOM output folder and whether to embed the SBOM in each package.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [{ } srcFolder, { } packagesFolder, { } outputFolder, { } embed, { } releaseName])
        {
            GitHubActions.Error("Expected the source folder, packages folder, SBOM output folder, embed flag and release SBOM name.");
            return UsageError;
        }

        var workspace = Path.GetFullPath(GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory());
        var packagesPath = Path.GetFullPath(packagesFolder, workspace);
        var packages = Directory.Exists(packagesPath) ? Directory.GetFiles(packagesPath, "*.nupkg") : [];
        Array.Sort(packages, StringComparer.Ordinal);
        if (packages is [])
        {
            GitHubActions.Error($"No NuGet packages found in '{packagesFolder}'.");
            return Failed;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(TimeoutMinutes));

        // The SDK's artifacts output layout keeps restore outputs in an artifacts folder beside the projects, not under them.
        var projects = IndexProjects(Path.GetFullPath(srcFolder, workspace), Path.Combine(workspace, "artifacts"));
        var output = Directory.CreateDirectory(Path.GetFullPath(outputFolder, workspace)).FullName;
        GitHubActions.Step($"Generating CycloneDX {SpecVersion} SBOMs for {packages.Length} package(s) from {projects.Count} restored project(s)...");
        List<(PackageInfo Root, Graph Graph)> described = [];
        var (rows, failures) = await ProcessAllAsync(packages, projects, described, output, embed is "true", timeout.Token).ConfigureAwait(false);
        if (failures is 0 && releaseName.Length > 0)
        {
            // One document for the whole release, because an attestation takes one SBOM for all the packages it covers.
            var releaseFile = $"{releaseName}.cdx.json";
            await File.WriteAllBytesAsync(Path.Combine(output, releaseFile), WriteReleaseBom(described), timeout.Token).ConfigureAwait(false);
            GitHubActions.Success($"{releaseFile}: the release SBOM of all {described.Count} package(s)");
        }

        var heading = failures is 0
            ? $"### {GitHubActions.PassedIcon} Generated a CycloneDX {SpecVersion} SBOM for {packages.Length} package(s)\n\n"
            : $"### {GitHubActions.FailedIcon} SBOM generation failed for {failures} of {packages.Length} package(s)\n\n";
        var where = embed is "true" ? $"Each package carries its SBOM at `{EmbeddedPath}`.\n\n" : string.Empty;
        await GitHubActions.AppendSummaryAsync(
            heading + where + GitHubActions.MarkdownTable(["Result", "Package", "Shipped components", "Build-only components", "Source of the graph"], rows, 0),
            timeout.Token).ConfigureAwait(false);
        return failures is 0 ? 0 : Failed;
    }

    /// <summary>Generates the SBOM of every package and collects the result of each.</summary>
    /// <param name="packages">The package paths.</param>
    /// <param name="projects">The restore outputs by project name.</param>
    /// <param name="described">Receives each package and its graph, for the release SBOM.</param>
    /// <param name="output">The folder the SBOM files go to.</param>
    /// <param name="embed">Whether to store each SBOM inside its package.</param>
    /// <param name="cancellationToken">Cancels file access.</param>
    /// <returns>The job summary rows and the number of packages that failed.</returns>
    private static async Task<(List<string[]> Rows, int Failures)> ProcessAllAsync(
        string[] packages,
        Dictionary<string, LockFile> projects,
        List<(PackageInfo Root, Graph Graph)> described,
        string output,
        bool embed,
        CancellationToken cancellationToken)
    {
        Dictionary<string, PackageInfo?> nuspecs = [with(StringComparer.OrdinalIgnoreCase)];
        List<string[]> rows = [];
        var failures = 0;
        foreach (var package in packages)
        {
            var name = Path.GetFileName(package);
            try
            {
                rows.Add(await ProcessAsync(package, projects, nuspecs, described, output, embed, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or PackagingException or XmlException or FormatException or UnauthorizedAccessException)
            {
                failures++;
                rows.Add([GitHubActions.FailedIcon, name, "-", "-", exception.Message]);
                GitHubActions.Failure($"{name}: {exception.Message}");
                GitHubActions.Error($"Could not generate the SBOM for {name}: {exception.Message}", title: "SBOM");
            }
        }

        return (rows, failures);
    }

    /// <summary>Generates the SBOM of one package, saves it and optionally embeds it.</summary>
    /// <param name="package">The package path.</param>
    /// <param name="projects">The restore outputs by project name.</param>
    /// <param name="nuspecs">The nuspec files already read from the package folders.</param>
    /// <param name="described">Receives the package and its graph, for the release SBOM.</param>
    /// <param name="output">The folder the SBOM files go to.</param>
    /// <param name="embed">Whether to store the SBOM inside the package.</param>
    /// <param name="cancellationToken">Cancels file access.</param>
    /// <returns>The job summary row for the package.</returns>
    private static async Task<string[]> ProcessAsync(
        string package,
        Dictionary<string, LockFile> projects,
        Dictionary<string, PackageInfo?> nuspecs,
        List<(PackageInfo Root, Graph Graph)> described,
        string output,
        bool embed,
        CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(package);
        var root = ReadPackage(package);
        Graph graph;
        string source;
        if (projects.TryGetValue(root.Id, out var assets))
        {
            graph = ReadGraph(assets, root, nuspecs);
            source = "Restored graph";
        }
        else
        {
            // Without a restore output only the dependencies the package declares are known, at their lowest allowed version.
            graph = DeclaredGraph(root);
            source = "Declared dependencies only";
            GitHubActions.Warning($"No restored project is named {root.Id}, so the SBOM of {name} lists only the dependencies the package declares.", title: "SBOM");
        }

        described.Add((root, graph));
        var sbomPath = Path.Combine(output, $"{root.Id}.{root.Version}.cdx.json");
        var sbom = WriteBom(root, graph);
        await File.WriteAllBytesAsync(sbomPath, sbom, cancellationToken).ConfigureAwait(false);
        if (embed)
        {
            await EmbedAsync(package, sbom, cancellationToken).ConfigureAwait(false);
        }

        var shipped = 0;
        foreach (var component in graph.Components.Values)
        {
            shipped += component.Shipped ? 1 : 0;
        }

        var excluded = graph.Components.Count - shipped;
        GitHubActions.Success($"{name}: {shipped} shipped and {excluded} build-only component(s)");
        return
        [
            GitHubActions.PassedIcon,
            name,
            shipped.ToString(CultureInfo.InvariantCulture),
            excluded.ToString(CultureInfo.InvariantCulture),
            source,
        ];
    }

    /// <summary>Reads every restore output and maps it to its project's name.</summary>
    /// <param name="folders">The folders that can hold restore outputs.</param>
    /// <returns>The restore outputs by project name. NuGet names a project after its package ID when it has one.</returns>
    private static Dictionary<string, LockFile> IndexProjects(params ReadOnlySpan<string> folders)
    {
        Dictionary<string, LockFile> projects = [with(StringComparer.OrdinalIgnoreCase)];
        LockFileFormat format = new();
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(folder, AssetsFileName, Recursive))
            {
                // NuGet returns an empty lock file, with no project, for a file it cannot read.
                var assets = format.Read(file);
                if (assets.PackageSpec?.RestoreMetadata?.ProjectName is { Length: > 0 } name)
                {
                    _ = projects.TryAdd(name, assets);
                }
            }
        }

        return projects;
    }

    /// <summary>Reads the nuspec of a packed package.</summary>
    /// <param name="package">The package path.</param>
    /// <returns>The package's metadata and declared dependencies.</returns>
    private static PackageInfo ReadPackage(string package)
    {
        using var reader = new PackageArchiveReader(package);
        return ToPackageInfo(reader.NuspecReader);
    }

    /// <summary>Copies the metadata the SBOM needs out of a nuspec.</summary>
    /// <param name="nuspec">The nuspec.</param>
    /// <returns>The metadata.</returns>
    private static PackageInfo ToPackageInfo(NuspecReader nuspec)
    {
        var license = nuspec.GetLicenseMetadata();
        var repository = nuspec.GetRepositoryMetadata();
        return new(nuspec.GetId(), nuspec.GetVersion().ToNormalizedString())
        {
            Authors = nuspec.GetAuthors() ?? string.Empty,
            Description = nuspec.GetDescription() ?? string.Empty,
            LicenseExpression = LicenseOfType(license, LicenseType.Expression),
            LicenseFile = LicenseOfType(license, LicenseType.File),
            LicenseUrl = nuspec.GetLicenseUrl() ?? string.Empty,
            ProjectUrl = nuspec.GetProjectUrl() ?? string.Empty,
            RepositoryUrl = repository?.Url ?? string.Empty,
            RepositoryCommit = repository?.Commit ?? string.Empty,
            Dependencies = DeclaredDependencies(nuspec),
        };
    }

    /// <summary>Reads a nuspec's licence when it is of the given kind.</summary>
    /// <param name="license">The nuspec's licence, or null when it has none.</param>
    /// <param name="type">The licence kind.</param>
    /// <returns>The expression or file name, or empty when the licence is of another kind.</returns>
    private static string LicenseOfType(LicenseMetadata? license, LicenseType type) =>
        license is not null && license.Type == type ? license.License : string.Empty;

    /// <summary>Reads the dependencies a nuspec declares across its target framework groups.</summary>
    /// <param name="nuspec">The nuspec.</param>
    /// <returns>Each dependency at the lowest version its range allows, or an empty version when the range has no lower end.</returns>
    private static List<(string Id, string Version)> DeclaredDependencies(NuspecReader nuspec)
    {
        List<(string Id, string Version)> dependencies = [];
        foreach (var group in nuspec.GetDependencyGroups())
        {
            foreach (var dependency in group.Packages)
            {
                dependencies.Add((dependency.Id, dependency.VersionRange?.MinVersion?.ToNormalizedString() ?? string.Empty));
            }
        }

        return dependencies;
    }

    /// <summary>Builds the component graph a package declares when no restore output describes it.</summary>
    /// <param name="root">The package.</param>
    /// <returns>The graph of its declared dependencies.</returns>
    private static Graph DeclaredGraph(PackageInfo root)
    {
        Graph graph = new();
        foreach (var (id, version) in root.Dependencies)
        {
            var key = $"{id}/{version}";
            Component component = new(id, version, isProject: false, sha512: string.Empty, metadata: null);
            if (!graph.Components.TryAdd(key, component))
            {
                continue;
            }

            component.MarkShipped();
            _ = graph.Direct.Add(key);
        }

        return graph;
    }

    /// <summary>Builds the resolved package graph of one project from its restore output.</summary>
    /// <param name="assets">The project's restore output.</param>
    /// <param name="root">The packed package the project produced.</param>
    /// <param name="nuspecs">The nuspec files already read from the package folders.</param>
    /// <returns>The components, their edges and which of them ship with the package.</returns>
    private static Graph ReadGraph(LockFile assets, PackageInfo root, Dictionary<string, PackageInfo?> nuspecs)
    {
        Graph graph = new();
        foreach (var library in assets.Libraries)
        {
            if (library is not { Type: PackageType or ProjectType, Version: { } libraryVersion })
            {
                continue;
            }

            var isProject = library.Type is ProjectType;
            var version = libraryVersion.ToNormalizedString();
            graph.Components[Key(library.Name, libraryVersion)] = new(
                library.Name,
                isProject ? PackedVersion(root, library.Name, version) : version,
                isProject,
                library.Sha512 is { Length: > 0 } hash ? Convert.ToHexStringLower(Convert.FromBase64String(hash)) : string.Empty,
                isProject ? null : FindNuspec(assets, library.Path, nuspecs));
        }

        var privateOnly = ReadDirectDependencies(assets.PackageSpec, out var direct);
        foreach (var target in assets.Targets)
        {
            AddTargetEdges(graph, target, direct, privateOnly);
        }

        MarkShipped(graph);
        return graph;
    }

    /// <summary>Builds the graph key of a library.</summary>
    /// <param name="name">The package ID or project name.</param>
    /// <param name="version">The resolved version.</param>
    /// <returns>The key, such as <c>Refit/8.0.0</c>.</returns>
    private static string Key(string name, NuGetVersion version) => $"{name}/{version.ToNormalizedString()}";

    /// <summary>Finds the version a referenced project was packed at.</summary>
    /// <param name="root">The packed package that references the project.</param>
    /// <param name="name">The referenced project's name.</param>
    /// <param name="restored">The version the restore saw.</param>
    /// <returns>The version the package declares for the project, or the restored version when it declares none.</returns>
    /// <remarks>A version stamped at build time is missing from the restore output, and the packed nuspec has it.</remarks>
    private static string PackedVersion(PackageInfo root, string name, string restored)
    {
        foreach (var (id, version) in root.Dependencies)
        {
            if (version.Length > 0 && id.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return version;
            }
        }

        return restored;
    }

    /// <summary>Reads the packages a project references itself.</summary>
    /// <param name="project">The project as the restore saw it.</param>
    /// <param name="direct">The names of all directly referenced packages.</param>
    /// <returns>The directly referenced packages that every target framework marks as private, such as analyzers and build tools.</returns>
    private static HashSet<string> ReadDirectDependencies(PackageSpec? project, out HashSet<string> direct)
    {
        direct = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> flowing = [with(StringComparer.OrdinalIgnoreCase)];
        if (project is null)
        {
            return [];
        }

        foreach (var framework in project.TargetFrameworks)
        {
            foreach (var dependency in framework.Dependencies)
            {
                _ = direct.Add(dependency.Name);

                // PrivateAssets="all" suppresses every asset for the parent: the package builds the project and does not reach its consumers.
                if (dependency.SuppressParent is not LibraryIncludeFlags.All)
                {
                    _ = flowing.Add(dependency.Name);
                }
            }
        }

        HashSet<string> privateOnly = [with(direct, StringComparer.OrdinalIgnoreCase)];
        privateOnly.ExceptWith(flowing);
        return privateOnly;
    }

    /// <summary>Adds the dependency edges of one target framework to the graph.</summary>
    /// <param name="graph">The graph to add to.</param>
    /// <param name="target">The target's resolved libraries.</param>
    /// <param name="direct">The names of the packages the project references itself.</param>
    /// <param name="privateOnly">The directly referenced packages that do not reach consumers.</param>
    private static void AddTargetEdges(Graph graph, LockFileTarget target, HashSet<string> direct, HashSet<string> privateOnly)
    {
        var resolved = ResolveTarget(graph, target);
        foreach (var library in target.Libraries)
        {
            if (library.Name is not { } name || !resolved.TryGetValue(name, out var key))
            {
                continue;
            }

            var component = graph.Components[key];

            // Every referenced project counts as a direct dependency; the restore output does not tell direct ones apart.
            if (component.IsProject || direct.Contains(name))
            {
                _ = graph.Direct.Add(key);
            }

            if (component.IsProject || (direct.Contains(name) && !privateOnly.Contains(name)))
            {
                _ = graph.ShippedRoots.Add(key);
            }

            AddEdges(component, library, resolved);
        }
    }

    /// <summary>Maps each library name in a target framework to the graph key of the version the target resolved.</summary>
    /// <param name="graph">The graph that holds the components.</param>
    /// <param name="target">The target's resolved libraries.</param>
    /// <returns>The graph keys by library name. A dependency names a package without its version, and each target resolves that name to one version.</returns>
    private static Dictionary<string, string> ResolveTarget(Graph graph, LockFileTarget target)
    {
        Dictionary<string, string> resolved = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var library in target.Libraries)
        {
            if (library is { Name: { } name, Version: { } version } && graph.Components.ContainsKey(Key(name, version)))
            {
                resolved[name] = Key(name, version);
            }
        }

        return resolved;
    }

    /// <summary>Adds one component's dependencies in one target framework.</summary>
    /// <param name="component">The component.</param>
    /// <param name="library">The component's entry in the target.</param>
    /// <param name="resolved">The graph key each package name resolves to in the target.</param>
    private static void AddEdges(Component component, LockFileTargetLibrary library, Dictionary<string, string> resolved)
    {
        foreach (var dependency in library.Dependencies)
        {
            if (resolved.TryGetValue(dependency.Id, out var dependencyKey))
            {
                _ = component.DependsOn.Add(dependencyKey);
            }
        }
    }

    /// <summary>Marks the components a consumer of the package receives: everything reachable from a non-private direct dependency.</summary>
    /// <param name="graph">The graph to mark.</param>
    private static void MarkShipped(Graph graph)
    {
        Stack<string> pending = new(graph.ShippedRoots);
        while (pending.TryPop(out var key))
        {
            var component = graph.Components[key];
            if (component.Shipped)
            {
                continue;
            }

            component.MarkShipped();
            foreach (var dependency in component.DependsOn)
            {
                pending.Push(dependency);
            }
        }
    }

    /// <summary>Reads a restored package's nuspec from the local package folders.</summary>
    /// <param name="assets">The restore output, which lists the package folders the restore used.</param>
    /// <param name="path">The package's path inside a folder, such as <c>refit/8.0.0</c>.</param>
    /// <param name="nuspecs">The nuspec files already read.</param>
    /// <returns>The metadata, or null when no folder holds a nuspec that NuGet can read.</returns>
    private static PackageInfo? FindNuspec(LockFile assets, string? path, Dictionary<string, PackageInfo?> nuspecs)
    {
        if (path is not { Length: > 0 })
        {
            return null;
        }

        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(nuspecs, path, out var known);
        if (known)
        {
            return cached;
        }

        var id = path.AsSpan(0, Math.Max(path.IndexOf('/', StringComparison.Ordinal), 0));
        foreach (var folder in assets.PackageFolders)
        {
            var file = Path.Combine(folder.Path, path, $"{id}.nuspec");
            if (!File.Exists(file))
            {
                continue;
            }

            cached = TryReadNuspec(file);
            break;
        }

        return cached;
    }

    /// <summary>Reads a nuspec file, leaving the component without metadata when the file is damaged.</summary>
    /// <param name="file">The nuspec path.</param>
    /// <returns>The metadata, or null when NuGet cannot read the file.</returns>
    private static PackageInfo? TryReadNuspec(string file)
    {
        try
        {
            return ToPackageInfo(new(file));
        }
        catch (Exception exception) when (exception is PackagingException or XmlException or IOException)
        {
            GitHubActions.Caution($"Could not read {file}: {exception.Message}");
            return null;
        }
    }

    /// <summary>Writes the CycloneDX document for one package.</summary>
    /// <param name="root">The package the SBOM describes.</param>
    /// <param name="graph">Its components and dependency edges.</param>
    /// <returns>The UTF-8 JSON document.</returns>
    private static byte[] WriteBom(PackageInfo root, Graph graph)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            var rootReference = Purl(root.Id, root.Version);
            writer.WriteStartObject();
            writer.WriteString("bomFormat", "CycloneDX");
            writer.WriteString("specVersion", SpecVersion);

            // A new serial number and timestamp mark every run, so an SBOM is never carried over from an earlier release.
            writer.WriteString("serialNumber", $"urn:uuid:{Guid.NewGuid():D}");
            writer.WriteNumber(VersionProperty, 1);
            WriteMetadata(writer, root, rootReference, LibraryType);

            writer.WriteStartArray(ComponentsProperty);
            foreach (var component in graph.Components.Values)
            {
                WriteComponent(writer, component.Metadata ?? new(component.Name, component.Version), component, Purl(component.Name, component.Version), LibraryType);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("dependencies");
            WriteDependency(writer, rootReference, graph.Direct, graph);
            foreach (var component in graph.Components.Values)
            {
                WriteDependency(writer, Purl(component.Name, component.Version), component.DependsOn, graph);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Writes the metadata section: when and how the SBOM was made, who supplies the package and the package itself.</summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="root">The package the SBOM describes.</param>
    /// <param name="rootReference">The package's reference in the dependency graph.</param>
    /// <param name="type">The CycloneDX type of what the SBOM describes.</param>
    private static void WriteMetadata(Utf8JsonWriter writer, PackageInfo root, string rootReference, string type)
    {
        writer.WriteStartObject("metadata");
        writer.WriteString("timestamp", TimeProvider.System.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        writer.WriteStartArray("lifecycles");
        writer.WriteStartObject();
        writer.WriteString("phase", "build");
        writer.WriteEndObject();
        writer.WriteEndArray();

        writer.WriteStartObject("tools");
        writer.WriteStartArray(ComponentsProperty);
        writer.WriteStartObject();
        writer.WriteString(TypeProperty, "application");
        writer.WriteString(NameProperty, "reactiveui/actions-common sbom-generate");
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();

        var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") ?? string.Empty;
        var server = GetEnvironmentVariable("GITHUB_SERVER_URL") is { Length: > 0 } url ? url : "https://github.com";
        if (repository.Split('/') is [{ Length: > 0 } owner, _])
        {
            writer.WriteStartObject("supplier");
            writer.WriteString(NameProperty, owner);
            writer.WriteStartArray(UrlProperty);
            writer.WriteStringValue($"{server}/{repository}");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WritePropertyName("component");
        WriteComponent(writer, root, null, rootReference, type);

        if (GetEnvironmentVariable(CommitVariable) is { Length: > 0 } commit)
        {
            writer.WriteStartArray("properties");
            writer.WriteStartObject();
            writer.WriteString(NameProperty, "reactiveui:build:commit");
            writer.WriteString("value", commit);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    /// <summary>Writes one component.</summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="info">The package metadata.</param>
    /// <param name="component">The graph entry, or null for the package the SBOM describes.</param>
    /// <param name="reference">The component's package URL, which is also its reference in the dependency graph.</param>
    /// <param name="type">The component's CycloneDX type.</param>
    private static void WriteComponent(Utf8JsonWriter writer, PackageInfo info, Component? component, string reference, string type)
    {
        writer.WriteStartObject();
        writer.WriteString(TypeProperty, type);
        writer.WriteString("bom-ref", reference);
        if (info.Authors.Length > 0)
        {
            writer.WriteStartArray("authors");
            writer.WriteStartObject();
            writer.WriteString(NameProperty, info.Authors);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        writer.WriteString(NameProperty, info.Id);
        writer.WriteString(VersionProperty, component?.Version ?? info.Version);
        if (info.Description.Length > 0)
        {
            writer.WriteString("description", info.Description);
        }

        if (component is { Shipped: false })
        {
            // CycloneDX uses "excluded" for a component that helps build or test the product and is not delivered with it.
            writer.WriteString("scope", "excluded");
        }

        if (component is { Sha512.Length: > 0 })
        {
            writer.WriteStartArray("hashes");
            writer.WriteStartObject();
            writer.WriteString("alg", "SHA-512");
            writer.WriteString("content", component.Sha512);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        WriteLicense(writer, info);

        // The release itself is no package, so it has a reference and no package URL.
        if (reference.StartsWith(PurlScheme, StringComparison.Ordinal))
        {
            writer.WriteString("purl", reference);
        }

        WriteReferences(writer, info);
        writer.WriteEndObject();
    }

    /// <summary>Writes a component's licence as an SPDX expression, or as a named licence when the package gives only a file or an address.</summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="info">The package metadata.</param>
    private static void WriteLicense(Utf8JsonWriter writer, PackageInfo info)
    {
        if (info.LicenseExpression.Length > 0)
        {
            writer.WriteStartArray(LicensesProperty);
            writer.WriteStartObject();
            writer.WriteString("expression", info.LicenseExpression);
            writer.WriteEndObject();
            writer.WriteEndArray();
            return;
        }

        var hasUrl = IsWebAddress(info.LicenseUrl);
        if (info.LicenseFile.Length is 0 && !hasUrl)
        {
            return;
        }

        writer.WriteStartArray(LicensesProperty);
        writer.WriteStartObject();
        writer.WriteStartObject("license");
        writer.WriteString(NameProperty, info.LicenseFile.Length > 0 ? $"Licence file in the package: {info.LicenseFile}" : "Licence at the address given by the package");
        if (hasUrl)
        {
            writer.WriteString(UrlProperty, info.LicenseUrl);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    /// <summary>Writes a component's source repository and website.</summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="info">The package metadata.</param>
    private static void WriteReferences(Utf8JsonWriter writer, PackageInfo info)
    {
        var hasRepository = IsWebAddress(info.RepositoryUrl);
        var hasWebsite = IsWebAddress(info.ProjectUrl);
        if (!hasRepository && !hasWebsite)
        {
            return;
        }

        writer.WriteStartArray("externalReferences");
        if (hasRepository)
        {
            writer.WriteStartObject();
            writer.WriteString(TypeProperty, "vcs");
            writer.WriteString(UrlProperty, info.RepositoryUrl);
            if (info.RepositoryCommit.Length > 0)
            {
                writer.WriteString("comment", $"commit {info.RepositoryCommit}");
            }

            writer.WriteEndObject();
        }

        if (hasWebsite)
        {
            writer.WriteStartObject();
            writer.WriteString(TypeProperty, "website");
            writer.WriteString(UrlProperty, info.ProjectUrl);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes one entry of the dependency graph.</summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="reference">The component the entry belongs to.</param>
    /// <param name="dependsOn">The components it depends on: graph keys, or package URLs when there is no graph.</param>
    /// <param name="graph">The graph that resolves the keys, or null when the entries are package URLs already.</param>
    private static void WriteDependency(Utf8JsonWriter writer, string reference, SortedSet<string> dependsOn, Graph? graph)
    {
        writer.WriteStartObject();
        writer.WriteString("ref", reference);
        writer.WriteStartArray("dependsOn");
        foreach (var key in dependsOn)
        {
            writer.WriteStringValue(graph is null ? key : Purl(graph.Components[key]));
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>Writes one CycloneDX document that describes every package of the release and the components they resolve.</summary>
    /// <param name="packages">Each packed package and its graph.</param>
    /// <returns>The UTF-8 JSON document.</returns>
    private static byte[] WriteReleaseBom(List<(PackageInfo Root, Graph Graph)> packages)
    {
        SortedSet<string> roots = [with(StringComparer.Ordinal)];
        foreach (var (root, _) in packages)
        {
            _ = roots.Add(Purl(root.Id, root.Version));
        }

        // The merged graph is keyed by package URL, which names the same component in every package's graph.
        Graph merged = new();
        foreach (var (_, graph) in packages)
        {
            Merge(merged, graph, roots);
        }

        var release = DescribeRelease(packages);
        var releaseReference = $"release:{release.Id}@{release.Version}";
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("bomFormat", "CycloneDX");
            writer.WriteString("specVersion", SpecVersion);
            writer.WriteString("serialNumber", $"urn:uuid:{Guid.NewGuid():D}");
            writer.WriteNumber(VersionProperty, 1);
            WriteMetadata(writer, release, releaseReference, "application");

            writer.WriteStartArray(ComponentsProperty);
            foreach (var (root, _) in packages)
            {
                WriteComponent(writer, root, null, Purl(root.Id, root.Version), LibraryType);
            }

            foreach (var (reference, component) in merged.Components)
            {
                WriteComponent(writer, component.Metadata ?? new(component.Name, component.Version), component, reference, LibraryType);
            }

            writer.WriteEndArray();

            writer.WriteStartArray("dependencies");
            WriteDependency(writer, releaseReference, roots, null);
            foreach (var (root, graph) in packages)
            {
                WriteDependency(writer, Purl(root.Id, root.Version), graph.Direct, graph);
            }

            foreach (var (reference, component) in merged.Components)
            {
                WriteDependency(writer, reference, component.DependsOn, null);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Adds one package's components to the release graph.</summary>
    /// <param name="merged">The release graph, keyed by package URL.</param>
    /// <param name="graph">The package's graph.</param>
    /// <param name="roots">The package URLs of the released packages, which the release SBOM lists on their own.</param>
    private static void Merge(Graph merged, Graph graph, SortedSet<string> roots)
    {
        foreach (var component in graph.Components.Values)
        {
            var reference = Purl(component);
            if (roots.Contains(reference))
            {
                continue;
            }

            if (!merged.Components.TryGetValue(reference, out var target))
            {
                target = new(component.Name, component.Version, component.IsProject, component.Sha512, component.Metadata);
                merged.Components[reference] = target;
            }

            // A component ships with the release when any package ships it.
            if (component.Shipped)
            {
                target.MarkShipped();
            }

            foreach (var key in component.DependsOn)
            {
                _ = target.DependsOn.Add(Purl(graph.Components[key]));
            }
        }
    }

    /// <summary>Names the release the release SBOM describes.</summary>
    /// <param name="packages">Each packed package and its graph.</param>
    /// <returns>The repository as the name, with the packages' shared version, or the commit when their versions differ.</returns>
    private static PackageInfo DescribeRelease(List<(PackageInfo Root, Graph Graph)> packages)
    {
        var repository = GetEnvironmentVariable("GITHUB_REPOSITORY") is { Length: > 0 } name ? name : "release";
        var version = packages is [var (first, _), ..] ? first.Version : string.Empty;
        foreach (var (root, _) in packages)
        {
            if (root.Version == version)
            {
                continue;
            }

            version = GetEnvironmentVariable(CommitVariable) ?? string.Empty;
            break;
        }

        var server = GetEnvironmentVariable("GITHUB_SERVER_URL") is { Length: > 0 } url ? url : "https://github.com";
        return new(repository, version)
        {
            Description = $"The {packages.Count} NuGet package(s) of this release and the components they resolve.",
            RepositoryUrl = repository.Contains('/', StringComparison.Ordinal) ? $"{server}/{repository}" : string.Empty,
            RepositoryCommit = GetEnvironmentVariable(CommitVariable) ?? string.Empty,
        };
    }

    /// <summary>Builds the package URL of a graph component.</summary>
    /// <param name="component">The component.</param>
    /// <returns>The package URL.</returns>
    private static string Purl(Component component) => Purl(component.Name, component.Version);

    /// <summary>Builds the package URL of a NuGet package.</summary>
    /// <param name="id">The package ID.</param>
    /// <param name="version">The package version.</param>
    /// <returns>The package URL, such as <c>pkg:nuget/Refit@8.0.0</c>.</returns>
    private static string Purl(string id, string version) =>
        version.Length is 0 ? $"pkg:nuget/{Uri.EscapeDataString(id)}" : $"pkg:nuget/{Uri.EscapeDataString(id)}@{Uri.EscapeDataString(version)}";

    /// <summary>Checks that text is an absolute http or https address.</summary>
    /// <param name="value">The text.</param>
    /// <returns>Whether it is a web address.</returns>
    private static bool IsWebAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>Stores the SBOM inside the package and registers its file extension with the package's content types.</summary>
    /// <param name="package">The package path.</param>
    /// <param name="sbom">The SBOM document.</param>
    /// <param name="cancellationToken">Cancels file access.</param>
    /// <returns>A task that completes when the package holds the SBOM.</returns>
    /// <remarks>The work happens on a copy that replaces the package at the end, so a failure leaves the package as it was.</remarks>
    private static async Task EmbedAsync(string package, byte[] sbom, CancellationToken cancellationToken)
    {
        var copy = $"{package}.sbom-tmp";
        File.Copy(package, copy, overwrite: true);
        try
        {
            await using (var archive = await ZipFile.OpenAsync(copy, ZipArchiveMode.Update, cancellationToken).ConfigureAwait(false))
            {
                // An SBOM already in the package came from an earlier run and is replaced.
                archive.GetEntry(EmbeddedPath)?.Delete();
                await RegisterSbomContentTypeAsync(archive, cancellationToken).ConfigureAwait(false);
                var entry = archive.CreateEntry(EmbeddedPath, CompressionLevel.Optimal);
                await using var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(sbom, cancellationToken).ConfigureAwait(false);
            }

            File.Move(copy, package, overwrite: true);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    /// <summary>Adds the SBOM's file extension to the package's content types when it is not there.</summary>
    /// <param name="archive">The package, open for update.</param>
    /// <param name="cancellationToken">Cancels file access.</param>
    /// <returns>A task that completes when the content types list the extension.</returns>
    /// <exception cref="InvalidDataException">The package has no content types part.</exception>
    private static async Task RegisterSbomContentTypeAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        if (archive.GetEntry(ContentTypesPath) is not { } entry)
        {
            throw new InvalidDataException($"The package has no {ContentTypesPath}.");
        }

        await using var original = new MemoryStream();
        await using (var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            await stream.CopyToAsync(original, cancellationToken).ConfigureAwait(false);
        }

        if (ListsSbomExtension(original))
        {
            return;
        }

        var updated = AddSbomExtension(original);
        entry.Delete();
        var replacement = archive.CreateEntry(ContentTypesPath, CompressionLevel.Optimal);
        await using var output = await replacement.OpenAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks whether a package's content types already cover the SBOM's file extension.</summary>
    /// <param name="contentTypes">The content types part.</param>
    /// <returns>Whether the extension is listed.</returns>
    private static bool ListsSbomExtension(MemoryStream contentTypes)
    {
        contentTypes.Position = 0;
        using var reader = XmlReader.Create(contentTypes, ContentTypesReader);
        while (reader.Read())
        {
            if (reader is { NodeType: XmlNodeType.Element, LocalName: DefaultElement }
                && SbomExtension.Equals(reader.GetAttribute(ExtensionAttribute), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Copies a package's content types with the SBOM's file extension added as the first entry.</summary>
    /// <param name="contentTypes">The content types part.</param>
    /// <returns>The new content types part.</returns>
    private static byte[] AddSbomExtension(MemoryStream contentTypes)
    {
        contentTypes.Position = 0;
        using var reader = XmlReader.Create(contentTypes, ContentTypesReader);
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, ContentTypesWriter))
        {
            _ = reader.MoveToContent();
            var typesNamespace = reader.NamespaceURI;
            var isEmpty = reader.IsEmptyElement;
            writer.WriteStartElement(reader.Prefix, reader.LocalName, typesNamespace);
            writer.WriteAttributes(reader, defattr: false);

            // NuGet gives every file extension this content type.
            writer.WriteStartElement(DefaultElement, typesNamespace);
            writer.WriteAttributeString(ExtensionAttribute, SbomExtension);
            writer.WriteAttributeString("ContentType", "application/octet");
            writer.WriteEndElement();

            _ = !isEmpty && reader.Read();
            while (!isEmpty && reader.NodeType is not (XmlNodeType.EndElement or XmlNodeType.None))
            {
                writer.WriteNode(reader, defattr: false);
            }

            writer.WriteEndElement();
        }

        return buffer.ToArray();
    }

    /// <summary>One package or project in the resolved graph.</summary>
    /// <param name="name">The package ID or project name.</param>
    /// <param name="version">The resolved version.</param>
    /// <param name="isProject">Whether the component is a referenced project.</param>
    /// <param name="sha512">The hexadecimal SHA-512 of the package file, or empty.</param>
    /// <param name="metadata">The metadata from the package's nuspec, when the package folder holds it.</param>
    private sealed class Component(string name, string version, bool isProject, string sha512, PackageInfo? metadata)
    {
        /// <summary>Gets the package ID or project name.</summary>
        public string Name { get; } = name;

        /// <summary>Gets the resolved version.</summary>
        public string Version { get; } = version;

        /// <summary>Gets a value indicating whether the component is a referenced project.</summary>
        public bool IsProject { get; } = isProject;

        /// <summary>Gets the hexadecimal SHA-512 of the package file, or empty.</summary>
        public string Sha512 { get; } = sha512;

        /// <summary>Gets the metadata from the package's nuspec, when the package folder holds it.</summary>
        public PackageInfo? Metadata { get; } = metadata;

        /// <summary>Gets the graph keys of the components this one depends on, across all target frameworks.</summary>
        public SortedSet<string> DependsOn { get; } = [with(StringComparer.Ordinal)];

        /// <summary>Gets a value indicating whether a consumer of the package receives this component.</summary>
        public bool Shipped { get; private set; }

        /// <summary>Records that a consumer of the package receives this component.</summary>
        public void MarkShipped() => Shipped = true;
    }

    /// <summary>The resolved components of one package.</summary>
    private sealed class Graph
    {
        /// <summary>Gets the components by their <c>Name/Version</c> key.</summary>
        public SortedDictionary<string, Component> Components { get; } = [with(StringComparer.OrdinalIgnoreCase)];

        /// <summary>Gets the keys of the components the project references itself.</summary>
        public SortedSet<string> Direct { get; } = [with(StringComparer.Ordinal)];

        /// <summary>Gets the keys of the direct dependencies that reach consumers.</summary>
        public HashSet<string> ShippedRoots { get; } = [with(StringComparer.Ordinal)];
    }

    /// <summary>The metadata a nuspec gives about a package.</summary>
    /// <param name="Id">The package ID.</param>
    /// <param name="Version">The package version.</param>
    private sealed record PackageInfo(string Id, string Version)
    {
        /// <summary>Gets the package authors.</summary>
        public string Authors { get; init; } = string.Empty;

        /// <summary>Gets the package description.</summary>
        public string Description { get; init; } = string.Empty;

        /// <summary>Gets the SPDX licence expression.</summary>
        public string LicenseExpression { get; init; } = string.Empty;

        /// <summary>Gets the licence file inside the package.</summary>
        public string LicenseFile { get; init; } = string.Empty;

        /// <summary>Gets the licence address.</summary>
        public string LicenseUrl { get; init; } = string.Empty;

        /// <summary>Gets the project website.</summary>
        public string ProjectUrl { get; init; } = string.Empty;

        /// <summary>Gets the source repository address.</summary>
        public string RepositoryUrl { get; init; } = string.Empty;

        /// <summary>Gets the commit the package was built from.</summary>
        public string RepositoryCommit { get; init; } = string.Empty;

        /// <summary>Gets the dependencies the package declares, at the lowest version each range allows.</summary>
        public List<(string Id, string Version)> Dependencies { get; init; } = [];
    }
}
