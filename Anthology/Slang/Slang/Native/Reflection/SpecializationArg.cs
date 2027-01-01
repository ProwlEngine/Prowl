// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Slang.Native;


[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SpecializationArg
{
    public enum ArgKind : int
    {
        Unknown,
        Type,
    };


    public ArgKind Kind;

    public TypeReflection* Type;


    public static SpecializationArg FromType(TypeReflection* inType)
    {
        SpecializationArg rs;

        rs.Kind = ArgKind.Type;
        rs.Type = inType;

        return rs;
    }
};
