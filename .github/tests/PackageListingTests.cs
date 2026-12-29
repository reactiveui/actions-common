#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:include ../actions/nuget-audit/PackageListing.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Json;

namespace ActionsCommon.Tests;

/// <summary>Verifies which package listings the NuGet audit trusts.</summary>
public sealed class PackageListingTests
{
    /// <summary>The exit code of a listing that reported an error.</summary>
    private const int Failed = 1;

    /// <summary>A shared project, which is never restored.</summary>
    private const string SharedProject = "/src/Charts.Shared/Charts.Shared.shproj";

    /// <summary>A project that can be restored.</summary>
    private const string Project = "/src/Charts/Charts.csproj";

    /// <summary>The level of a problem that fails a listing.</summary>
    private const string Error = "error";

    /// <summary>The property that holds the sample array.</summary>
    private const string Entries = "entries";

    /// <summary>The property that holds the problems of a listing.</summary>
    private const string Problems = "problems";

    /// <summary>The items of the sample array.</summary>
    private const int EntryCount = 2;

    /// <summary>A listing with no problems.</summary>
    private const string Clean = """{ "version": 1, "projects": [] }""";

    /// <summary>Verifies that a listing that succeeded is read.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task SucceededListingIsRead()
    {
        using var listing = PackageListing.Read(Clean, 0, false);

        await Assert.That(listing).IsNotNull();
    }

    /// <summary>Verifies that output that is not JSON is refused, whatever the exit code.</summary>
    /// <param name="exitCode">The exit code of the listing.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(0)]
    [Arguments(Failed)]
    public async Task OutputThatIsNotJsonIsRefused(int exitCode)
    {
        using var listing = PackageListing.Read("error: no project", exitCode, true);

        await Assert.That(listing).IsNull();
    }

    /// <summary>Verifies that a listing that failed only on a shared project is read without being asked to skip projects.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task UnrestoredSharedProjectIsAccepted()
    {
        using var listing = PackageListing.Read(Listing(Unrestored(SharedProject)), Failed, false);

        await Assert.That(listing).IsNotNull();
    }

    /// <summary>Verifies that an unrestored project that holds packages is accepted only when the caller asks for it.</summary>
    /// <param name="skipUnrestored">Whether the caller skips unrestored projects.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnrestoredProjectNeedsTheCallersConsent(bool skipUnrestored)
    {
        using var listing = PackageListing.Read(Listing(Unrestored(SharedProject), Unrestored(Project)), Failed, skipUnrestored);

        await Assert.That(listing is not null).IsEqualTo(skipUnrestored);
    }

    /// <summary>Verifies that any other error refuses the listing.</summary>
    /// <param name="skipUnrestored">Whether the caller skips unrestored projects.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnotherErrorRefusesTheListing(bool skipUnrestored)
    {
        using var listing = PackageListing.Read(
            Listing(Unrestored(SharedProject), Problem(Error, "Unable to read the project.", SharedProject)),
            Failed,
            skipUnrestored);

        await Assert.That(listing).IsNull();
    }

    /// <summary>Verifies that a failed listing with no error to explain it is refused.</summary>
    /// <param name="problems">The problems of the listing.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("")]
    [Arguments("""{ "level": "warning", "text": "No assets file was found for `a.shproj`.", "project": "a.shproj" }""")]
    public async Task FailureWithoutAnErrorIsRefused(string problems)
    {
        using var listing = PackageListing.Read(Listing(problems), Failed, true);

        await Assert.That(listing).IsNull();
    }

    /// <summary>Verifies which problems are a shared project that was not restored.</summary>
    /// <param name="text">The text of the problem.</param>
    /// <param name="project">The project of the problem.</param>
    /// <param name="expected">Whether the problem is one.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments("No assets file was found for `a`.", SharedProject, true)]
    [Arguments("No assets file was found for `a`.", "/src/A/A.SHPROJ", true)]
    [Arguments("No assets file was found for `a`.", Project, false)]
    [Arguments("Unable to read the project.", SharedProject, false)]
    public async Task SharedProjectsAreRecognised(string text, string project, bool expected)
    {
        using var listing = JsonDocument.Parse(Listing(Problem(Error, text, project)));
        var problem = listing.RootElement.GetProperty(Problems)[0];

        await Assert.That(PackageListing.IsUnrestoredSharedProject(problem)).IsEqualTo(expected);
    }

    /// <summary>Verifies that a missing or mistyped property reads as nothing.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task MissingPropertiesReadAsNothing()
    {
        using var listing = JsonDocument.Parse("""{ "problems": "none", "text": 1, "entries": ["a", "b"], "name": "kept" }""");
        var root = listing.RootElement;
        var read = Count(PackageListing.ReadArray(root, Entries));
        var mistyped = Count(PackageListing.ReadArray(root, Problems));
        var nested = Count(PackageListing.ReadArray(root.GetProperty(Entries), Entries));

        await Assert.That(read).IsEqualTo(EntryCount);
        await Assert.That(mistyped).IsEqualTo(0);
        await Assert.That(nested).IsEqualTo(0);
        await Assert.That(PackageListing.ReadString(root, "name")).IsEqualTo("kept");
        await Assert.That(PackageListing.ReadString(root, "text")).IsEqualTo(string.Empty);
        await Assert.That(PackageListing.ReadString(root, "absent")).IsEqualTo(string.Empty);
        await Assert.That(PackageListing.ReadString(root.GetProperty(Entries), "name")).IsEqualTo(string.Empty);
    }

    /// <summary>Counts the items of an array.</summary>
    /// <param name="items">The items.</param>
    /// <returns>The number of items.</returns>
    private static int Count(JsonElement.ArrayEnumerator items)
    {
        var count = 0;
        foreach (var unused in items)
        {
            count++;
        }

        return count;
    }

    /// <summary>Writes a listing with the given problems.</summary>
    /// <param name="problems">The problems, each a JSON object.</param>
    /// <returns>The listing.</returns>
    private static string Listing(params string[] problems) =>
        $$"""{ "version": 1, "problems": [{{string.Join(',', problems)}}], "projects": [] }""";

    /// <summary>Writes the error of a project that was not restored.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The problem.</returns>
    private static string Unrestored(string project) =>
        Problem(Error, $"No assets file was found for `{project}`. Run restore before running this command.", project);

    /// <summary>Writes one problem.</summary>
    /// <param name="level">The level of the problem.</param>
    /// <param name="text">Its text.</param>
    /// <param name="project">Its project.</param>
    /// <returns>The problem.</returns>
    private static string Problem(string level, string text, string project) =>
        $$"""{ "level": "{{level}}", "text": "{{text}}", "project": "{{project}}" }""";
}
