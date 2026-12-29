// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Text.Json;

namespace ActionsCommon;

/// <summary>Reads the JSON that dotnet package list prints, and decides whether a failed listing can still be trusted.</summary>
internal static class PackageListing
{
    /// <summary>How the listing names a project that has not been restored.</summary>
    private const string Unrestored = "No assets file was found";

    /// <summary>The extension of a shared project, which holds no packages and is never restored.</summary>
    private const string SharedProjectExtension = ".shproj";

    /// <summary>Parses a listing that can be trusted.</summary>
    /// <param name="output">What the listing printed.</param>
    /// <param name="exitCode">Its exit code.</param>
    /// <param name="skipUnrestored">Accepts a failed listing whose only errors are projects that were not restored.</param>
    /// <returns>The listing, or null when it failed or printed no JSON.</returns>
    internal static JsonDocument? Read(string output, int exitCode, bool skipUnrestored)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            // The caller writes the output to the log.
            return null;
        }

        if (exitCode is 0 || HasOnlyUnrestoredErrors(document.RootElement, skipUnrestored))
        {
            return document;
        }

        document.Dispose();
        return null;
    }

    /// <summary>Checks whether a problem is a shared project that was not restored.</summary>
    /// <param name="problem">One problem of a listing.</param>
    /// <returns>True for a shared project without an assets file.</returns>
    internal static bool IsUnrestoredSharedProject(JsonElement problem) =>
        ReadString(problem, "text").StartsWith(Unrestored, StringComparison.Ordinal)
        && ReadString(problem, "project").EndsWith(SharedProjectExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads an array property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The array items, or nothing when the property is missing or not an array.</returns>
    internal static JsonElement.ArrayEnumerator ReadArray(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind is JsonValueKind.Array
            ? array.EnumerateArray()
            : default;

    /// <summary>Reads a string property.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The text, or empty when the property is missing or not a string.</returns>
    internal static string ReadString(JsonElement element, string name) =>
        element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>Checks that a failed listing failed only because some projects were not restored.</summary>
    /// <param name="listing">The parsed listing.</param>
    /// <param name="anyProject">Accepts any unrestored project. Otherwise only shared projects, which nothing can restore.</param>
    /// <returns>True when there is an error and every error is such a project.</returns>
    private static bool HasOnlyUnrestoredErrors(JsonElement listing, bool anyProject)
    {
        var found = false;
        foreach (var problem in ReadArray(listing, "problems"))
        {
            if (ReadString(problem, "level") is not "error")
            {
                continue;
            }

            var isAccepted = anyProject
                ? ReadString(problem, "text").StartsWith(Unrestored, StringComparison.Ordinal)
                : IsUnrestoredSharedProject(problem);
            if (!isAccepted)
            {
                return false;
            }

            found = true;
        }

        return found;
    }
}
