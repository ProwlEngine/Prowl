// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>A package operation failed for a reason worth showing the user as it is.</summary>
public class PackageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A package wasn't replaced because its files have changes of their own.</summary>
public sealed class LocalChangesException(string message) : PackageException(message);

/// <summary>
/// Packages can't be changed just now (a build is reading the project, another editor still has them): nothing about
/// the package went wrong, and trying again later works.
/// </summary>
public sealed class NotNowException(string message) : PackageException(message);

/// <summary>git couldn't reach a server over HTTP at all (no connection, a proxy or certificate it isn't set up for).</summary>
public sealed class GitUnreachableException(string message) : PackageException(message);

/// <summary>GitHub's API rate limit is used up; work that can go without the API may carry on.</summary>
public sealed class PackageRateLimitException(string message, DateTimeOffset? resetsAt = null) : PackageException(message)
{
    /// <summary>When the limit lifts, if GitHub said.</summary>
    public DateTimeOffset? ResetsAt { get; } = resetsAt;
}

/// <summary>GitHub's API says the repository is not there for this caller: missing, private, or the token is refused.</summary>
public sealed class GitHubAccessException(string message) : PackageException(message);
