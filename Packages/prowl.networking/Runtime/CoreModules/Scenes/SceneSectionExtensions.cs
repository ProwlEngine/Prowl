using System;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Networking
{
    public static class SceneSectionExtensions
    {
        public static bool IsValid(this SceneSection section) => section != null && section.IsLoaded;

        public static Guid SourceAssetId(this SceneSection section) => section.Source.IsValid() ? section.Source.AssetID : Guid.Empty;
    }
}
