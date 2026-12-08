// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Slang.Native;


[StructLayout(LayoutKind.Explicit)]
internal unsafe struct GenericArgReflection
{
    [FieldOffset(0)]
    public TypeReflection* TypeVal;

    [FieldOffset(0)]
    public long IntVal;

    [FieldOffset(0)]
    public CBool BoolVal;
}
