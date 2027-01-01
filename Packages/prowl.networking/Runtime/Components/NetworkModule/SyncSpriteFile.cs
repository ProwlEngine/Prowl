using System;
using System.IO;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Runtime.Resources;
namespace Prowl.Networking
{
    [Serializable]
    public class SyncSpriteFile : SyncFile<Sprite>
    {
        public SyncSpriteFile(bool ownerAuth = false, int maxKBPerSec = 15, bool ownerOnly = false) : base(ownerAuth, maxKBPerSec, ownerOnly) { }

        public override void FromBytes(ArraySegment<byte> bytes, ref Sprite content)
        {
            var texture = Texture2D.FromStream(new MemoryStream(bytes.Array, bytes.Offset, bytes.Count));
            content = Sprite.Create(texture, new SpriteRect(0, 0, (int)texture.Width, (int)texture.Height), new Float2(0.5f, 0.5f));
        }
    }
}
