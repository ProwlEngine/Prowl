using System;
using System.Collections.Generic;
using System.Reflection;
using Prowl.Networking.Utils;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class DeltaPacker
    {
        static readonly Dictionary<Type, object> _writeMethods = new Dictionary<Type, object>();
        static readonly Dictionary<Type, object> _readMethods = new Dictionary<Type, object>();

        public static void RegisterWriter(Type type, MethodInfo method)
        {
            _writeMethods.TryAdd(type, method);
        }

        public static void RegisterReader(Type type, MethodInfo method)
        {
            _readMethods.TryAdd(type, method);
        }

        internal static void RegisterWriterDelegate(Type type, Delegate method)
        {
            _writeMethods.TryAdd(type, method);
        }

        internal static void RegisterReaderDelegate(Type type, Delegate method)
        {
            _readMethods.TryAdd(type, method);
        }

        static bool WriteUnpacked(BitPacker packer, Type type, object oldValue, object newValue)
        {
            if (Packer.AreEqual(oldValue, newValue))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            Packer.Write(packer, type, newValue);
            return true;
        }

        static void ReadUnpacked(BitPacker packer, Type type, object oldValue, ref object value)
        {
            if (!packer.ReadBit())
            {
                value = Packer.Copy(oldValue);
                return;
            }

            Packer.Read(packer, type, ref value);
        }

        public static bool Write(BitPacker packer, Type type, object oldValue, object newValue)
        {
            if (!_writeMethods.TryGetValue(type, out var method))
                return WriteUnpacked(packer, type, oldValue, newValue);

            try
            {
                if (method is ObjectDeltaWriteFunc fastWrite)
                    return fastWrite(oldValue, newValue, packer);

                var args = PreciseArrayPool<object>.Rent(3);
                try
                {
                    args[0] = packer;
                    args[1] = oldValue;
                    args[2] = newValue;
                    var res = Packer.ResolveMethod(method).Invoke(null, args);
                    if (res is bool result)
                        return result;

                    Debug.LogError($"Delta writer for type '{type}' did not return a boolean value.");
                    return false;
                }
                finally
                {
                    args[0] = null;
                    args[1] = null;
                    args[2] = null;
                    PreciseArrayPool<object>.Return(args);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to delta write value of type '{type}'.\n{e.Message}\n{e.StackTrace}");
                return false;
            }
        }

        public static void Read(BitPacker packer, Type type, object oldValue, ref object newValue)
        {
            if (!_readMethods.TryGetValue(type, out var method))
            {
                ReadUnpacked(packer, type, oldValue, ref newValue);
                return;
            }

            try
            {
                if (method is ObjectDeltaReadFunc fastRead)
                {
                    fastRead(oldValue, ref newValue, packer);
                    return;
                }

                var args = PreciseArrayPool<object>.Rent(3);
                try
                {
                    args[0] = packer;
                    args[1] = oldValue;
                    args[2] = newValue;
                    Packer.ResolveMethod(method).Invoke(null, args);
                    newValue = args[2];
                }
                finally
                {
                    args[0] = null;
                    args[1] = null;
                    args[2] = null;
                    PreciseArrayPool<object>.Return(args);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to delta read value of type '{type}'.\n{e.Message}\n{e.StackTrace}");
            }
        }

        /// <summary>Fallback for types with no registered delta: write one "changed" bit then full value. Avoids delegating to DeltaPacker&lt;object&gt; which would recurse (stack overflow) for string and other unregistered types.</summary>
        public static bool FallbackWriter<T>(BitPacker packer, T oldValue, T value)
        {
            if (Packer.AreEqual(oldValue, value))
            {
                packer.WriteBit(false);
                return false;
            }
            packer.WriteBit(true);
            Packer<T>.Write(packer, value);
            return true;
        }

        /// <summary>Fallback for types with no registered delta: read one "changed" bit then full value or copy of old.</summary>
        public static void FallbackReader<T>(BitPacker packer, T oldValue, ref T value)
        {
            if (!packer.ReadBit())
            {
                if (IsDisposable<T>.value && value is IDisposable disposable)
                    disposable.Dispose();
                value = Packer.Copy(oldValue);
                return;
            }
            Packer<T>.Read(packer, ref value);
        }
    }
}
