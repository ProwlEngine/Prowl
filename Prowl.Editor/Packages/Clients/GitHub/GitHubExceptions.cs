// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

public sealed class PackageRateLimitException(string message, DateTimeOffset? resetsAt = null) : PackageException(message)
{
    public DateTimeOffset? ResetsAt { get; } = resetsAt;
}

public sealed class GitHubAccessException(string message, bool tokenLacksAccess = true) : PackageException(message)
{
    // Whether the caller may be unable to read the repository at all, rather than it lacking what was asked for.
    public bool TokenLacksAccess { get; } = tokenLacksAccess;
}

public sealed class GitHubListingTruncatedException(string message) : PackageException(message);

public sealed class GitHubTokenRefusedException(string message) : PackageException(message);
