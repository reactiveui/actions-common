// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.IO.Compression;
using System.Text.Json;

namespace ActionsCommon;

/// <summary>Writes the file Codecov reads the coverage reports of an upload from.</summary>
internal static class CodecovPayload
{
    /// <summary>The size of the buffers files are read and written through.</summary>
    private const int BufferSize = 81_920;

    /// <summary>Writes every report, compressed, with the list of files Codecov matches report paths against.</summary>
    /// <param name="destination">The stream that receives the payload.</param>
    /// <param name="root">The folder report names are relative to.</param>
    /// <param name="reports">The coverage report files.</param>
    /// <param name="repositoryFiles">The files of the repository, relative to its root.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>A task representing the write.</returns>
    internal static async Task WriteAsync(
        Stream destination,
        string root,
        string[] reports,
        string[] repositoryFiles,
        CancellationToken cancellationToken)
    {
        await using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();

        // Codecov's own uploader marks lines to ignore for some languages here. C# is not one of them.
        writer.WriteStartObject("report_fixes"u8);
        writer.WriteString("format"u8, "legacy"u8);
        writer.WriteStartObject("value"u8);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteStartArray("network_files"u8);
        foreach (var file in repositoryFiles)
        {
            writer.WriteStringValue(file);
        }

        writer.WriteEndArray();

        writer.WriteStartArray("coverage_files"u8);
        await using var compressed = new MemoryStream();
        foreach (var report in reports)
        {
            await CompressAsync(report, compressed, cancellationToken).ConfigureAwait(false);

            writer.WriteStartObject();
            writer.WriteString("filename"u8, Path.GetRelativePath(root, report).Replace('\\', '/'));
            writer.WriteString("format"u8, "base64+compressed"u8);
            writer.WriteBase64String("data"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            writer.WriteString("labels"u8, ""u8);
            writer.WriteEndObject();

            // The writer holds what it wrote until it is flushed, so flush after each report to keep memory flat.
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        writer.WriteEndArray();

        writer.WriteStartObject("metadata"u8);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Compresses a report into a buffer, in the zlib format Codecov expects.</summary>
    /// <param name="report">The report file.</param>
    /// <param name="compressed">The buffer, which is emptied first.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>A task representing the compression.</returns>
    private static async Task CompressAsync(string report, MemoryStream compressed, CancellationToken cancellationToken)
    {
        compressed.SetLength(0);

        await using var source = new FileStream(report, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        // The zlib stream writes its last block when it is disposed, which has to happen before the buffer is read.
        await using var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true);
        await source.CopyToAsync(zlib, BufferSize, cancellationToken).ConfigureAwait(false);
    }
}
