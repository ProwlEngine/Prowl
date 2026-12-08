// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

public class PackageException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PackageVerificationException(string message) : PackageException(message);

/// <summary>A build, a compile or another editor held the packages too long: nothing about a package went wrong.</summary>
public sealed class NotNowException(string message) : PackageException(message);
