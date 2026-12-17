using System.Reflection;

using Prowl.PaperUI;
using Prowl.Scribe;

namespace Shared
{
    public static class Fonts
    {
        public static FontFile Arial;
        public static FontFile ArialB;
        public static FontFile ArialI;
        public static FontFile ArialBI;

        public static FontFile Consola;

        public static void Initialize(Paper gui)
        {
            // Load fonts with different sizes
            Arial = LoadEmbeddedFont("LiberationSans-Regular");
            ArialB = LoadEmbeddedFont("LiberationSans-Bold");
            ArialI = LoadEmbeddedFont("LiberationSans-Italic");
            ArialBI = LoadEmbeddedFont("LiberationSans-BoldItalic");

            Consola = LoadEmbeddedFont("JetBrainsMono-Regular");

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
