using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    [UsedByIL]
    public static class NetworkCopy
    {
        [UsedByIL]
        public static void Override<D>() where D : IDuplicate<D>
        {
            NetworkCopy<D>.Copy = CopyMethod;
            return;

            static D CopyMethod(in D value) => value.Duplicate();
        }
    }

    public static class NetworkCopy<T>
    {
        public delegate T CopyDelegate(in T value);

        public static CopyDelegate Copy;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T Duplicate(in T value)
        {
            return Copy(in value);
        }

        static T Fallback(in T value)
        {
            using var tmpPacker = BitPackerPool.Get();
            Packer<T>.WriteFunc(tmpPacker, value);
            tmpPacker.ResetPositionAndMode(true);
            var copy = default(T);
            Packer<T>.ReadFunc(tmpPacker, ref copy);
            return copy;
        }

        static NetworkCopy()
        {
            Copy = RuntimeHelpers.IsReferenceOrContainsReferences<T>() ? Fallback : static (in T value) => value;
        }
    }
}
