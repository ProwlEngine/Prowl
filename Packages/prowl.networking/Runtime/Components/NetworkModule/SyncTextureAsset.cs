using System;
using System.IO;
using Prowl.Aperture;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Runtime.Resources;
namespace Prowl.Networking
{
    [Serializable]
    public class SyncTextureAsset : SyncAsset<Texture2D>
    {
        public SyncTextureAsset(bool ownerAuth = false, int maxKBPerSec = 15, bool ownerOnly = false) : base(ownerAuth, maxKBPerSec, ownerOnly) { }

        public override void FromBytes(ArraySegment<byte> bytes, ref Texture2D content)
        {
            content = Texture2D.FromStream(new MemoryStream(bytes.Array, bytes.Offset, bytes.Count));
        }

        public override ArraySegment<byte> GetBytes(Texture2D content)
        {
            // Sent as an 8 bit PNG, so values past 1 are clipped.
            var pixels = content.GetMipRgba8(colour: true);
            if (pixels == null)
                return default;

            using var image = Image.FromPixels(pixels, (int)content.Width, (int)content.Height, PixelFormat.Rgba8);
            return image.Encode(new EncodeOptions { Format = ImageFormat.Png });
        }
    }
}
