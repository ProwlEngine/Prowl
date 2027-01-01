// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

using Prowl.Editor.Core;
using Prowl.Rosetta;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Checks the editor's bundled translations.</summary>
public partial class LocaleTests : EditorTestHarness
{
    private const string LocalePrefix = "Prowl.Editor.Resources.Locale.";

    // Rosetta only substitutes {{name}}. A {name} is shown to the user exactly as written.
    [GeneratedRegex(@"(?<!\{)\{[A-Za-z_]\w*\}(?!\})")]
    private static partial Regex SingleBracePlaceholder();

    /// <summary>Every translation writes its placeholders in the {{name}} form that is actually substituted.</summary>
    [Fact]
    public void Translations_UseDoubleBracePlaceholders()
    {
        Assembly editor = typeof(EditorApplication).Assembly;
        string[] locales = [.. editor.GetManifestResourceNames().Where(n => n.StartsWith(LocalePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))];
        Assert.NotEmpty(locales);

        var wrong = new List<string>();
        foreach (string resource in locales)
        {
            using Stream stream = editor.GetManifestResourceStream(resource)!;
            using JsonDocument document = JsonDocument.Parse(stream);
            Collect(document.RootElement, resource[LocalePrefix.Length..], "", wrong);
        }

        Assert.Empty(wrong);
    }

    /// <summary>Adds the key of every string under <paramref name="element"/> that holds a single-brace placeholder.</summary>
    private static void Collect(JsonElement element, string locale, string prefix, List<string> wrong)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            string key = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
                Collect(property.Value, locale, key + ".", wrong);
            else if (property.Value.ValueKind == JsonValueKind.String && SingleBracePlaceholder().IsMatch(property.Value.GetString()!))
                wrong.Add($"{locale}: {key}");
        }
    }

    /// <summary>The prefab banner's override button shows how many overrides there are.</summary>
    [Fact]
    public void OverrideCount_ShowsTheNumber()
        => Assert.Equal("3 override(s)", Loc.Get("inspector.override_count", new { count = 3 }));
}
