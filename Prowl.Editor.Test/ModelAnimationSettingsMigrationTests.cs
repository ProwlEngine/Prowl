using Prowl.Echo;
using Prowl.Editor.Importers;
using Prowl.Runtime.AssetImporting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Model metas from before the animation settings moved under their own key import the same way.</summary>
public class ModelAnimationSettingsMigrationTests
{
    private static EchoObject LegacySettings()
    {
        EchoObject s = EchoObject.NewCompound();
        s["unitScale"] = new EchoObject(2f);
        s["rigType"] = new EchoObject((int)ModelRigType.Humanoid);
        s["loopAnimations"] = new EchoObject(false);
        s["animationSampleRate"] = new EchoObject(24f);
        EchoObject run = EchoObject.NewCompound();
        run["loop"] = new EchoObject(true);
        EchoObject clips = EchoObject.NewCompound();
        clips["Run"] = run;
        s["clips"] = clips;
        EchoObject map = EchoObject.NewCompound();
        map["Hips"] = new EchoObject("pelvis");
        s["humanoidMap"] = map;
        return s;
    }

    [Fact]
    public void OldTopLevelFieldsMoveUnderTheAnimationKey()
    {
        EchoObject s = LegacySettings();
        new EditorModelImporter().UpgradeSettings(s);

        Assert.False(s.TryGet("rigType", out _));
        Assert.False(s.TryGet("clips", out _));
        Assert.Equal(2f, s["unitScale"].FloatValue);

        var read = (AnimationImportSettings)Serializer.Deserialize(s[AnimationModelImport.SettingsKey], typeof(AnimationImportSettings))!;
        Assert.Equal(ModelRigType.Humanoid, read.RigType);
        Assert.False(read.LoopAnimations);
        Assert.Equal(24f, read.AnimationSampleRate);
        Assert.True(read.ClipOverrides!["Run"].Loop);
        Assert.Equal("pelvis", read.HumanoidBoneMap!["Hips"]);
    }

    /// <summary>An apply merges over the old meta, which leaves stale top level copies beside the block.</summary>
    [Fact]
    public void AnExistingBlockWinsOverStaleTopLevelFields()
    {
        EchoObject s = LegacySettings();
        EchoObject block = EchoObject.NewCompound();
        block["rigType"] = new EchoObject((int)ModelRigType.Generic);
        s[AnimationModelImport.SettingsKey] = block;

        new EditorModelImporter().UpgradeSettings(s);

        Assert.False(s.TryGet("rigType", out _));
        Assert.Equal((int)ModelRigType.Generic, s[AnimationModelImport.SettingsKey]["rigType"].IntValue);
        Assert.False(s[AnimationModelImport.SettingsKey].TryGet("clips", out _));
    }
}
