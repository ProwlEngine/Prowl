// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;


namespace Prowl.Slang.Native;


[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeUIntArray<T> where T : unmanaged
{
    public T* Array { get; private set; }
    public uint Length { get; private set; }


    public readonly T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, Length, nameof(index));
            ArgumentOutOfRangeException.ThrowIfLessThan((uint)index, (uint)0, nameof(index));

            return Array[index];
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, Length, nameof(index));
            ArgumentOutOfRangeException.ThrowIfLessThan((uint)index, (uint)0, nameof(index));

            Array[index] = value;
        }
    }


    public readonly void ForEach(Action<T> action)
    {
        for (int i = 0; i < Length; i++)
            action.Invoke(this[i]);
    }


    public readonly IEnumerable<TVal> Select<TVal>(Func<T, TVal> selector)
    {
        for (int i = 0; i < Length; i++)
            yield return selector.Invoke(this[i]);
    }


    public void Allocate(T[] managedArray)
    {
        Array = NativeUtility.AllocArray(managedArray);
        Length = (uint)managedArray.Length;
    }


    public readonly T[] Read()
    {
        T[] array = new T[Length];

        fixed (T* arrStart = array)
        {
            NativeMemory.Copy(Array, arrStart, (nuint)sizeof(T) * Length);
        }

        return array;
    }


    public void Free()
    {
        NativeMemory.Free(Array);
        Array = null;
        Length = 0;
    }
}



[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeNIntArray<T> where T : unmanaged
{
    public T* Array { get; private set; }
    public nint Length { get; private set; }


    public readonly T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Length, nameof(index));
            ArgumentOutOfRangeException.ThrowIfLessThan((uint)index, (uint)0, nameof(index));

            return Array[index];
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Length, nameof(index));
            ArgumentOutOfRangeException.ThrowIfLessThan((uint)index, (uint)0, nameof(index));

            Array[index] = value;
        }
    }


    public readonly void ForEach(Action<T> action)
    {
        for (int i = 0; i < Length; i++)
            action.Invoke(this[i]);
    }


    public readonly IEnumerable<TVal> Select<TVal>(Func<T, TVal> selector)
    {
        for (int i = 0; i < Length; i++)
            yield return selector.Invoke(this[i]);
    }


    public void Allocate(T[] managedArray)
    {
        Array = NativeUtility.AllocArray(managedArray);
        Length = managedArray.Length;
    }


    public readonly T[] Read()
    {
        T[] array = new T[Length];

        fixed (T* arrStart = array)
        {
            NativeMemory.Copy(Array, arrStart, (nuint)sizeof(T) * (nuint)Length);
        }

        return array;
    }


    public void Free()
    {
        Length = 0;

        if (Array == null)
            return;

        NativeMemory.Free(Array);
        Array = null;
    }
}
