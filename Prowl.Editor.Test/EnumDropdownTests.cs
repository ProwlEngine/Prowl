using Prowl.Editor.GUI;
using Prowl.Editor.Importers;
using Prowl.Rosetta;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

public class EnumDropdownTests
{
    // Declared out of numeric order, with an alias and members covering each label source that needs no translation.
    private enum Sample
    {
        Zebra = 3,
        Apple = 1,
        FromGrayscale = 2,
        [InspectorName("Custom Text")] Literal = 5,
        [InspectorName(LocalizationKey = "test.enum_labels.never_defined")] KeyOnlyMissing = 6,
        [InspectorName("Fallback Text", LocalizationKey = "test.enum_labels.never_defined")] KeyWithFallback = 7,
        Alias = 1,
    }

    // Separate from Sample because its keys are registered globally by the test that uses it.
    private enum Localized
    {
        [InspectorName("Literal Loses", LocalizationKey = "test.enum_labels.present")] Translated,
        [InspectorName(LocalizationKey = "test.enum_labels.present_only")] KeyOnly,
    }

    [Fact]
    public void LabelsFollowDeclarationOrderNotNumericOrder()
        => Assert.Equal(
            ["Zebra", "Apple", "From Grayscale", "Custom Text", "Key Only Missing", "Fallback Text"],
            EditorGUI.GetEnumDropdownLabels<Sample>());

    [Fact]
    public void AliasesAreListedOnceUnderTheFirstMembersLabel()
    {
        IReadOnlyList<string> labels = EditorGUI.GetEnumDropdownLabels<Sample>();
        Assert.Single(labels, "Apple");
        Assert.Equal(6, labels.Count);
    }

    [Fact]
    public void ResolvedKeyWinsOverLiteralAndNeedsNoLiteral()
    {
        // Adds uniquely keyed entries rather than reconfiguring, so other tests' localization state is left alone.
        Loc.AddProvider(new InMemoryProvider(Loc.CurrentLocale, new Dictionary<string, string>
        {
            ["test.enum_labels.present"] = "Translated Text",
            ["test.enum_labels.present_only"] = "Translated Key Only",
        }));

        Assert.Equal(["Translated Text", "Translated Key Only"], EditorGUI.GetEnumDropdownLabels<Localized>());
    }

    [Fact]
    public void TextureFormatsAreInDeclarationOrderWithSpacedAstcLabels()
        => Assert.Equal(
            ["Automatic", "RGBA8", "R8", "R16", "RGBA16", "RGBA16Float", "R32Float", "RGBA32Float", "BC1", "BC3", "BC4", "BC5", "BC6H", "BC7",
             "ASTC 4x4", "ASTC 5x5", "ASTC 6x6", "ASTC 8x8", "ASTC 10x10", "ASTC 12x12"],
            EditorGUI.GetEnumDropdownLabels<TextureImportFormat>());
}
