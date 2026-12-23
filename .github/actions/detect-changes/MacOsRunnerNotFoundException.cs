// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

namespace ActionsCommon;

/// <summary>Reports that no hosted macOS runner with the required Xcode could be found.</summary>
internal sealed class MacOsRunnerNotFoundException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MacOsRunnerNotFoundException"/> class.</summary>
    public MacOsRunnerNotFoundException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MacOsRunnerNotFoundException"/> class.</summary>
    /// <param name="message">What could not be found.</param>
    public MacOsRunnerNotFoundException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="MacOsRunnerNotFoundException"/> class.</summary>
    /// <param name="message">What could not be found.</param>
    /// <param name="innerException">The failure that stopped the search.</param>
    public MacOsRunnerNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
