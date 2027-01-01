using System.IO;
using System.Text.Json;

using Prowl.Editor.GUI;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.PaperUI;

namespace Prowl.Networking.Editor
{
    /// <summary>
    /// How the networking weaver builds RPCs: whether server only code is stripped from client builds, and what a
    /// guarded method does when called from the wrong side. Written beside the other settings as
    /// NetworkingSettings.json, which the weaver reads.
    /// </summary>
    [ProjectSettings("Networking", EditorIcons.NetworkWired, order: 40)]
    public class NetworkingSettings : ProjectSettingsBase
    {
        public StripCodeMode StripCodeMode = StripCodeMode.DoNotStrip;
        public GuardFailureAction GuardFailureAction = GuardFailureAction.ReturnDefault;

        const string FileName = "NetworkingSettings.json";

        protected override void OnApply()
        {
            var project = Project.Current;
            if (project == null)
                return;

            Directory.CreateDirectory(project.ProjectSettingsPath);
            var json = JsonSerializer.Serialize(new
            {
                stripCodeMode = (int)StripCodeMode,
                guardFailureAction = (int)GuardFailureAction
            });
            File.WriteAllText(Path.Combine(project.ProjectSettingsPath, FileName), json);
        }

        public override void ResetToDefaults()
        {
            StripCodeMode = StripCodeMode.DoNotStrip;
            GuardFailureAction = GuardFailureAction.ReturnDefault;
            Apply();
        }

        public override void OnGUI(Paper paper, float width)
        {
            PropertyGridUtils.Draw(paper, "networking_settings", this);
        }
    }
}
