// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>A package operation failed for a reason worth showing the user as it is.</summary>
public class PackageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Files fetched for a package don't match what the lock recorded, or can't be checked against it.</summary>
public sealed class PackageVerificationException(string message) : PackageException(message);

/// <summary>A build, a compile or another editor kept the packages too long to wait for: nothing about a package went wrong.</summary>
public sealed class NotNowException(string message) : PackageException(message);
