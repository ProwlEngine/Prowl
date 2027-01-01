using System.Reflection;

using Prowl.PaperUI;
using Prowl.Scribe;

namespace Shared
{
    public static class Fonts
    {
        public static FontFile Sans = null!;
        public static FontFile SansBold = null!;
        public static FontFile SansItalic = null!;
        public static FontFile SansBoldItalic = null!;

        public static FontFile Mono = null!;

        public static void Initialize(Paper gui)
        {
            // Load fonts with different sizes
            Sans = LoadEmbeddedFont("LiberationSans-Regular");
            SansBold = LoadEmbeddedFont("LiberationSans-Bold");
            SansItalic = LoadEmbeddedFont("LiberationSans-Italic");
            SansBoldItalic = LoadEmbeddedFont("LiberationSans-BoldItalic");

            Mono = LoadEmbeddedFont("JetBrainsMono-Regular");

            // Add FontAwesome as a Fallback font
            var faReg = LoadEmbeddedFont("fa-regular-400");
            var faSolid = LoadEmbeddedFont("fa-solid-900");

            gui.AddFallbackFont(faReg);
            gui.AddFallbackFont(faSolid);
        }

        private static FontFile LoadEmbeddedFont(string fontName)
        {
            using (Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Shared.EmbeddedResources.{fontName}.ttf"))
            {
                if (stream == null) throw new Exception("Could not load font resource");
                return new FontFile(stream);
            }
        }
    }
}
