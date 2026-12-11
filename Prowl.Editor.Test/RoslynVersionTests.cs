// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Xml.Linq;

using Xunit;

namespace Prowl.Editor.Test;

public class RoslynVersionTests
{
    private static string Version(string project, string package)
    {
        DirectoryInfo folder = new(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Prowl.slnx"))) folder = folder.Parent!;
        return XDocument.Load(Path.Combine(folder.FullName, project)).Descendants("PackageReference")
            .Single(r => (string?)r.Attribute("Include") == package).Attribute("Version")!.Value;
    }

    // The editor carries Roslyn, so the script editor package's libraries must use the same version or load a second copy.
    [Theory]
    [InlineData("Microsoft.CodeAnalysis.CSharp.Features")]
    [InlineData("Microsoft.CodeAnalysis.CSharp.Workspaces")]
    public void ScriptEditorLibrariesUseTheEditorsRoslyn(string package)
        => Assert.Equal(Version("Prowl.Editor/Prowl.Editor.csproj", "Microsoft.CodeAnalysis.CSharp"),
            Version("Anthology/Origami/CSharp/Prowl.Origami.CSharp.csproj", package));
}
