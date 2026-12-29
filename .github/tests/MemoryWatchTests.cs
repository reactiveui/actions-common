#!/usr/bin/env -S dotnet run --file
#:property TargetFramework=net11.0
#:property PublishAot=false
#:property TUnitImplicitUsings=true
#:property TUnitAssertionsImplicitUsings=true
#:package TUnit
#:package Microsoft.Testing.Extensions.CodeCoverage
#:include ../actions/GitHubActions.cs
#:include ../actions/MemoryPeakTracker.cs
#:include ../actions/MemoryWatch.cs

// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace ActionsCommon.Tests;

/// <summary>Verifies how the build and test actions measure the memory of a runner.</summary>
public sealed class MemoryWatchTests
{
    /// <summary>The bytes in a gigabyte.</summary>
    private const long Gigabyte = 1024L * 1024L * 1024L;

    /// <summary>The name of the process that appears more than once.</summary>
    private const string Dotnet = "dotnet";

    /// <summary>The name of a second process.</summary>
    private const string Java = "java";

    /// <summary>The name of the measured step.</summary>
    private const string Step = "Build";

    /// <summary>Two gigabytes.</summary>
    private const long TwoGigabytes = 2 * Gigabyte;

    /// <summary>Three gigabytes.</summary>
    private const long ThreeGigabytes = 3 * Gigabyte;

    /// <summary>Four gigabytes.</summary>
    private const long FourGigabytes = 4 * Gigabyte;

    /// <summary>The memory of the sample machine.</summary>
    private const long Machine = 16 * Gigabyte;

    /// <summary>A sample peak of one and a half gigabytes.</summary>
    private const long OneAndAHalfGigabytes = 1536L * 1024L * 1024L;

    /// <summary>The processes of the group in the sample peak.</summary>
    private const int ProcessCount = 3;

    /// <summary>The dotnet processes in the largest sample.</summary>
    private const int DotnetCount = 2;

    /// <summary>The longest to wait for a sample.</summary>
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Verifies that the peak keeps the largest total, when it happened and the names that made it.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task TrackerKeepsTheSampleWithTheLargestTotal()
    {
        MemoryPeakTracker tracker = new();
        var at = SampleTimeout;
        tracker.Add(TimeSpan.Zero, [new(Dotnet, Gigabyte)]);
        tracker.Add(at, [new(Java, Gigabyte), new(Dotnet, Gigabyte), new(Dotnet, TwoGigabytes)]);
        tracker.Add(at + at, [new(Java, Gigabyte)]);

        var peak = tracker.GetPeak()!;

        using (Assert.Multiple())
        {
            await Assert.That(peak.Bytes).IsEqualTo(FourGigabytes);
            await Assert.That(peak.At).IsEqualTo(at);
            await Assert.That(peak.Groups).IsEquivalentTo([new MemoryPeakTracker.Group(Dotnet, ThreeGigabytes, DotnetCount), new MemoryPeakTracker.Group(Java, Gigabyte, 1)]);
        }
    }

    /// <summary>Verifies that only the largest process names are kept.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task TrackerKeepsTheFiveLargestNames()
    {
        MemoryPeakTracker tracker = new();
        tracker.Add(TimeSpan.Zero, [new("a", 1), new("b", FourGigabytes), new("c", ThreeGigabytes), new("d", TwoGigabytes), new("e", Gigabyte), new("f", Step.Length)]);

        var names = new List<string>();
        foreach (var group in tracker.GetPeak()!.Groups)
        {
            names.Add(group.Name);
        }

        await Assert.That(string.Join(' ', names)).IsEqualTo("b c d e f");
    }

    /// <summary>Verifies that there is no peak before any process was seen.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task TrackerHasNoPeakWithoutMemory()
    {
        MemoryPeakTracker tracker = new();
        tracker.Add(TimeSpan.Zero, []);

        await Assert.That(tracker.GetPeak()).IsNull();
    }

    /// <summary>Verifies the summary row and the log line of a measurement, and of a missing one.</summary>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task RowAndLineStateThePeakAgainstTheMachine()
    {
        MemoryPeakTracker.Peak peak = new(OneAndAHalfGigabytes, TimeSpan.Zero, [new(Dotnet, Gigabyte, ProcessCount)]);

        var row = MemoryWatch.Row(Step, peak, Machine);
        var missing = MemoryWatch.Row(Step, null, Machine);

        using (Assert.Multiple())
        {
            await Assert.That(row.Length).IsEqualTo(MemoryWatch.Headers.Length);
            await Assert.That(row[1]).IsEqualTo("1.5 GB");
            await Assert.That(row[2]).IsEqualTo("16.0 GB");
            await Assert.That(row[4]).IsEqualTo("dotnet 1.0 GB (3)");
            await Assert.That(MemoryWatch.Describe(Step, peak, Machine)).StartsWith("Build: peak 1.5 GB of 16.0 GB, ");
            await Assert.That(missing[1]).IsEqualTo("memory not measured");
            await Assert.That(MemoryWatch.Describe(Step, null, Gigabyte)).IsEqualTo("Build: memory not measured");
        }
    }

    /// <summary>Verifies that a watch reports the samples of its source.</summary>
    /// <param name="cancellationToken">Cancels the watch.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task WatchReportsThePeakOfItsSamples(CancellationToken cancellationToken)
    {
        TaskCompletionSource sampled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var samples = 0;
        using var watch = MemoryWatch.Start(
            () =>
            {
                samples++;
                if (samples > 1)
                {
                    _ = sampled.TrySetResult();
                }

                return [new(Dotnet, samples * Gigabyte)];
            },
            TimeSpan.FromMilliseconds(1),
            cancellationToken);
        await sampled.Task.WaitAsync(SampleTimeout, cancellationToken);

        var peak = await watch.StopAsync();

        await Assert.That(peak!.Bytes).IsGreaterThanOrEqualTo(TwoGigabytes);
    }

    /// <summary>Verifies that a failing source is reported as not measured instead of failing the caller.</summary>
    /// <param name="cancellationToken">Cancels the watch.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task WatchSwallowsAFailingSource(CancellationToken cancellationToken)
    {
        using var watch = MemoryWatch.Start(static () => throw new InvalidOperationException("no processes"), TimeSpan.FromMilliseconds(1), cancellationToken);

        await Assert.That(await watch.StopAsync()).IsNull();
    }

    /// <summary>Verifies that the real source sees this process.</summary>
    /// <param name="cancellationToken">Cancels the watch.</param>
    /// <returns>A task representing the asynchronous test.</returns>
    [Test]
    public async Task WatchMeasuresTheProcessesOfThisMachine(CancellationToken cancellationToken)
    {
        using var watch = MemoryWatch.Start(cancellationToken);
        var row = await watch.ReportAsync(Step);

        await Assert.That(row[1]).EndsWith(" GB");
    }
}
