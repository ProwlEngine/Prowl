// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Editor.Modeling;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test.Modeling;

public class ModelObjectMovedTests : EditorTestHarness
{
    private static readonly string s_oldName = $"{typeof(ModelObject).FullName}, Prowl.Editor";

    [Fact]
    public void ModelObjectSavedInProwlEditorResolves()
    {
        Assert.Equal(typeof(ModelObject), RuntimeUtils.ResolveType(s_oldName));
        Assert.Equal(typeof(ModelObject), RuntimeUtils.FindType(s_oldName));
    }

    [Fact]
    public void SceneSavedWithModelObjectInProwlEditorLoads()
    {
        var go = new GameObject("Saved");
        Guid id = go.AddComponent<ModelObject>().Id;
        string text = Serializer.Serialize(typeof(object), go).WriteToString();
        string current = $"{typeof(ModelObject).FullName}, {typeof(ModelObject).Assembly.GetName().Name},";
        text = text.Replace(current, s_oldName + ",");

        GameObject loaded = Serializer.Deserialize<GameObject>(EchoObject.ReadFromString(text))!;

        Assert.Equal(id, loaded.GetComponent<ModelObject>()!.Id);
    }
}
