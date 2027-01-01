// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary> Every built-in script template compiles against the engine, so the templates can not drift from the code. </summary>
public class ScriptTemplateTests : EditorTestHarness
{
    public ScriptTemplateTests() => EditorRegistries.Initialize();

    [Fact]
    public void EveryScriptTemplateCompiles()
    {
        var templates = EditorRegistries.ScriptTemplates.ToList();
        Assert.True(templates.Count >= 14, $"Expected the built-in script templates, found {templates.Count}.");

        for (int i = 0; i < templates.Count; i++)
            WriteScript($"Template{i}.cs", templates[i].Generate($"Template{i}"));

        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
        Assert.True(result.Success, result.Errors);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == "Warning");
    }
}
