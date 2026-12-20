// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Editor.Test;

public class EditorRegistriesTests : EditorTestHarness
{
    // A reload rescans only script assemblies; the engine's registrations are replayed from the first scan.
    [Fact]
    public void Reinitialize_KeepsEngineRegistrations()
    {
        EditorRegistries.Reinitialize();
        EditorRegistries.Reinitialize();

        Assert.Equal("TextureImporter", EditorRegistries.GetImporterTypeName(".png"));
        Assert.True(EditorRegistries.ScriptTemplates.Count >= 14, $"Expected the built-in script templates, found {EditorRegistries.ScriptTemplates.Count}.");
        Assert.NotEmpty(EditorRegistries.SettingsEntries);
        Assert.NotEmpty(EditorRegistries.AssetMenuEntries);
    }
}
