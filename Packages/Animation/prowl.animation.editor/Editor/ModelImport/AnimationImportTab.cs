// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Importers;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;

namespace Prowl.Editor.Inspector;

/// <summary>The model inspector's Animation tab: the rig, the clips and their events, played on the preview.</summary>
[EditorSlot(typeof(ModelAssetEditor), ModelAssetEditor.TabSlot, Order = 10, Title = "Animation")]
internal sealed class AnimationImportTab : ModelImportTab
{
    /// <summary>The preview's playhead for one model, started again whenever the preview is set up again.</summary>
    private sealed class ViewState
    {
        public GameObject? Subject;
        public int Clip = -1;
        public bool Playing = true;
        public float Time;
        public double LastFrame = -1;
        public readonly ClipEventTrack Events = new();
    }

    private static readonly Dictionary<Guid, ViewState> s_views = [];

    // The list of frame rates. 0 = keep the original rate.
    private static readonly float[] s_sampleRates = [0f, 15f, 24f, 25f, 30f, 48f, 50f, 60f, 120f];

    private static ViewState View(Guid guid, PreviewRig? rig)
    {
        if (!s_views.TryGetValue(guid, out ViewState? state) || (rig != null && !ReferenceEquals(state.Subject, rig.Subject)))
            s_views[guid] = state = new ViewState { Subject = rig?.Subject };
        return state;
    }

    public override string? Badge(AssetEntry entry) => CountClips(entry) is > 0 and int count ? count.ToString(CultureInfo.CurrentCulture) : null;

    public override bool OpensFirst(AssetEntry entry) => CountClips(entry) > 0 || FindAvatar(entry).IsValid();

    public override void BeforePreview(Paper paper, ModelSlotContext context)
    {
        if (context.Preview == null) return;
        PreviewRig rig = PreviewRig.For(context.Preview);
        AdvanceClip(paper, rig, View(context.Entry.Guid, rig), RigType(context.Settings) != ModelRigType.None);
    }

    public override void Draw(Paper paper, string id, object? context)
    {
        if (context is not ModelSlotContext model) return;
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        PreviewRig? rig = model.Preview != null ? PreviewRig.For(model.Preview) : null;
        DrawAnimationTab(paper, id, Origami.Current.Metrics, font, model.Settings, model.Entry, rig, View(model.Entry.Guid, rig));
    }

    private static int CountClips(AssetEntry entry)
    {
        int count = 0;
        foreach (SubAssetEntry sub in entry.SubAssets)
            if (sub.Type != null && typeof(AnimationClip).IsAssignableFrom(sub.Type)) count++;
        return count;
    }

    private static bool Bool(EchoObject? s, string key, bool fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.BoolValue : fallback;

    private static int Int(EchoObject? s, string key, int fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.IntValue : fallback;

    private static float Float(EchoObject? s, string key, float fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.FloatValue : fallback;

    private static string Str(EchoObject? s, string key, string fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.StringValue ?? fallback : fallback;

    private static EchoObject? Anim(EchoObject s) => AnimationImportOverrides.ReadAnimationBlock(s);

    /// <summary>Reads the rig type from the settings being edited, which may not have been applied yet.</summary>
    private static ModelRigType RigType(EchoObject s) => (ModelRigType)Int(Anim(s), AnimationImportSettings.RigTypeKey, (int)ModelRigType.Generic);

    private static void AdvanceClip(Paper paper, PreviewRig preview, ViewState view, bool animate)
    {
        if (!preview.CanAnimate) return;

        // The preview starts playing on its own.
        if (view.Clip < 0 && preview.Clips.Count > 0) view.Clip = 0;

        AnimationClip? clip = view.Clip >= 0 && view.Clip < preview.Clips.Count ? preview.Clips[view.Clip] : null;
        double now = paper.Time;
        double elapsed = view.LastFrame < 0 || !animate ? 0 : now - view.LastFrame;
        view.LastFrame = now;

        // Frozen rather than put in the reference pose: a reference pose is every rotation at zero, which for
        // many clips (BVH in particular) lays the bones out in a line rather than in any pose a body takes.
        if (animate && view.Playing && clip.IsValid() && clip!.Duration > 0f)
        {
            view.Time += (float)elapsed / clip.Duration;
            view.Time -= MathF.Floor(view.Time);
        }

        preview.PoseAt(clip, view.Time);
    }

    private static void DrawRigSection(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, EchoObject settings, AssetEntry entry)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h_rig", "Rig", first: true);

        // Humanoid maps the bones to the human body, which is what lets a clip play on another rig.
        ModelRigType rigType = RigType(settings);
        EditorGUI.EnumRow(paper, $"{id}_rigType", "Rig Type", rigType,
            v => AnimationImportOverrides.AnimationBlock(settings)["rigType"] = new EchoObject((int)v));

        if (rigType == ModelRigType.None)
        {
            EditorGUI.Note(paper, $"{id}_rigNone", "This model imports as geometry only: no skeleton, and no animation.");
            return;
        }

        if (rigType == ModelRigType.Property)
        {
            EditorGUI.Note(paper, $"{id}_rigProp", "This model builds no skeleton rig. Node animations import directly as editable property curve tracks.");
            return;
        }

        Avatar? avatar = FindAvatar(entry);
        if (avatar.IsNotValid())
        {
            EditorGUI.Note(paper, $"{id}_rigNoAvatar",
                "No rig has been built. Apply to build one; a rig is only built for models with skinned meshes or animation clips.");
            return;
        }

        EditorGUI.Row(paper, $"{id}_rigBones", "Bones", () =>
            paper.Box($"{id}_rigBones_v").Height(m.RowHeight).IsNotInteractable()
                .Text((avatar!.Skeleton?.BoneCount ?? 0).ToString(CultureInfo.CurrentCulture), font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft));

        EditorGUI.Row(paper, $"{id}_rigChannels", "Blend Shape Channels", () =>
            paper.Box($"{id}_rigChannels_v").Height(m.RowHeight).IsNotInteractable()
                .Text((avatar!.Skeleton?.FloatChannelCount ?? 0).ToString(CultureInfo.CurrentCulture), font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft));

        if (rigType != ModelRigType.Humanoid) return;

        EditorGUI.SectionHeader(paper, $"{id}_h_humanoid", "Humanoid");

        if (avatar!.IsHuman)
        {
            int mapped = CountMappedBones(avatar);
            EditorGUI.Note(paper, $"{id}_rigOk",
                $"Mapped to the human body: {mapped} of {Prowl.Motion.HumanTrait.BoneCount} humanoid bones. Clips from this model retarget onto any humanoid rig.");
        }
        else
        {
            EditorGUI.Note(paper, $"{id}_rigFail",
                "The auto mapper could not recognise a humanoid in this skeleton, so the model plays as a generic rig and its clips will not retarget. Map the bones by hand in the Avatar editor.");
        }

        AvatarEditorWindow.DrawOpenButton(paper, id, entry.Guid, avatar);
    }


    private static Avatar? FindAvatar(AssetEntry entry)
    {
        foreach (SubAssetEntry sub in entry.SubAssets)
        {
            if (sub.Type == null || !typeof(Avatar).IsAssignableFrom(sub.Type)) continue;
            Avatar? avatar = AssetDatabase.Get<Avatar>(sub.Guid);
            if (avatar.IsValid()) return avatar;
        }
        return null;
    }

    private static int CountMappedBones(Avatar avatar)
    {
        Prowl.Motion.HumanDescription? description = avatar.Description;
        if (description == null) return 0;

        int mapped = 0;
        for (int i = 0; i < Prowl.Motion.HumanTrait.BoneCount; i++)
            if (description.GetSkeletonBoneIndex((Prowl.Motion.HumanBodyBone)i) >= 0) mapped++;
        return mapped;
    }

    private static void DrawAnimationTab(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        EchoObject settings, AssetEntry entry, PreviewRig? preview, ViewState view)
    {
        // The rig section is always shown: the clip count comes from the last import, which may have had no rig.
        DrawRigSection(paper, id, m, font, settings, entry);

        // Without a rig the import has nothing to play clips on, so it skips them and there is nothing more to set.
        if (RigType(settings) == ModelRigType.None) return;

        // With nothing imported there is nothing to configure, unless clips were turned off: then the toggle
        // has to stay, or there would be no way to turn them back on.
        bool importAnimations = Bool(Anim(settings), "importAnimations", true);
        if (CountClips(entry) == 0 && importAnimations)
        {
            EditorGUI.SectionHeader(paper, $"{id}_h_clips", "Clips");
            EditorGUI.Note(paper, $"{id}_noClips", "This model has no animation clips.");
            return;
        }

        EditorGUI.SectionHeader(paper, $"{id}_h_animSettings", "Import");

        EditorGUI.SettingsToggle(paper, $"{id}_impAnimations", "Import Animations", importAnimations,
            v => AnimationImportOverrides.AnimationBlock(settings)["importAnimations"] = new EchoObject(v), separator: false);

        // Model formats carry no looping flag, so the import decides.
        if (importAnimations)
        {
            EditorGUI.SettingsToggle(paper, $"{id}_loopAnims", "Loop Animations", Bool(Anim(settings), "loopAnimations", true),
                v => AnimationImportOverrides.AnimationBlock(settings)["loopAnimations"] = new EchoObject(v), separator: false);

            // Any rate of zero or less keeps the original, so show them all as that.
            float sampleRate = MathF.Max(Float(Anim(settings), "animationSampleRate", 0f), 0f);
            static string GetSampleRateLabel(float r) => r <= 0f ? "Automatic" : $"{r:0.###} fps";
            EditorGUI.Row(paper, $"{id}_sampleRate", "Sample Rate", () =>
                EditorGUI.NumericDropdown(paper, $"{id}_sampleRate_v", sampleRate,
                    v => AnimationImportOverrides.AnimationBlock(settings)["animationSampleRate"] = new EchoObject(v), s_sampleRates, GetSampleRateLabel).Show(),
                tooltip: "Resamples each clip at the given rate.\n\n" +
                "Automatic: samples each clip at the rate it was authored at, or 30 fps if the source rate is not available.");

            // Compression quantizes bone rotations, translations and scales to 16 bits; off keeps full precision.
            // Humanoid clips are baked to full precision muscle values, so the import never compresses them.
            if (RigType(settings) is not (ModelRigType.Humanoid or ModelRigType.Property))
                EditorGUI.SettingsToggle(paper, $"{id}_compressAnims", "Compress Animations", Bool(Anim(settings), "compressAnimations", true),
                    v => AnimationImportOverrides.AnimationBlock(settings)["compressAnimations"] = new EchoObject(v), separator: false);
        }

        EditorGUI.SectionHeader(paper, $"{id}_h_clips", "Clips");

        if (preview == null || preview.Clips.Count == 0)
        {
            EditorGUI.Note(paper, $"{id}_noClips", "This model has no animation clips.");
            return;
        }

        DrawClipTable(paper, id, m, preview, view);
        DrawTransport(paper, id, m, font, preview, view);
        DrawClipSettings(paper, id, m, font, settings, preview, view);
    }

    /// <summary>The settings of the selected clip, keyed by its name in the file.</summary>
    private static void DrawClipSettings(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        EchoObject settings, PreviewRig preview, ViewState view)
    {
        if (view.Clip < 0 || view.Clip >= preview.Clips.Count) return;

        AnimationClip clip = preview.Clips[view.Clip];
        string sourceName = clip.SourceName.Length > 0 ? clip.SourceName : clip.Name;

        EchoObject? block = AnimationImportOverrides.ReadClipBlock(settings, sourceName);
        EchoObject Write() => AnimationImportOverrides.ClipBlock(settings, sourceName);

        EditorGUI.SectionHeader(paper, $"{id}_h_clipSettings", $"Clip: {clip.Name}");

        EditorGUI.Row(paper, $"{id}_clipName", "Name", () =>
            Origami.TextField(paper, $"{id}_clipName_v", Str(block, AnimationImportSettings.ClipName, sourceName),
                v => Write()[AnimationImportSettings.ClipName] = new EchoObject(v)).CommitOnEnter().Show());

        EditorGUI.SettingsToggle(paper, $"{id}_clipLoop", "Loop",
            Bool(block, AnimationImportSettings.ClipLoop, Bool(Anim(settings), "loopAnimations", true)),
            v => Write()[AnimationImportSettings.ClipLoop] = new EchoObject(v), separator: false);

        // Trimming is in seconds from the take's start.
        EditorGUI.Row(paper, $"{id}_clipTrimStart", "Trim Start (s)", () =>
            Origami.NumericField<float>(paper, $"{id}_clipTrimStart_v", Float(block, AnimationImportSettings.ClipTrimStart, 0f),
                v => Write()[AnimationImportSettings.ClipTrimStart] = new EchoObject(MathF.Max(0f, v))).Min(0f).Show());

        EditorGUI.Row(paper, $"{id}_clipTrimEnd", "Trim End (s, 0 = full)", () =>
            Origami.NumericField<float>(paper, $"{id}_clipTrimEnd_v", Float(block, AnimationImportSettings.ClipTrimEnd, 0f),
                v => Write()[AnimationImportSettings.ClipTrimEnd] = new EchoObject(MathF.Max(0f, v))).Min(0f).Show());

        // What the body does across the clip can move the character instead of staying in the pose.
        EditorGUI.SectionHeader(paper, $"{id}_h_clipRoot", "Root Motion");
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootTravel", "Travel",
            Bool(block, AnimationImportSettings.ClipRootTravel, true),
            v => Write()[AnimationImportSettings.ClipRootTravel] = new EchoObject(v), separator: false);
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootTurn", "Turn",
            Bool(block, AnimationImportSettings.ClipRootTurn, true),
            v => Write()[AnimationImportSettings.ClipRootTurn] = new EchoObject(v), separator: false);
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootHeight", "Height",
            Bool(block, AnimationImportSettings.ClipRootHeight, false),
            v => Write()[AnimationImportSettings.ClipRootHeight] = new EchoObject(v), separator: false);

        // Markers the graph and gameplay read: footsteps, named moments, windows for warps and transitions.
        EditorGUI.SectionHeader(paper, $"{id}_h_clipEvents", "Events");
        view.Events.Draw(paper, $"{id}_clipEvents", font, settings, sourceName,
            clip.TakeStart, clip.Duration, view.Time, t =>
            {
                view.Time = Math.Clamp(t, 0f, 1f);
                view.Playing = false;
            });

        EditorGUI.Note(paper, $"{id}_clipTrimNote",
            $"The imported clip is {clip.Duration:0.00}s at {clip.FrameCount} frames. Trimming, renaming, root motion and events take effect on the next import. Event times are in seconds of the take, before trimming.");

        using (paper.Row($"{id}_clipAnimWinRow").Height(32)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.Spacing, m.Spacing).Gap(m.SpacingMedium).Enter())
        {
            Origami.Button(paper, $"{id}_openAnimWin", $"{EditorIcons.Film}  Open in Animation Window", () =>
            {
                GUI.Panels.AnimationPanel.OpenClip(clip);
            }).Width(UnitValue.Stretch()).Height(28).Show();

            if (clip.HasMotionPayload)
            {
                Origami.Button(paper, $"{id}_unpackClipBtn", $"{EditorIcons.Sliders}  Unpack Curves", () =>
                {
                    Core.Undo.RecordObject(clip, "Unpack Motion Curves");
                    clip.UnpackMotionToCurveTracks();
                    Core.EditorUtility.SetDirty(clip);
                    GUI.Panels.AnimationPanel.OpenClip(clip);
                }).Width(UnitValue.Auto).Height(28).Show();
            }
        }
    }

    private static void DrawClipTable(Paper paper, string id, OrigamiMetrics m, PreviewRig preview, ViewState view)
    {
        IReadOnlyList<AnimationClip> clips = preview.Clips;

        using (paper.Box($"{id}_clipTableWrap").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.Spacing).Enter())
        {
            // No internal scroll, the inspector scrolls instead.
            TableBuilder table = Origami.Table(paper, $"{id}_clipTable", view.Clip, i => Select(view, i))
                .Bordered(false)
                .RowHeight(m.RowHeight)
                .Column("Name", 2.2f)
                .Column("Length", 0.8f, align: TextAlignment.MiddleRight)
                .Column("Frames", 0.7f, align: TextAlignment.MiddleRight)
                .Column("Kind", 0.9f)
                .IsSelected(i => i == view.Clip)
                .OnSelectModified((i, _, _) => Select(view, i))
                .OnRowActivate(i => { Select(view, i); view.Playing = true; });

            foreach (AnimationClip clip in clips)
            {
                string kindText = clip.Kind switch
                {
                    AnimationClipKind.Humanoid => clip.HasPropertyTracks ? "Humanoid + Props" : "Humanoid",
                    AnimationClipKind.Property => "Property",
                    _ => clip.HasPropertyTracks ? "Skeletal + Props" : "Skeletal",
                };
                table.Row()
                    .Cell(clip.Name, EditorTheme.Ink700)
                    .CellRight($"{clip.Duration:0.00}s", EditorTheme.Ink400)
                    .CellRight(clip.FrameCount.ToString(CultureInfo.CurrentCulture), EditorTheme.Ink400)
                    .Cell(kindText, EditorTheme.Ink400);
            }

            table.Show();
        }
    }

    private static void Select(ViewState view, int index)
    {
        if (view.Clip == index) return;
        view.Clip = index;
        view.Time = 0f;
        view.Events.Reset();
    }

    private static void DrawTransport(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        PreviewRig preview, ViewState view)
    {
        if (!preview.CanAnimate)
        {
            EditorGUI.Note(paper, $"{id}_noRig", "The preview cannot play these clips: the model has no rig bound to it.");
            return;
        }

        AnimationClip? clip = view.Clip >= 0 && view.Clip < preview.Clips.Count ? preview.Clips[view.Clip] : null;
        if (clip.IsNotValid())
        {
            EditorGUI.Note(paper, $"{id}_pickClip", "Pick a clip to play it in the preview.");
            return;
        }

        using (paper.Row($"{id}_transport").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.Spacing).Gap(m.SpacingMedium)
            .AlignItems(LayoutAlignment.Center).Enter())
        {
            bool playing = view.Playing;
            ButtonBuilder play = Origami.IconButton(paper, $"{id}_playBtn", playing ? EditorIcons.CirclePause_I : EditorIcons.CirclePlay_I,
                () => view.Playing = !view.Playing).Small().Width(34).Height(26);
            if (playing) play.Primary();
            play.Show();

            using (paper.Box($"{id}_scrubWrap").Width(UnitValue.Stretch()).Height(26)
                .AlignItems(LayoutAlignment.Center).Enter())
            {
                // Scrubbing stops playback.
                Origami.Slider(paper, $"{id}_scrub", view.Time, v =>
                {
                    view.Time = Math.Clamp(v, 0f, 1f);
                    view.Playing = false;
                }, 0f, 1f).Show();
            }

            paper.Box($"{id}_timeLabel").Width(78).Height(26).IsNotInteractable()
                .Text($"{view.Time * clip!.Duration:0.00} / {clip.Duration:0.00}s", font)
                .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleRight);
        }
    }
}
