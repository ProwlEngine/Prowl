// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>git couldn't reach a server over HTTP at all (no connection, a proxy or certificate it isn't set up for).</summary>
public sealed class GitUnreachableException(string message) : PackageException(message);
