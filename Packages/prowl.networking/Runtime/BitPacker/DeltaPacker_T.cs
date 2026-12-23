using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;
#if NETWORKING_DELTA_CHECK
using Prowl.Runtime;
#endif

namespace Prowl.Networking.Packing
{
    public static class DeltaPacker<T>
    {
        public static DeltaWriteFunc<T> WriteFunc;
        public static DeltaReadFunc<T> ReadFunc;

        static bool _hasWriter, _hasReader;

        static DeltaPacker()
        {
            WriteFunc = DeltaPacker.FallbackWriter;
            ReadFunc = DeltaPacker.FallbackReader;
        }

        public static void Register(DeltaWriteFunc<T> write, DeltaReadFunc<T> read)
        {
            RegisterWriter(write);
            RegisterReader(read);
            NativeDeltaPacker<T>.Register(write, read);
        }

        public static bool HasPacker()
        {
            return _hasWriter && _hasReader;
        }

        public static void RegisterWriter(DeltaWriteFunc<T> write)
        {
            if (_hasWriter)
                return;

            _hasWriter = true;
            WriteFunc = write;
            DeltaPacker.RegisterWriterDelegate(typeof(T), (ObjectDeltaWriteFunc)WriteDeltaObject);
            NativeDeltaPacker<T>.RegisterWriter(write);
        }

        public static void RegisterReader(DeltaReadFunc<T> read)
        {
            if (_hasReader)
                return;

            _hasReader = true;
            ReadFunc = read;
            DeltaPacker.RegisterReaderDelegate(typeof(T), (ObjectDeltaReadFunc)ReadDeltaObject);
            NativeDeltaPacker<T>.RegisterReader(read);
        }

        // BitPacker is intentionally not parameter 0 so Codegen never treats these as type codecs.
        static bool WriteDeltaObject(object oldValue, object newValue, BitPacker packer) =>
            WriteFunc(packer, oldValue == null ? default : (T)oldValue, newValue == null ? default : (T)newValue);

        static void ReadDeltaObject(object oldValue, ref object value, BitPacker packer)
        {
            T typed = value is T t ? t : default;
            ReadFunc(packer, oldValue == null ? default : (T)oldValue, ref typed);
            value = typed;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteUnpacked(BitPacker packer, T oldValue, T newValue)
        {
            if (Packer.AreEqual(oldValue, newValue))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            Packer<T>.WriteFunc(packer, newValue);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadUnpacked(BitPacker packer, T oldValue, ref T value)
        {
            if (!packer.ReadBit())
            {
                value = oldValue;
                return;
            }

            Packer<T>.ReadFunc(packer, ref value);
        }

#if !NETWORKING_DELTA_CHECK
        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
        public static bool Write(BitPacker packer, T oldValue, T newValue)
        {
#if NETWORKING_DELTA_CHECK
            Packer<T>.Write(packer, oldValue);
            Packer<T>.Write(packer, newValue);
            int sizePos = packer.AdvanceBits(32);

            int bits = packer.positionInBits;
            var changed = WriteFunc(packer, oldValue, newValue);
            int endPos = packer.positionInBits;

            packer.SetBitPosition(sizePos);
            Packer<int>.Write(packer, endPos - bits);
            packer.SetBitPosition(endPos);
            return changed;
#else
            return WriteFunc(packer, oldValue, newValue);
#endif
        }

#if !NETWORKING_DELTA_CHECK
        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
        public static void Read(BitPacker packer, T oldValue, ref T value)
        {
#if NETWORKING_DELTA_CHECK
            var shouldBeOld = Packer<T>.Read(packer);
            var shouldBeNew = Packer<T>.Read(packer);
            var shouldReadCount = Packer<int>.Read(packer);

            int startPos = packer.positionInBits;

            ReadFunc(packer, oldValue, ref value);

            if (!Packer.AreEqual(shouldBeOld, oldValue))
                Debug.LogError($"<{typeof(T)}> old value `{oldValue}` is not equal to the one that was used to write the delta `{shouldBeOld}`.");

            if (!Packer.AreEqual(shouldBeNew, value))
                Debug.LogError($"<{typeof(T)}> New value `{value}` is not equal to the one that was used to write the delta `{shouldBeNew}`.");

            int readCount = packer.positionInBits - startPos;
            if (shouldReadCount != readCount)
            {
                Debug.LogError($"<{typeof(T)}> Delta read count `{readCount}` is not equal to the actual read count `{shouldReadCount}`.");
                packer.SetBitPosition(startPos + shouldReadCount);
            }
#else
            ReadFunc(packer, oldValue, ref value);
#endif
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Serialize(BitPacker packer, T oldValue, ref T value)
        {
            if (packer.isWriting)
                WriteFunc(packer, oldValue, value);
            else ReadFunc(packer, oldValue, ref value);
        }
    }
}
