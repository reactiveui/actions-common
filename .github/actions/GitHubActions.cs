// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

// Portions copyright (c) Glenn Watson and Contributors, licensed under MIT.

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ActionsCommon;

/// <summary>
/// Emits standard GitHub Actions workflow commands, ANSI-coloured status lines, collapsible log groups,
/// and UTF-8 environment file updates (<c>GITHUB_OUTPUT</c>, <c>GITHUB_ENV</c>, <c>GITHUB_PATH</c> and <c>GITHUB_STEP_SUMMARY</c>).
/// </summary>
internal static partial class GitHubActions
{
    /// <summary>Marks a passed row in a job summary.</summary>
    internal const string PassedIcon = "✅";

    /// <summary>Marks a failed row in a job summary.</summary>
    internal const string FailedIcon = "❌";

    /// <summary>Marks a row that needs attention in a job summary.</summary>
    internal const string CautionIcon = "⚠️";

    /// <summary>Marks a skipped row in a job summary.</summary>
    internal const string SkippedIcon = "⏭️";

    /// <summary>ANSI reset sequence that closes formatting before the end of each log line.</summary>
    private const string AnsiReset = "\e[0m";

    /// <summary>ANSI bold sequence.</summary>
    private const string AnsiBold = "\e[1m";

    /// <summary>ANSI bold cyan sequence used for group titles and step arrows.</summary>
    private const string AnsiBoldCyan = "\e[1;36m";

    /// <summary>ANSI cyan sequence used for informational markers and values.</summary>
    private const string AnsiCyan = "\e[36m";

    /// <summary>ANSI green sequence used for completion markers.</summary>
    private const string AnsiGreen = "\e[32m";

    /// <summary>ANSI dim gray sequence used for detail labels.</summary>
    private const string AnsiDim = "\e[90m";

    /// <summary>ANSI red sequence used for failure markers.</summary>
    private const string AnsiRed = "\e[31m";

    /// <summary>ANSI yellow sequence used for caution markers.</summary>
    private const string AnsiYellow = "\e[33m";

    /// <summary>GitHub rejects a step summary larger than 1024 KiB, so writes stop short of it.</summary>
    private const int MaxSummaryBytes = 1000 * 1024;

    /// <summary>Seconds in a minute.</summary>
    private const int SecondsPerMinute = 60;

    /// <summary>Durations below this many seconds show tenths of a second.</summary>
    private const int PreciseSecondsLimit = 10;

    /// <summary>The most bytes one UTF-16 character takes in UTF-8.</summary>
    private const int MaxUtf8BytesPerChar = 3;

    /// <summary>Characters that require percent-escaping in workflow command message payloads.</summary>
    private static readonly SearchValues<char> DataSpecialChars = SearchValues.Create("\e%\r\n");

    /// <summary>Characters that require percent-escaping in workflow command property values.</summary>
    private static readonly SearchValues<char> PropertySpecialChars = SearchValues.Create("\e%\r\n:,");

    /// <summary>Characters disallowed in environment variable and step output names.</summary>
    private static readonly SearchValues<char> InvalidKeyChars = SearchValues.Create("=\r\n");

    /// <summary>Gets a value indicating whether ANSI colour codes should be emitted (<c>NO_COLOR</c> unset or empty).</summary>
    internal static bool IsColorEnabled => Environment.GetEnvironmentVariable("NO_COLOR") is not { Length: > 0 };

    /// <summary>Writes a <c>::error</c> workflow command annotation to standard output.</summary>
    /// <param name="message">The error message; ANSI codes are stripped and newlines are percent-encoded.</param>
    /// <param name="title">Optional annotation title.</param>
    /// <param name="file">Optional file path, normalized relative to <c>GITHUB_WORKSPACE</c> with forward slashes.</param>
    /// <param name="line">Optional 1-based start line number.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Error(string message, string? title = null, string? file = null, int? line = null, TextWriter? writer = null) =>
        Annotate("error", message, title, new(file, line), writer);

    /// <summary>Writes a <c>::warning</c> workflow command annotation to standard output.</summary>
    /// <param name="message">The warning message; ANSI codes are stripped and newlines are percent-encoded.</param>
    /// <param name="title">Optional annotation title.</param>
    /// <param name="file">Optional file path, normalized relative to <c>GITHUB_WORKSPACE</c> with forward slashes.</param>
    /// <param name="line">Optional 1-based start line number.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Warning(string message, string? title = null, string? file = null, int? line = null, TextWriter? writer = null) =>
        Annotate("warning", message, title, new(file, line), writer);

    /// <summary>Writes a <c>::notice</c> workflow command annotation to standard output.</summary>
    /// <param name="message">The notice message; ANSI codes are stripped and newlines are percent-encoded.</param>
    /// <param name="title">Optional annotation title.</param>
    /// <param name="file">Optional file path, normalized relative to <c>GITHUB_WORKSPACE</c> with forward slashes.</param>
    /// <param name="line">Optional 1-based start line number.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Notice(string message, string? title = null, string? file = null, int? line = null, TextWriter? writer = null) =>
        Annotate("notice", message, title, new(file, line), writer);

    /// <summary>Writes a workflow annotation command (<c>error</c>, <c>warning</c> or <c>notice</c>) with optional source location properties.</summary>
    /// <param name="level">The GitHub Actions command name.</param>
    /// <param name="message">The annotation message.</param>
    /// <param name="title">Optional annotation title.</param>
    /// <param name="location">Optional file, line and column metadata.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    internal static void Annotate(
        string level,
        string message,
        string? title = null,
        in AnnotationLocation location = default,
        TextWriter? writer = null)
    {
        var properties = BuildAnnotationProperties(title, in location);
        var separator = properties.Length > 0 ? " " : string.Empty;
        (writer ?? Console.Out).WriteLine($"::{level}{separator}{properties}::{EscapeData(message)}");
    }

    /// <summary>Writes a <c>::debug::</c> workflow command, shown when <c>ACTIONS_STEP_DEBUG</c> is enabled.</summary>
    /// <param name="message">The diagnostic message.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Debug(string message, TextWriter? writer = null) =>
        (writer ?? Console.Out).WriteLine($"::debug::{EscapeData(message)}");

    /// <summary>Masks each non-empty line of a sensitive value in subsequent workflow logs using <c>::add-mask::</c>.</summary>
    /// <param name="value">The value to mask.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    internal static void AddMask(string value, TextWriter? writer = null)
    {
        var target = writer ?? Console.Out;
        foreach (var line in value.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length > 0)
            {
                target.WriteLine($"::add-mask::{EscapeData(trimmed)}");
            }
        }
    }

    /// <summary>Starts a collapsible <c>::group::</c> section in the workflow log.</summary>
    /// <param name="title">The group header text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    internal static void StartGroup(string title, TextWriter? writer = null, bool? useColor = null)
    {
        var clean = EscapeData(title);
        var formatted = (useColor ?? IsColorEnabled) ? $"{AnsiBoldCyan}{clean}{AnsiReset}" : clean;
        (writer ?? Console.Out).WriteLine($"::group::{formatted}");
    }

    /// <summary>Closes the active collapsible <c>::endgroup::</c> section in the workflow log.</summary>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EndGroup(TextWriter? writer = null)
    {
        // A child process can leave stdout mid-line. The runner recognises commands only at the start of a line.
        var target = writer ?? Console.Out;
        target.WriteLine($"{target.NewLine}::endgroup::");
    }

    /// <summary>Opens a collapsible log group that automatically emits <c>::endgroup::</c> when disposed.</summary>
    /// <param name="title">The group header text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    /// <returns>A scope that closes the group on disposal.</returns>
    internal static GroupScope Group(string title, TextWriter? writer = null, bool? useColor = null)
    {
        StartGroup(title, writer, useColor);
        return new(writer);
    }

    /// <summary>Writes a bold cyan action step banner describing what the action is currently doing.</summary>
    /// <param name="message">The step description.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Step(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiBoldCyan}▸{AnsiReset} {AnsiBold}", AnsiReset, "▸ ");

    /// <summary>Writes a cyan informational status line.</summary>
    /// <param name="message">The status text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Info(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiCyan}ℹ{AnsiReset} ", string.Empty, "ℹ ");

    /// <summary>Writes a green completion status line.</summary>
    /// <param name="message">The completion text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Success(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiGreen}✔{AnsiReset} ", string.Empty, "✔ ");

    /// <summary>Writes a red cross status line. It creates no annotation; use <see cref="Error"/> for that.</summary>
    /// <param name="message">The failure text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Failure(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiRed}✖{AnsiReset} ", string.Empty, "✖ ");

    /// <summary>Writes a yellow caution status line. It creates no annotation; use <see cref="Warning"/> for that.</summary>
    /// <param name="message">The caution text.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Caution(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiYellow}⚠{AnsiReset} ", string.Empty, "⚠ ");

    /// <summary>Writes a dim status line for work that was skipped.</summary>
    /// <param name="message">What was skipped and why.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Skipped(string message, TextWriter? writer = null, bool? useColor = null) =>
        WriteStyledLines(message, writer ?? Console.Out, useColor ?? IsColorEnabled, $"{AnsiDim}○ ", AnsiReset, "○ ");

    /// <summary>Writes a green tick line when a check passed and a red cross line when it did not.</summary>
    /// <param name="passed">Whether the check passed.</param>
    /// <param name="message">The check and its result.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    internal static void Outcome(bool passed, string message, TextWriter? writer = null, bool? useColor = null)
    {
        if (passed)
        {
            Success(message, writer, useColor);
            return;
        }

        Failure(message, writer, useColor);
    }

    /// <summary>Formats a duration for a status line or summary, such as <c>4.2s</c>, <c>37s</c> or <c>3m 05s</c>.</summary>
    /// <param name="duration">The elapsed time.</param>
    /// <returns>The short duration text.</returns>
    internal static string FormatDuration(TimeSpan duration)
    {
        var seconds = duration.TotalSeconds;
        if (seconds < PreciseSecondsLimit)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0}s");
        }

        var whole = (long)Math.Round(seconds);
        return whole < SecondsPerMinute
            ? string.Create(CultureInfo.InvariantCulture, $"{whole}s")
            : string.Create(CultureInfo.InvariantCulture, $"{whole / SecondsPerMinute}m {whole % SecondsPerMinute:00}s");
    }

    /// <summary>Writes an indented key-value detail line with a dim label and cyan value.</summary>
    /// <param name="label">The field label.</param>
    /// <param name="value">The field value.</param>
    /// <param name="writer">Destination writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="useColor">Overrides <see cref="IsColorEnabled"/> when specified.</param>
    internal static void Detail(string label, string value, TextWriter? writer = null, bool? useColor = null)
    {
        var name = StripAnsi(label).ReplaceLineEndings(" ");
        WriteStyledLines(value, writer ?? Console.Out, useColor ?? IsColorEnabled, $"  {AnsiDim}{name}:{AnsiReset} {AnsiCyan}", AnsiReset, $"  {name}: ");
    }

    /// <summary>Runs a process inside a collapsible log group and optionally emits <c>::error::</c> when it exits non-zero.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="fileName">The executable to start.</param>
    /// <param name="arguments">The command-line arguments.</param>
    /// <param name="reportFailure"><c>true</c> to emit an error annotation on non-zero exit.</param>
    /// <returns>The process exit code.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int RunGroup(string title, string fileName, string[] arguments, bool reportFailure = true) =>
        RunGroup(title, new(fileName, arguments), reportFailure);

    /// <summary>Runs a process inside a collapsible log group and optionally emits <c>::error::</c> when it exits non-zero.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="startInfo">The process configuration.</param>
    /// <param name="reportFailure"><c>true</c> to emit an error annotation on non-zero exit.</param>
    /// <returns>The process exit code.</returns>
    internal static int RunGroup(string title, ProcessStartInfo startInfo, bool reportFailure = true)
    {
        int exitCode;
        var started = Stopwatch.GetTimestamp();
        using (Group(title))
        {
            exitCode = Process.Run(startInfo).ExitCode;
        }

        ReportGroupResult(title, exitCode, Stopwatch.GetElapsedTime(started), reportFailure);
        return exitCode;
    }

    /// <summary>Runs a process inside a collapsible log group, reporting an error annotation on failure.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="fileName">The executable to start.</param>
    /// <param name="arguments">The command-line arguments.</param>
    /// <returns><c>true</c> when the process exited with 0; otherwise, <c>false</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryRunGroup(string title, string fileName, string[] arguments) =>
        RunGroup(title, fileName, arguments) == 0;

    /// <summary>Runs a process inside a collapsible log group, reporting an error annotation on failure.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="startInfo">The process configuration.</param>
    /// <returns><c>true</c> when the process exited with 0; otherwise, <c>false</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryRunGroup(string title, ProcessStartInfo startInfo) =>
        RunGroup(title, startInfo) == 0;

    /// <summary>Asynchronously runs a process inside a collapsible log group and optionally emits <c>::error::</c> when it exits non-zero.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="fileName">The executable to start.</param>
    /// <param name="arguments">The command-line arguments.</param>
    /// <param name="reportFailure"><c>true</c> to emit an error annotation on non-zero exit.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns>The process exit code.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Task<int> RunGroupAsync(
        string title,
        string fileName,
        string[] arguments,
        bool reportFailure = true,
        CancellationToken cancellationToken = default) =>
        RunGroupAsync(title, new(fileName, arguments), reportFailure, cancellationToken);

    /// <summary>Asynchronously runs a process inside a collapsible log group and optionally emits <c>::error::</c> when it exits non-zero.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="startInfo">The process configuration.</param>
    /// <param name="reportFailure"><c>true</c> to emit an error annotation on non-zero exit.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunGroupAsync(
        string title,
        ProcessStartInfo startInfo,
        bool reportFailure = true,
        CancellationToken cancellationToken = default)
    {
        int exitCode;
        var started = Stopwatch.GetTimestamp();
        using (Group(title))
        {
            exitCode = (await Process.RunAsync(startInfo, cancellationToken).ConfigureAwait(false)).ExitCode;
        }

        ReportGroupResult(title, exitCode, Stopwatch.GetElapsedTime(started), reportFailure);
        return exitCode;
    }

    /// <summary>Asynchronously runs a process inside a collapsible log group, reporting an error annotation on failure.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="fileName">The executable to start.</param>
    /// <param name="arguments">The command-line arguments.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns><c>true</c> when the process exited with 0; otherwise, <c>false</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Task<bool> TryRunGroupAsync(
        string title,
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken = default) =>
        TryRunGroupAsync(title, new(fileName, arguments), cancellationToken);

    /// <summary>Asynchronously runs a process inside a collapsible log group, reporting an error annotation on failure.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="startInfo">The process configuration.</param>
    /// <param name="cancellationToken">Cancels the process.</param>
    /// <returns><c>true</c> when the process exited with 0; otherwise, <c>false</c>.</returns>
    internal static async Task<bool> TryRunGroupAsync(
        string title,
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken = default) =>
        await RunGroupAsync(title, startInfo, cancellationToken: cancellationToken).ConfigureAwait(false) == 0;

    /// <summary>Writes a single step output to <c>GITHUB_OUTPUT</c> when running in GitHub Actions.</summary>
    /// <param name="name">The output parameter name.</param>
    /// <param name="value">The output parameter value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SetOutput(string name, string value) => SetOutputs([(name, value)]);

    /// <summary>Writes step outputs to <c>GITHUB_OUTPUT</c> using single-line or heredoc-delimited format as required.</summary>
    /// <param name="outputs">The name-value pairs to append.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SetOutputs(params ReadOnlySpan<(string Name, string Value)> outputs) =>
        AppendKeyValues("GITHUB_OUTPUT", outputs);

    /// <summary>Asynchronously writes step outputs to <c>GITHUB_OUTPUT</c>.</summary>
    /// <param name="outputs">The name-value pairs to append.</param>
    /// <param name="cancellationToken">Cancels the file write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Task SetOutputsAsync((string Name, string Value)[] outputs, CancellationToken cancellationToken = default) =>
        AppendKeyValuesAsync("GITHUB_OUTPUT", outputs, cancellationToken);

    /// <summary>Exports an environment variable to <c>GITHUB_ENV</c> for subsequent steps in the job.</summary>
    /// <param name="name">The environment variable name.</param>
    /// <param name="value">The environment variable value.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ExportVariable(string name, string value) => ExportVariables([(name, value)]);

    /// <summary>Exports environment variables to <c>GITHUB_ENV</c> for subsequent steps in the job.</summary>
    /// <param name="variables">The name-value pairs to append.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ExportVariables(params ReadOnlySpan<(string Name, string Value)> variables) =>
        AppendKeyValues("GITHUB_ENV", variables);

    /// <summary>Asynchronously exports environment variables to <c>GITHUB_ENV</c> for subsequent steps in the job.</summary>
    /// <param name="variables">The name-value pairs to append.</param>
    /// <param name="cancellationToken">Cancels the file write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Task ExportVariablesAsync((string Name, string Value)[] variables, CancellationToken cancellationToken = default) =>
        AppendKeyValuesAsync("GITHUB_ENV", variables, cancellationToken);

    /// <summary>Appends a directory to <c>GITHUB_PATH</c> for subsequent steps in the job.</summary>
    /// <param name="directory">The directory path to prepend to <c>PATH</c>.</param>
    internal static void AddPath(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (Environment.GetEnvironmentVariable("GITHUB_PATH") is { Length: > 0 } pathFile)
        {
            File.AppendAllText(pathFile, $"{directory}\n");
        }
    }

    /// <summary>Asynchronously appends a directory to <c>GITHUB_PATH</c> for subsequent steps in the job.</summary>
    /// <param name="directory">The directory path to prepend to <c>PATH</c>.</param>
    /// <param name="cancellationToken">Cancels the file write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    internal static async Task AddPathAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (Environment.GetEnvironmentVariable("GITHUB_PATH") is { Length: > 0 } pathFile)
        {
            await File.AppendAllTextAsync(pathFile, $"{directory}\n", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Asynchronously appends Markdown text to <c>GITHUB_STEP_SUMMARY</c> when set.</summary>
    /// <param name="markdown">The Markdown content to append.</param>
    /// <param name="cancellationToken">Cancels the file write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    internal static async Task AppendSummaryAsync(string markdown, CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryFile)
        {
            await File.AppendAllTextAsync(summaryFile, FitSummary(markdown, ExistingLength(summaryFile)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Appends Markdown text to <c>GITHUB_STEP_SUMMARY</c> when set.</summary>
    /// <param name="markdown">The Markdown content to append.</param>
    internal static void AppendSummary(string markdown)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryFile)
        {
            File.AppendAllText(summaryFile, FitSummary(markdown, ExistingLength(summaryFile)));
        }
    }

    /// <summary>Picks the job summary icon for a check that passed or failed.</summary>
    /// <param name="passed">Whether the check passed.</param>
    /// <returns><see cref="PassedIcon"/> or <see cref="FailedIcon"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string StatusIcon(bool passed) => passed ? PassedIcon : FailedIcon;

    /// <summary>Builds a Markdown table for a job summary. Cell text is escaped unless its column is listed as raw.</summary>
    /// <param name="headers">The column titles.</param>
    /// <param name="rows">The rows; each holds one cell per column.</param>
    /// <param name="rawColumns">Zero-based columns whose cells are already Markdown, such as links or code spans.</param>
    /// <returns>The table followed by a blank line, or empty when there are no rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string MarkdownTable(ReadOnlySpan<string> headers, List<string[]> rows, params ReadOnlySpan<int> rawColumns) =>
        MarkdownTable(headers, CollectionsMarshal.AsSpan(rows), rawColumns);

    /// <summary>Builds a Markdown table for a job summary. Cell text is escaped unless its column is listed as raw.</summary>
    /// <param name="headers">The column titles.</param>
    /// <param name="rows">The rows; each holds one cell per column.</param>
    /// <param name="rawColumns">Zero-based columns whose cells are already Markdown, such as links or code spans.</param>
    /// <returns>The table followed by a blank line, or empty when there are no rows.</returns>
    [OverloadResolutionPriority(1)]
    internal static string MarkdownTable(ReadOnlySpan<string> headers, ReadOnlySpan<string[]> rows, params ReadOnlySpan<int> rawColumns)
    {
        var body = new StringBuilder();
        foreach (var row in rows)
        {
            _ = body.Append('|');
            for (var column = 0; column < headers.Length; column++)
            {
                var cell = column < row.Length ? row[column] : string.Empty;
                _ = body.Append(' ').Append(rawColumns.Contains(column) ? cell : EscapeMarkdownCell(cell)).Append(" |");
            }

            _ = body.Append('\n');
        }

        if (body.Length == 0)
        {
            return string.Empty;
        }

        var header = new StringBuilder("|");
        var divider = new StringBuilder("|");
        foreach (var title in headers)
        {
            _ = header.Append(' ').Append(EscapeMarkdownCell(title)).Append(" |");
            _ = divider.Append(" --- |");
        }

        return $"{header}\n{divider}\n{body}\n";
    }

    /// <summary>Escapes text for one Markdown table cell: no ANSI codes, raw pipes, HTML, code spans or line breaks.</summary>
    /// <param name="value">The cell text.</param>
    /// <returns>The escaped cell.</returns>
    internal static string EscapeMarkdownCell(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : StripAnsi(value)
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal)
                .Replace("`", "\\`", StringComparison.Ordinal)
                .ReplaceLineEndings(" ")
                .Trim();

    /// <summary>Formats a single key-value entry for <c>GITHUB_OUTPUT</c> or <c>GITHUB_ENV</c>.</summary>
    /// <param name="name">The variable or output name.</param>
    /// <param name="value">The variable or output value.</param>
    /// <returns>A single-line <c>name=value</c> entry, or a heredoc-delimited block when <paramref name="value"/> contains line breaks.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or contains <c>=</c>, <c>\r</c> or <c>\n</c>.</exception>
    internal static string FormatEnvironmentEntry(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.AsSpan().ContainsAny(InvalidKeyChars))
        {
            throw new ArgumentException($"Environment key '{name}' must not contain '=' or line breaks.", nameof(name));
        }

        if (!value.AsSpan().ContainsAny('\r', '\n'))
        {
            return $"{name}={value}\n";
        }

        string delimiter;
        do
        {
            delimiter = $"ghadelimiter_{Guid.NewGuid():N}";
        }
        while (value.Contains(delimiter, StringComparison.Ordinal));

        return $"{name}<<{delimiter}\n{value}\n{delimiter}\n";
    }

    /// <summary>Normalizes an annotation file path relative to the workspace root with forward slashes.</summary>
    /// <param name="file">The raw file path.</param>
    /// <param name="workspace">Optional workspace path; defaults to <c>GITHUB_WORKSPACE</c>.</param>
    /// <returns>The normalized path suitable for a workflow command <c>file=</c> property.</returns>
    internal static string NormalizeFilePath(string file, string? workspace = null)
    {
        workspace ??= Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (workspace is { Length: > 0 } && Path.IsPathFullyQualified(file))
        {
            var fullWorkspace = Path.GetFullPath(workspace);
            var relative = Path.GetRelativePath(fullWorkspace, Path.GetFullPath(file));
            if (relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                file = relative;
            }
        }

        return file.Replace('\\', '/');
    }

    /// <summary>Strips ANSI escape sequences and percent-encodes <c>%</c>, <c>\r</c> and <c>\n</c> for a workflow command payload.</summary>
    /// <param name="value">The raw message text.</param>
    /// <returns>The escaped workflow command data.</returns>
    internal static string EscapeData(string? value) =>
        string.IsNullOrEmpty(value) || !value.AsSpan().ContainsAny(DataSpecialChars)
            ? value ?? string.Empty
            : StripAnsi(value)
                .Replace("%", "%25", StringComparison.Ordinal)
                .Replace("\r", "%0D", StringComparison.Ordinal)
                .Replace("\n", "%0A", StringComparison.Ordinal);

    /// <summary>Strips ANSI escape sequences and percent-encodes <c>%</c>, <c>\r</c>, <c>\n</c>, <c>:</c> and <c>,</c> for a command property.</summary>
    /// <param name="value">The raw property value.</param>
    /// <returns>The escaped workflow command property value.</returns>
    internal static string EscapeProperty(string? value) =>
        string.IsNullOrEmpty(value) || !value.AsSpan().ContainsAny(PropertySpecialChars)
            ? value ?? string.Empty
            : EscapeData(value)
                .Replace(":", "%3A", StringComparison.Ordinal)
                .Replace(",", "%2C", StringComparison.Ordinal);

    /// <summary>Removes ANSI CSI and two-character escape sequences from a string.</summary>
    /// <param name="value">The input text.</param>
    /// <returns>The text without ANSI control sequences.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string StripAnsi(string value) =>
        value.Contains('\e', StringComparison.Ordinal) ? AnsiEscape().Replace(value, string.Empty) : value;

    /// <summary>Matches OSC hyperlinks ending in BEL or ST before shorter CSI and Fe escape sequences.</summary>
    /// <returns>The compiled regular expression.</returns>
    [GeneratedRegex(@"\e(?:\][^\a\e\r\n]*(?:\a|\e\\)?|\[[0-?]*[ -/]*[@-~]|[@-Z\\-_])", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscape();

    /// <summary>Builds the comma-separated property list for an annotation command.</summary>
    /// <param name="title">Optional annotation title.</param>
    /// <param name="location">Optional source file and range metadata.</param>
    /// <returns>The encoded property list, or empty when no properties are set.</returns>
    private static string BuildAnnotationProperties(string? title, in AnnotationLocation location)
    {
        List<string> parts = [];
        if (location.File is { Length: > 0 } file)
        {
            parts.Add($"file={EscapeProperty(NormalizeFilePath(file))}");
        }

        AddNumberProperty(parts, "line", location.Line);
        AddNumberProperty(parts, "endLine", location.EndLine);
        AddNumberProperty(parts, "col", location.Column);
        AddNumberProperty(parts, "endColumn", location.EndColumn);
        if (title is { Length: > 0 })
        {
            parts.Add($"title={EscapeProperty(title)}");
        }

        return string.Join(',', parts);
    }

    /// <summary>Writes the tick, caution or cross line that follows a process log group.</summary>
    /// <param name="title">The log group title.</param>
    /// <param name="exitCode">The process exit code.</param>
    /// <param name="elapsed">How long the process ran.</param>
    /// <param name="reportFailure"><c>true</c> to emit an error annotation on non-zero exit.</param>
    private static void ReportGroupResult(string title, int exitCode, TimeSpan elapsed, bool reportFailure)
    {
        var duration = FormatDuration(elapsed);
        if (exitCode == 0)
        {
            Success($"{title} ({duration})");
            return;
        }

        if (!reportFailure)
        {
            // The caller decides what a non-zero exit means, such as a retry or an expected result.
            Caution($"{title} exited with code {exitCode} ({duration})");
            return;
        }

        Failure($"{title} failed with exit code {exitCode} ({duration})");
        Error($"{title} failed with exit code {exitCode}.");
    }

    /// <summary>Reads the current size of the step summary file.</summary>
    /// <param name="summaryFile">The summary file path.</param>
    /// <returns>The size in bytes, or zero when the file does not exist yet.</returns>
    private static long ExistingLength(string summaryFile) =>
        new FileInfo(summaryFile) is { Exists: true } info ? info.Length : 0;

    /// <summary>Cuts Markdown that would take the step summary past GitHub's size limit.</summary>
    /// <param name="markdown">The Markdown to append.</param>
    /// <param name="existingBytes">The bytes already in the summary file.</param>
    /// <returns>The Markdown, or a shortened copy that ends with a note.</returns>
    private static string FitSummary(string markdown, long existingBytes)
    {
        const string note = "\n\nThe rest of this summary was cut to fit GitHub's size limit. See the job log.\n";
        var available = MaxSummaryBytes - existingBytes;
        if (Encoding.UTF8.GetByteCount(markdown) <= available)
        {
            return markdown;
        }

        var keep = (int)Math.Clamp((available - Encoding.UTF8.GetByteCount(note)) / MaxUtf8BytesPerChar, 0, markdown.Length);
        if (keep > 0 && char.IsHighSurrogate(markdown[keep - 1]))
        {
            keep--;
        }

        return keep == 0 ? string.Empty : $"{markdown[..keep]}{note}";
    }

    /// <summary>Adds an integer property to a workflow command property list when the value is positive.</summary>
    /// <param name="parts">The property list being built.</param>
    /// <param name="name">The property key.</param>
    /// <param name="value">The optional positive integer.</param>
    private static void AddNumberProperty(List<string> parts, string name, int? value)
    {
        if (value is > 0)
        {
            parts.Add($"{name}={value.Value.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    /// <summary>Writes each line of a message with per-line ANSI prefixes and resets so multi-line output keeps its colour in GitHub Actions.</summary>
    /// <param name="message">The message to write.</param>
    /// <param name="writer">The destination writer.</param>
    /// <param name="useColor">Whether ANSI colour is active.</param>
    /// <param name="colorPrefix">Prefix emitted before each line when colour is active.</param>
    /// <param name="colorSuffix">Suffix emitted after each line when colour is active.</param>
    /// <param name="plainPrefix">Prefix emitted before each line when colour is disabled.</param>
    private static void WriteStyledLines(
        string message,
        TextWriter writer,
        bool useColor,
        string colorPrefix,
        string colorSuffix,
        string plainPrefix)
    {
        foreach (var line in StripAnsi(message).ReplaceLineEndings("\n").Split('\n'))
        {
            writer.WriteLine(useColor ? $"{colorPrefix}{line}{colorSuffix}" : $"{plainPrefix}{line}");
        }
    }

    /// <summary>Appends formatted key-value entries to the file named by an environment variable when set.</summary>
    /// <param name="variableName">The environment variable holding the file path.</param>
    /// <param name="entries">The entries to write.</param>
    private static void AppendKeyValues(string variableName, ReadOnlySpan<(string Name, string Value)> entries)
    {
        if (entries.IsEmpty || Environment.GetEnvironmentVariable(variableName) is not { Length: > 0 } filePath)
        {
            return;
        }

        var builder = new StringBuilder();
        foreach (var (name, value) in entries)
        {
            _ = builder.Append(FormatEnvironmentEntry(name, value));
        }

        File.AppendAllText(filePath, builder.ToString());
    }

    /// <summary>Asynchronously appends formatted key-value entries to the file named by an environment variable when set.</summary>
    /// <param name="variableName">The environment variable holding the file path.</param>
    /// <param name="entries">The entries to write.</param>
    /// <param name="cancellationToken">Cancels the file write.</param>
    /// <returns>A task representing the asynchronous write.</returns>
    private static async Task AppendKeyValuesAsync(
        string variableName,
        (string Name, string Value)[] entries,
        CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable(variableName) is not { Length: > 0 } filePath)
        {
            return;
        }

        var builder = new StringBuilder();
        foreach (var (name, value) in entries)
        {
            _ = builder.Append(FormatEnvironmentEntry(name, value));
        }

        if (builder.Length > 0)
        {
            await File.AppendAllTextAsync(filePath, builder.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Source file and range metadata for a GitHub Actions workflow annotation.</summary>
    /// <param name="File">Repository-relative file path.</param>
    /// <param name="Line">1-based start line number.</param>
    /// <param name="EndLine">1-based end line number.</param>
    /// <param name="Column">1-based start column number.</param>
    /// <param name="EndColumn">1-based end column number.</param>
    internal readonly record struct AnnotationLocation(
        string? File = null,
        int? Line = null,
        int? EndLine = null,
        int? Column = null,
        int? EndColumn = null);

    /// <summary>Closes an open GitHub Actions collapsible log group on disposal.</summary>
    /// <param name="Writer">Destination writer; null writes to <see cref="Console.Out"/>.</param>
    internal readonly record struct GroupScope(TextWriter? Writer) : IDisposable
    {
        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => EndGroup(Writer);
    }
}
