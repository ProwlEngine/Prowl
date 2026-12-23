using System;
using System.IO;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Runtime.Resources;
namespace Prowl.Networking
{
    [Serializable]
    public class SyncTextureFile : SyncFile<Texture2D>
    {
        public SyncTextureFile(bool ownerAuth = false, int maxKBPerSec = 15, bool ownerOnly = false) : base(ownerAuth, maxKBPerSec, ownerOnly) { }

        public override void FromBytes(ArraySegment<byte> bytes, ref Texture2D content)
        {
            content = Texture2D.FromStream(new MemoryStream(bytes.Array, bytes.Offset, bytes.Count));
        }
    }
}
