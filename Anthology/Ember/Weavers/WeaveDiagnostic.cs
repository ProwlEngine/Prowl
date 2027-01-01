// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Ember.Weavers;

public sealed record WeaveDiagnostic(bool IsError, string Message, string? File = null, int Line = 0, int Column = 0)
{
    public override string ToString() => File == null ? Message : $"{File}({Line},{Column}): {Message}";
}
