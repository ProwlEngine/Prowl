// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>GitHub's API rate limit is used up; work that can go without the API may carry on.</summary>
public sealed class PackageRateLimitException(string message, DateTimeOffset? resetsAt = null) : PackageException(message)
{
    /// <summary>When the limit lifts, if GitHub said.</summary>
    public DateTimeOffset? ResetsAt { get; } = resetsAt;
}

/// <summary>GitHub's API says the repository is not there for this caller: missing, or private.</summary>
public sealed class GitHubAccessException(string message) : PackageException(message);

/// <summary>GitHub refused the token itself. git would send the same one, so it is no way around.</summary>
public sealed class GitHubTokenRefusedException(string message) : PackageException(message);
