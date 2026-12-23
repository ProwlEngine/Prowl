using System.IO;
using System.Text.Json;

namespace Prowl.Networking.Codegen
{
    internal class CodegenSettings
    {
        const string PATH = "ProjectSettings/NetworkingSettings.json";

        public StripCodeMode stripCodeMode = StripCodeMode.DoNotStrip;
        public GuardFailureAction guardFailureAction = GuardFailureAction.ReturnDefault;

        public bool stripServerCode => stripCodeMode != StripCodeMode.DoNotStrip;

        public static CodegenSettings Read(string projectRoot)
        {
            var path = string.IsNullOrEmpty(projectRoot) ? null : Path.Combine(projectRoot, PATH);

            if (path == null || !File.Exists(path))
                return new CodegenSettings();

            return JsonSerializer.Deserialize<CodegenSettings>(File.ReadAllText(path), new JsonSerializerOptions { IncludeFields = true })
                   ?? new CodegenSettings();
        }
    }
}
