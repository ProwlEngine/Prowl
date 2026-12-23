using System;
using Prowl.Networking.Pooling;
using Prowl.Networking.Transports;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public class BitPackerPool : GenericPool<BitPacker>
    {
        [ThreadStatic]
        private static BitPackerPool _instance;

        [ThreadStatic]
        private static BitPackerPool _instanceTmp;

        static BitPacker Factory() => new BitPacker();

        static BitPacker WrapperFactory() => new BitPacker(0);

        static void Reset(BitPacker list) => list.ResetForPool();

        private BitPackerPool(Func<BitPacker> factory) : base(factory, Reset) {}

        public static BitPacker Get(bool readMode = false)
        {
            _instance ??= new BitPackerPool(Factory);

            var packer = _instance.Allocate();
            packer.ResetMode(readMode);
            return packer;
        }

        public static void Free(BitPacker packer)
        {
            if (packer.isWrapper)
            {
                _instanceTmp ??= new BitPackerPool(WrapperFactory);
                _instanceTmp.Delete(packer);
            }
            else
            {
                _instance ??= new BitPackerPool(Factory);
                _instance.Delete(packer);
            }
        }

        public static BitPacker Get(byte[] from)
        {
            return Get(new ByteData(from, 0, from.Length));
        }

        public static BitPacker Get(ByteData from)
        {
            _instanceTmp ??= new BitPackerPool(WrapperFactory);

            var packer = _instanceTmp.Allocate();
            packer.MakeWrapper(from);
            return packer;
        }
    }
}
