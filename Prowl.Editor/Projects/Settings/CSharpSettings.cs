// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Text;

using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Rosetta;

namespace Prowl.Editor.Projects.Settings;

[ProjectSettings("CSharp", EditorIcons.Hashtag, order: 1)]
public class CSharpSettings : ProjectSettingsBase
{
    public List<string> Constants = [];
    public Dictionary<string, string> Properties = [];

    private void Changed()
    {
        Apply();
        EditorRegistries.SaveSettings();
    }

    public override void OnGUI(Paper paper, float width)
    {
        Origami.Header(paper, "cs_consts_header", $"Constants").Underline().Show();

        for (int i = 0; i < Constants.Count; i++)
        {
            int idx = i;
            using (paper.Row($"cs_consts_row_{idx}").Height(24).Gap(4).PaddingLeft(8).PaddingRight(4).Enter())
            {
                Origami.TextField(paper, $"cs_consts_{idx}", Constants[idx], v =>
                {
                    if (string.IsNullOrWhiteSpace(v)) return;
                    string trimmed = v.Trim();
                    int existing = Constants.IndexOf(trimmed);
                    if (existing >= 0 && existing != idx) return;
                    Constants[idx] = trimmed;
                    Changed();
                }).CommitOnEnter().Show();
                Origami.IconButton(paper, $"cs_consts_del_{idx}", EditorIcons.Xmark_I, () =>
                {
                    Constants.RemoveAt(idx);
                    Changed();
                }).Small().Danger().Width(20).Height(22).Ghost().Show();
            }
        }

        Origami.Button(paper, "cs_add_const", $"{EditorIcons.Plus}  Add Constant", () =>
        {
            if (!Constants.Contains(""))
            {
                Constants.Add("");
                Changed();
            }
        }).Show();

        Origami.Button(paper, "cs_regen_csproj", Loc.Get("project.regenerate_project_files"), () =>
        {
            Scripting.ScriptCompiler.GenerateProjectFiles(Project.Current!);
        }).LeadingIcon(EditorIcons.FileCode).Show();
    }

}
