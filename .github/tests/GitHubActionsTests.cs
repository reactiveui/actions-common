#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:include ../actions/GitHubActions.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

// Portions copyright (c) Glenn Watson and Contributors, licensed under MIT.

using TUnit.Core.Executors;
using TUnit.Core.Interfaces;

namespace ActionsCommon.Tests;

/// <summary>Verifies GitHub Actions workflow command formatting, ANSI colouring, and environment file helpers.</summary>
public sealed class GitHubActionsTests
{
    /// <summary>Sample line number for single-line annotation tests.</summary>
    private const int SampleLine = 42;

    /// <summary>Sample start line for range annotation tests.</summary>
    private const int RangeStartLine = 10;

    /// <summary>Sample end line for range annotation tests.</summary>
    private const int RangeEndLine = 12;

    /// <summary>Sample start column for range annotation tests.</summary>
    private const int RangeStartColumn = 5;

    /// <summary>Sample end column for range annotation tests.</summary>
    private const int RangeEndColumn = 20;

    /// <summary>The summary table column that holds ready-made Markdown links.</summary>
    private const int LinkColumn = 2;

    /// <summary>Sample log text written inside collapsible groups.</summary>
    private const string GroupBody = "Restoring...";

    /// <summary>Sample group header title.</summary>
    private const string GroupTitle = "Restore packages";

    /// <summary>Verifies that <see cref="GitHubActions.Error"/> emits a standard <c>::error::</c> workflow command.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task ErrorPlainMessageWritesStandardWorkflowCommand()
    {
        await using var writer = new StringWriter();
        GitHubActions.Error("Build failed.", writer: writer);

        await Assert.That(writer.ToString().TrimEnd('\r', '\n')).IsEqualTo("::error::Build failed.");
    }

    /// <summary>Verifies that annotation commands strip ANSI codes and percent-encode special characters in properties and payloads.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task WarningStripsAnsiAndEscapesDelimiters()
    {
        await using var writer = new StringWriter();
        GitHubActions.Warning(
            "\e[31m100% failure\e[0m\r\nSecond line",
            title: "Check: fast, strict",
            file: @"src\Sample\Widget.cs",
            line: SampleLine,
            writer: writer);

        await Assert.That(writer.ToString().TrimEnd('\r', '\n'))
            .IsEqualTo("::warning file=src/Sample/Widget.cs,line=42,title=Check%3A fast%2C strict::100%25 failure%0D%0ASecond line");
    }

    /// <summary>Verifies that <see cref="GitHubActions.Annotate"/> formats full file, line and column ranges.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task AnnotateFullLocationRangeWritesAllPropertiesInOrder()
    {
        await using var writer = new StringWriter();
        var location = new GitHubActions.AnnotationLocation(
            @"sub\Program.cs",
            Line: RangeStartLine,
            EndLine: RangeEndLine,
            Column: RangeStartColumn,
            EndColumn: RangeEndColumn);
        GitHubActions.Annotate("notice", "Completed check", title: "Lint", in location, writer);

        await Assert.That(writer.ToString().TrimEnd('\r', '\n'))
            .IsEqualTo("::notice file=sub/Program.cs,line=10,endLine=12,col=5,endColumn=20,title=Lint::Completed check");
    }

    /// <summary>Verifies that <see cref="GitHubActions.NormalizeFilePath"/> converts workspace-local absolute paths to relative forward-slash paths.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task NormalizeFilePathNormalizesSeparatorsInsideAndOutsideWorkspace()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "gha-workspace-test");
        var insideFile = Path.Combine(workspace, ".github", "actions", "demo", "demo.cs");
        var outsideFile = Path.Combine(Path.GetTempPath(), "outside-folder", "other.cs");

        var normalizedInside = GitHubActions.NormalizeFilePath(insideFile, workspace);
        var normalizedOutside = GitHubActions.NormalizeFilePath(outsideFile, workspace);

        using (Assert.Multiple())
        {
            await Assert.That(normalizedInside).IsEqualTo(".github/actions/demo/demo.cs");
            await Assert.That(normalizedOutside).DoesNotContain("\\");
        }
    }

    /// <summary>Verifies that <see cref="GitHubActions.AddMask"/> masks each non-empty line of a multi-line value.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task AddMaskMultilineValueEmitsCommandPerNonEmptyLine()
    {
        await using var writer = new StringWriter();
        GitHubActions.AddMask("first-token\r\n\r\nsecond%token\n", writer);

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await Assert.That(lines).IsEquivalentTo(["::add-mask::first-token", "::add-mask::second%25token"]);
    }

    /// <summary>Verifies that <see cref="GitHubActions.Group"/> wraps log lines in collapsible group commands with optional ANSI colour.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task GroupDisposedScopeEmitsGroupAndEndGroup()
    {
        await using var colored = new StringWriter();
        using (GitHubActions.Group(GroupTitle, colored, useColor: true))
        {
            await colored.WriteLineAsync(GroupBody).ConfigureAwait(false);
        }

        await using var plain = new StringWriter();
        using (GitHubActions.Group(GroupTitle, plain, useColor: false))
        {
            await plain.WriteLineAsync(GroupBody).ConfigureAwait(false);
        }

        var coloredLines = colored.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var plainLines = plain.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        using (Assert.Multiple())
        {
            await Assert.That(coloredLines).IsEquivalentTo([$"::group::\e[1;36m{GroupTitle}\e[0m", GroupBody, "::endgroup::"]);
            await Assert.That(plainLines).IsEquivalentTo([$"::group::{GroupTitle}", GroupBody, "::endgroup::"]);
        }
    }

    /// <summary>Child processes can finish without a line terminator before the group closes.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task GroupEndsOnItsOwnLineAfterPartialOutput()
    {
        await using var writer = new StringWriter();
        using (GitHubActions.Group(GroupTitle, writer, useColor: false))
        {
            await writer.WriteAsync(GroupBody).ConfigureAwait(false);
        }

        await Assert.That(writer.ToString().ReplaceLineEndings("\n")).IsEqualTo($"::group::{GroupTitle}\n{GroupBody}\n::endgroup::\n");
    }

    /// <summary>Terminal links retain their visible text in annotations and plain status lines.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task TerminalLinksPreserveOnlyVisibleText()
    {
        const string link = "\e]8;;https://example.org\a\e[32mOpen\e[0m\e]8;;\e\\";
        await using var writer = new StringWriter();
        GitHubActions.Warning(link, writer: writer);
        GitHubActions.Info(link, writer, useColor: false);
        GitHubActions.Detail("Project", $"{link}\r\nNext", writer, useColor: false);

        await Assert.That(writer.ToString().ReplaceLineEndings("\n")).IsEqualTo("::warning::Open\nℹ Open\n  Project: Open\n  Project: Next\n");
    }

    /// <summary>Verifies that coloured log helpers close ANSI sequences on each line and fall back cleanly when colour is disabled.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task StyledOutputFormatsPerLineWithReset()
    {
        const string checking = "Checking";
        const string done = "Done";
        const string versionLabel = "Version";
        const string versionValue = "1.2.3";

        await using var colored = new StringWriter();
        GitHubActions.Step("Line one\nLine two", colored, useColor: true);
        GitHubActions.Info(checking, colored, useColor: true);
        GitHubActions.Success(done, colored, useColor: true);
        GitHubActions.Detail(versionLabel, versionValue, colored, useColor: true);

        await using var plain = new StringWriter();
        GitHubActions.Step("Building", plain, useColor: false);
        GitHubActions.Info(checking, plain, useColor: false);
        GitHubActions.Success(done, plain, useColor: false);
        GitHubActions.Detail(versionLabel, versionValue, plain, useColor: false);

        var coloredLines = Array.ConvertAll(
            colored.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries),
            static line => line.TrimEnd('\r'));
        var plainLines = Array.ConvertAll(
            plain.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries),
            static line => line.TrimEnd('\r'));

        using (Assert.Multiple())
        {
            await Assert.That(coloredLines).IsEquivalentTo(
            [
                "\e[1;36m▸\e[0m \e[1mLine one\e[0m",
                "\e[1;36m▸\e[0m \e[1mLine two\e[0m",
                "\e[36mℹ\e[0m Checking",
                "\e[32m✔\e[0m Done",
                "  \e[90mVersion:\e[0m \e[36m1.2.3\e[0m",
            ]);
            await Assert.That(plainLines).IsEquivalentTo(
            [
                "▸ Building",
                "ℹ Checking",
                "✔ Done",
                "  Version: 1.2.3",
            ]);
        }
    }

    /// <summary>Verifies the cross, caution and skipped status lines with and without colour.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task OutcomeLinesUseTickCrossCautionAndSkippedMarkers()
    {
        const string built = "Built";
        const string broke = "Broke";

        await using var colored = new StringWriter();
        GitHubActions.Outcome(passed: true, built, colored, useColor: true);
        GitHubActions.Outcome(passed: false, broke, colored, useColor: true);
        GitHubActions.Caution("Slow", colored, useColor: true);
        GitHubActions.Skipped("No Dockerfile", colored, useColor: true);

        await using var plain = new StringWriter();
        GitHubActions.Outcome(passed: true, built, plain, useColor: false);
        GitHubActions.Failure("\e[31mBroke\e[0m\nAgain", plain, useColor: false);
        GitHubActions.Caution("Slow", plain, useColor: false);
        GitHubActions.Skipped("No Dockerfile", plain, useColor: false);

        using (Assert.Multiple())
        {
            await Assert.That(colored.ToString().ReplaceLineEndings("\n"))
                .IsEqualTo("\e[32m✔\e[0m Built\n\e[31m✖\e[0m Broke\n\e[33m⚠\e[0m Slow\n\e[90m○ No Dockerfile\e[0m\n");
            await Assert.That(plain.ToString().ReplaceLineEndings("\n")).IsEqualTo("✔ Built\n✖ Broke\n✖ Again\n⚠ Slow\n○ No Dockerfile\n");
        }
    }

    /// <summary>Verifies that durations read as tenths of a second, whole seconds, then minutes and seconds.</summary>
    /// <param name="seconds">The elapsed seconds.</param>
    /// <param name="expected">The formatted duration.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [Arguments(0.04, "0.0s")]
    [Arguments(4.25, "4.3s")]
    [Arguments(37.4, "37s")]
    [Arguments(59.6, "1m 00s")]
    [Arguments(185.0, "3m 05s")]
    [Arguments(3725.0, "62m 05s")]
    public async Task FormatDurationPicksTheShortestReadableUnit(double seconds, string expected) =>
        await Assert.That(GitHubActions.FormatDuration(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);

    /// <summary>Verifies that summary tables escape cell text, keep raw columns and pad short rows.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task MarkdownTableEscapesCellsAndKeepsRawColumns()
    {
        string[][] rows =
        [
            [GitHubActions.PassedIcon, "a|b <c>\r\nnext `code`", "[log](https://example.org/1)"],
            [GitHubActions.StatusIcon(passed: false), @"src\App.cs"],
        ];
        var table = GitHubActions.MarkdownTable(["Result", "Name", "Link"], rows, LinkColumn);

        using (Assert.Multiple())
        {
            await Assert.That(table).IsEqualTo(
                "| Result | Name | Link |\n| --- | --- | --- |\n"
                + "| ✅ | a\\|b &lt;c&gt; next \\`code\\` | [log](https://example.org/1) |\n"
                + "| ❌ | src\\\\App.cs |  |\n\n");
            await Assert.That(GitHubActions.MarkdownTable(["Result"], [])).IsEqualTo(string.Empty);
            await Assert.That(GitHubActions.EscapeMarkdownCell("\e[32mgreen\e[0m ")).IsEqualTo("green");
        }
    }

    /// <summary>Verifies that a summary that would pass GitHub's size limit is cut and says so.</summary>
    /// <param name="cancellationToken">Cancels file operations.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [NotInParallel("GitHubActionEnvironmentFiles")]
    [TestExecutor<GitHubEnvironmentFileExecutor>]
    public async Task AppendSummaryCutsContentPastTheSizeLimit(CancellationToken cancellationToken)
    {
        const int oversized = 1_100_000;
        const int limit = 1_024_000;
        var summaryFile = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!;

        AppendSummaryFromSynchronousCode("### Heading\n\n");
        await GitHubActions.AppendSummaryAsync(new('é', oversized), cancellationToken).ConfigureAwait(false);
        var afterCut = new FileInfo(summaryFile).Length;
        AppendSummaryFromSynchronousCode("more");

        var content = await File.ReadAllTextAsync(summaryFile, cancellationToken).ConfigureAwait(false);
        using (Assert.Multiple())
        {
            await Assert.That(content).StartsWith("### Heading\n\néé");
            await Assert.That(content).Contains("was cut to fit GitHub's size limit");
            await Assert.That(afterCut).IsLessThanOrEqualTo(limit);
            await Assert.That(new FileInfo(summaryFile).Length).IsLessThanOrEqualTo(limit);
        }
    }

    /// <summary>Verifies single-line and heredoc-delimited formatting for <c>GITHUB_OUTPUT</c> and <c>GITHUB_ENV</c> entries.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task FormatEnvironmentEntryUsesStandardSingleAndMultilineSyntax()
    {
        var single = GitHubActions.FormatEnvironmentEntry("version", "2.4.0");
        var multi = GitHubActions.FormatEnvironmentEntry("notes", "line 1\nline 2");
        var multiLines = multi.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var matchesHeredoc = multiLines is [var open, "line 1", "line 2", var close]
            && open.StartsWith("notes<<ghadelimiter_", StringComparison.Ordinal)
            && close == open["notes<<".Length..];

        using (Assert.Multiple())
        {
            await Assert.That(single).IsEqualTo("version=2.4.0\n");
            await Assert.That(matchesHeredoc).IsTrue();
            await Assert.That(static () => GitHubActions.FormatEnvironmentEntry("BAD=KEY", "x")).Throws<ArgumentException>();
        }
    }

    /// <summary>Verifies that <see cref="GitHubActions"/> writes UTF-8 entries to the GitHub Actions environment files.</summary>
    /// <param name="cancellationToken">Cancels file operations.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    [NotInParallel("GitHubActionEnvironmentFiles")]
    [TestExecutor<GitHubEnvironmentFileExecutor>]
    public async Task EnvironmentFilesWriteOutputsEnvPathAndSummary(CancellationToken cancellationToken)
    {
        await GitHubActions.SetOutputsAsync([("tag", "v1.0.0"), ("prerelease", "false")], cancellationToken).ConfigureAwait(false);
        await GitHubActions.ExportVariablesAsync([("MINVERVERSIONOVERRIDE", "1.0.0")], cancellationToken).ConfigureAwait(false);
        await GitHubActions.AddPathAsync("/tmp/tools", cancellationToken).ConfigureAwait(false);
        await GitHubActions.AppendSummaryAsync("### Summary\n\nAll good.\n", cancellationToken).ConfigureAwait(false);

        var outputContent = await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("GITHUB_OUTPUT")!, cancellationToken).ConfigureAwait(false);
        var envContent = await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("GITHUB_ENV")!, cancellationToken).ConfigureAwait(false);
        var pathContent = await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("GITHUB_PATH")!, cancellationToken).ConfigureAwait(false);
        var summaryContent = await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY")!, cancellationToken).ConfigureAwait(false);

        using (Assert.Multiple())
        {
            await Assert.That(outputContent).IsEqualTo("tag=v1.0.0\nprerelease=false\n");
            await Assert.That(envContent).IsEqualTo("MINVERVERSIONOVERRIDE=1.0.0\n");
            await Assert.That(pathContent).IsEqualTo("/tmp/tools\n");
            await Assert.That(summaryContent).IsEqualTo("### Summary\n\nAll good.\n");
        }
    }

    /// <summary>Calls the synchronous summary writer the way a script without async code does.</summary>
    /// <param name="markdown">The Markdown to append.</param>
    private static void AppendSummaryFromSynchronousCode(string markdown) => GitHubActions.AppendSummary(markdown);

    /// <summary>Scopes temporary <c>GITHUB_OUTPUT</c>, <c>GITHUB_ENV</c>, <c>GITHUB_PATH</c> and <c>GITHUB_STEP_SUMMARY</c> files around a test.</summary>
    internal sealed class GitHubEnvironmentFileExecutor : ITestExecutor
    {
        /// <summary>The environment variables managed by this executor.</summary>
        private static readonly string[] VariableNames = ["GITHUB_OUTPUT", "GITHUB_ENV", "GITHUB_PATH", "GITHUB_STEP_SUMMARY"];

        /// <inheritdoc/>
        public async ValueTask ExecuteTest(TestContext context, Func<ValueTask> action)
        {
            var directory = Directory.CreateTempSubdirectory("gha-env-files-").FullName;
            var previous = new string?[VariableNames.Length];
            for (var i = 0; i < VariableNames.Length; i++)
            {
                previous[i] = Environment.GetEnvironmentVariable(VariableNames[i]);
                Environment.SetEnvironmentVariable(VariableNames[i], Path.Combine(directory, $"{VariableNames[i]}.txt"));
            }

            try
            {
                await action().ConfigureAwait(false);
            }
            finally
            {
                for (var i = 0; i < VariableNames.Length; i++)
                {
                    Environment.SetEnvironmentVariable(VariableNames[i], previous[i]);
                }

                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
    }
}
