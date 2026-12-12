using System.Collections.Generic;

using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime.GUI.Designs;

namespace Prowl.Editor.Projects.Settings;

/// <summary>Project settings for designed UI: the breakpoints every screen and component styles against.</summary>
[ProjectSettings("UI", EditorIcons.WindowMaximize, order: 26)]
public class UISettings : ProjectSettingsBase
{
    /// <summary>Screen shapes layers can style differently for, by aspect ratio or size. Layers refer to them by id.</summary>
    public List<NamedBreakpoint> Breakpoints = ScreenBreakpoints.Defaults();

    protected override void OnApply() => ScreenBreakpoints.All = Breakpoints;

    public override void ResetToDefaults() => Breakpoints = ScreenBreakpoints.Defaults();

    public override void OnGUI(Paper paper, float width)
    {
        Origami.Header(paper, "ui_hdr", $"{EditorIcons.WindowMaximize}  UI").Underline().Show();
        PropertyGridUtils.DrawField(paper, "ui_bp", "Breakpoints", typeof(List<NamedBreakpoint>), Breakpoints, _ => Apply());
    }
}
