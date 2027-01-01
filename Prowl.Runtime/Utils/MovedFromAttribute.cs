// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

namespace Prowl.Runtime;

/// <summary>A type that used to be in another assembly. Data saved with that assembly's name still resolves to it.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum, Inherited = false)]
public sealed class MovedFromAttribute(string assembly) : Attribute
{
    public string Assembly { get; } = assembly;
}
