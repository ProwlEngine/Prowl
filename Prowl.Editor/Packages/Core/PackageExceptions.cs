// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Editor.Packages;

/// <summary>A package operation failed for a reason worth showing the user as it is.</summary>
public class PackageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Packages can't be changed just now (a build is reading the project, another editor still has them): nothing about
/// the package went wrong, and trying again later works.
/// </summary>
/// <summary>Files fetched for a package don't match what the lock recorded, or can't be checked against it.</summary>
public sealed class PackageVerificationException(string message) : PackageException(message);

public sealed class NotNowException(string message) : PackageException(message);
