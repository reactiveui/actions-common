// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace ActionsCommon;

/// <summary>Samples the memory of every process on the machine while work runs, to show how close a runner gets to its limit.</summary>
internal sealed class MemoryWatch : IDisposable
{
    /// <summary>The bytes in a gigabyte.</summary>
    private const double Gigabyte = 1024D * 1024D * 1024D;

    /// <summary>The time between samples.</summary>
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);

    /// <summary>Stops the sampling.</summary>
    private readonly CancellationTokenSource _stop;

    /// <summary>The peak of the samples taken.</summary>
    private readonly MemoryPeakTracker _tracker = new();

    /// <summary>The sampling loop.</summary>
    private readonly Task _sampling;

    /// <summary>Initializes a new instance of the <see cref="MemoryWatch"/> class and starts sampling.</summary>
    /// <param name="sample">Reads every process.</param>
    /// <param name="interval">The time between samples.</param>
    /// <param name="cancellationToken">Stops the sampling.</param>
    private MemoryWatch(Func<IReadOnlyList<MemoryPeakTracker.ProcessMemory>> sample, TimeSpan interval, CancellationToken cancellationToken)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _sampling = SampleAsync(sample, interval, _stop.Token);
    }

    /// <summary>Gets the table headings that match <see cref="Row"/>.</summary>
    internal static string[] Headers { get; } = ["Step", "Peak memory", "Machine memory", "Peak after", "Largest processes at the peak"];

    /// <summary>Gets the sentence that says what the numbers measure.</summary>
    internal static string Note =>
        $"Peak memory adds the working sets of every process on the runner, so pages that processes share count more than once. {Environment.ProcessorCount} processors.";

    /// <inheritdoc/>
    public void Dispose() => _stop.Dispose();

    /// <summary>Starts sampling every process on this machine.</summary>
    /// <param name="cancellationToken">Stops the sampling.</param>
    /// <returns>The running watch.</returns>
    internal static MemoryWatch Start(CancellationToken cancellationToken) => new(ReadProcesses, SampleInterval, cancellationToken);

    /// <summary>Starts sampling from a given source.</summary>
    /// <param name="sample">Reads every process.</param>
    /// <param name="interval">The time between samples.</param>
    /// <param name="cancellationToken">Stops the sampling.</param>
    /// <returns>The running watch.</returns>
    internal static MemoryWatch Start(Func<IReadOnlyList<MemoryPeakTracker.ProcessMemory>> sample, TimeSpan interval, CancellationToken cancellationToken) =>
        new(sample, interval, cancellationToken);

    /// <summary>Makes the summary table row of one measured step.</summary>
    /// <param name="step">The step's name.</param>
    /// <param name="peak">The measurement, or null when there is none.</param>
    /// <param name="machineBytes">The machine's memory.</param>
    /// <returns>The cells.</returns>
    internal static string[] Row(string step, MemoryPeakTracker.Peak? peak, long machineBytes) => peak is null
        ? [step, "memory not measured", FormatBytes(machineBytes), "-", "-"]
        : [step, FormatBytes(peak.Bytes), FormatBytes(machineBytes), GitHubActions.FormatDuration(peak.At), Describe(peak.Groups)];

    /// <summary>Makes the log line of one measured step.</summary>
    /// <param name="step">The step's name.</param>
    /// <param name="peak">The measurement, or null when there is none.</param>
    /// <param name="machineBytes">The machine's memory.</param>
    /// <returns>The line.</returns>
    internal static string Describe(string step, MemoryPeakTracker.Peak? peak, long machineBytes) => peak is null
        ? $"{step}: memory not measured"
        : $"{step}: peak {FormatBytes(peak.Bytes)} of {FormatBytes(machineBytes)}, {Environment.ProcessorCount} processors, "
            + $"after {GitHubActions.FormatDuration(peak.At)}: {Describe(peak.Groups)}";

    /// <summary>Stops sampling, logs the result and returns the table row.</summary>
    /// <param name="step">The step's name.</param>
    /// <returns>The row.</returns>
    internal async Task<string[]> ReportAsync(string step)
    {
        var peak = await StopAsync().ConfigureAwait(false);
        var machine = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        GitHubActions.Info(Describe(step, peak, machine));
        return Row(step, peak, machine);
    }

    /// <summary>Stops sampling.</summary>
    /// <returns>The peak, or null when sampling failed or saw nothing.</returns>
    internal async Task<MemoryPeakTracker.Peak?> StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);

        // A measurement must never fail the step it measures, so no sampling failure leaves this method.
        await _sampling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return _sampling.IsFaulted ? null : _tracker.GetPeak();
    }

    /// <summary>Formats a byte count in gigabytes.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The text.</returns>
    private static string FormatBytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / Gigabyte:0.0} GB");

    /// <summary>Lists process groups with their memory and count.</summary>
    /// <param name="groups">The groups.</param>
    /// <returns>The list.</returns>
    private static string Describe(IReadOnlyList<MemoryPeakTracker.Group> groups)
    {
        var text = new string[groups.Count];
        for (var i = 0; i < text.Length; i++)
        {
            text[i] = $"{groups[i].Name} {FormatBytes(groups[i].Bytes)} ({groups[i].Count})";
        }

        return string.Join(", ", text);
    }

    /// <summary>Reads the name and working set of every process that lets itself be read.</summary>
    /// <returns>The processes.</returns>
    private static List<MemoryPeakTracker.ProcessMemory> ReadProcesses()
    {
        List<MemoryPeakTracker.ProcessMemory> processes = [];
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    processes.Add(new(process.ProcessName, process.WorkingSet64));
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or UnauthorizedAccessException)
                {
                    // The process ended after it was listed, or it does not let this user read it.
                }
            }
        }

        return processes;
    }

    /// <summary>Samples until cancelled.</summary>
    /// <param name="sample">Reads every process.</param>
    /// <param name="interval">The time between samples.</param>
    /// <param name="cancellationToken">Stops the sampling.</param>
    /// <returns>A task that ends when sampling is cancelled.</returns>
    private async Task SampleAsync(Func<IReadOnlyList<MemoryPeakTracker.ProcessMemory>> sample, TimeSpan interval, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(interval);

        // The first sample is taken off the caller's thread, so starting the work never waits for it.
        await Task.Yield();
        do
        {
            _tracker.Add(Stopwatch.GetElapsedTime(started), sample());
        }
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }
}
