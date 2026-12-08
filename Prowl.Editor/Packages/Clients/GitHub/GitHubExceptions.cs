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

/// <summary>GitHub's API says the repository, or something in it, is not there for this caller.</summary>
public sealed class GitHubAccessException(string message, bool tokenLacksAccess = true) : PackageException(message)
{
    /// <summary>Whether the caller may be unable to read the repository at all, rather than it lacking what was asked for.</summary>
    public bool TokenLacksAccess { get; } = tokenLacksAccess;
}

/// <summary>GitHub cut a listing short, so it is read some other way.</summary>
public sealed class GitHubListingTruncatedException(string message) : PackageException(message);

/// <summary>GitHub refused the token itself, as when one left in the environment expired. Git is tried without it.</summary>
public sealed class GitHubTokenRefusedException(string message) : PackageException(message);
