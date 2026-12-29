// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace ActionsCommon;

/// <summary>Keeps the sample in which the processes used the most memory together.</summary>
internal sealed class MemoryPeakTracker
{
    /// <summary>The most process names kept for the peak.</summary>
    private const int TopGroups = 5;

    /// <summary>The working sets of the peak sample added up.</summary>
    private long _peakBytes;

    /// <summary>When the peak sample was taken, counted from the start.</summary>
    private TimeSpan _peakAt;

    /// <summary>The largest process groups of the peak sample.</summary>
    private Group[] _groups = [];

    /// <summary>Takes one sample of every process.</summary>
    /// <param name="at">When it was taken, counted from the start.</param>
    /// <param name="processes">The name and working set of each process.</param>
    internal void Add(TimeSpan at, IReadOnlyList<ProcessMemory> processes)
    {
        long total = 0;
        foreach (var process in processes)
        {
            total += process.Bytes;
        }

        if (total <= _peakBytes)
        {
            return;
        }

        _peakBytes = total;
        _peakAt = at;
        _groups = Largest(processes);
    }

    /// <summary>Gets the peak seen so far.</summary>
    /// <returns>The peak, or null when no sample held any memory.</returns>
    internal Peak? GetPeak() => _peakBytes is 0 ? null : new(_peakBytes, _peakAt, _groups);

    /// <summary>Adds up the processes of each name and keeps the largest names.</summary>
    /// <param name="processes">The processes.</param>
    /// <returns>The groups, largest first.</returns>
    private static Group[] Largest(IReadOnlyList<ProcessMemory> processes)
    {
        Dictionary<string, Group> byName = [with(StringComparer.Ordinal)];
        foreach (var process in processes)
        {
            var group = byName.GetValueOrDefault(process.Name, new(process.Name, 0, 0));
            byName[process.Name] = group with { Bytes = group.Bytes + process.Bytes, Count = group.Count + 1 };
        }

        Group[] groups = [.. byName.Values];
        Array.Sort(groups, static (left, right) =>
        {
            var bySize = right.Bytes.CompareTo(left.Bytes);
            return bySize != 0 ? bySize : string.CompareOrdinal(left.Name, right.Name);
        });
        return groups.Length <= TopGroups ? groups : groups[..TopGroups];
    }

    /// <summary>One process in one sample.</summary>
    /// <param name="Name">The process name.</param>
    /// <param name="Bytes">Its working set.</param>
    internal readonly record struct ProcessMemory(string Name, long Bytes);

    /// <summary>The processes of one name.</summary>
    /// <param name="Name">The process name.</param>
    /// <param name="Bytes">Their working sets added up.</param>
    /// <param name="Count">How many there were.</param>
    internal readonly record struct Group(string Name, long Bytes, int Count);

    /// <summary>The sample that used the most memory.</summary>
    /// <param name="Bytes">The working sets added up.</param>
    /// <param name="At">When it was taken, counted from the start.</param>
    /// <param name="Groups">The largest process groups, largest first.</param>
    internal sealed record Peak(long Bytes, TimeSpan At, IReadOnlyList<Group> Groups);
}
