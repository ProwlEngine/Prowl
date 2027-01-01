// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using ClayAnim = Prowl.Clay.AnimationClip;

namespace Prowl.Runtime.AssetImporting;

/// <summary>Builds a model's <see cref="Avatar"/>, its <see cref="AnimationClip"/>s and the <see cref="Animator"/> that plays them.</summary>
public sealed class AnimationModelImport : IModelImportExtension
{
    public const string SettingsKey = "animation";

    public string Key => SettingsKey;

    public object CreateSettings() => new AnimationImportSettings();

    public void OnImported(ModelImportContext context)
    {
        var settings = (AnimationImportSettings)context.Settings;
        Clay.Model model = context.Model;
        bool wantsRig = settings.RigType is ModelRigType.Generic or ModelRigType.Humanoid
            && (model.Skins.Count > 0 || (settings.ImportAnimations && model.AnimationClips.Count > 0));

        if (wantsRig)
        {
            GameObject[] nodes = [.. context.Nodes];
            ModelRigBuilder.Rig rig = ModelRigBuilder.BuildRig(model, nodes, context.Root);
            Avatar avatar = BuildAvatar(rig, settings, context.ModelName);

            var animations = new List<AnimationClip>();
            if (settings.ImportAnimations)
                foreach (ClayAnim clip in model.AnimationClips)
                    animations.Add(BuildClip(clip, model, rig, avatar, settings));

            // Mixamo names every clip after itself
            if (animations.Count == 1 && string.CompareOrdinal(animations[0].Name, "mixamo.com") == 0)
                animations[0].Name = context.Root.Name;

            Animator animator = context.Root.AddComponent<Animator>();
            animator.Avatar = avatar;
            animator.Clips = [.. animations];

            context.AddSubAsset("Avatar", avatar);
            foreach (AnimationClip clip in animations)
                context.AddSubAsset(clip.Name, clip);
        }
        else if (settings.RigType == ModelRigType.Property && settings.ImportAnimations && model.AnimationClips.Count > 0)
        {
            GameObject[] nodes = [.. context.Nodes];
            var animations = new List<AnimationClip>();
            foreach (ClayAnim clip in model.AnimationClips)
                animations.Add(BuildPropertyClip(clip, model, nodes, context.Root, settings));

            if (animations.Count == 1 && string.CompareOrdinal(animations[0].Name, "mixamo.com") == 0)
                animations[0].Name = context.Root.Name;

            Animator animator = context.Root.AddComponent<Animator>();
            animator.Clips = [.. animations];

            foreach (AnimationClip clip in animations)
                context.AddSubAsset(clip.Name, clip);
        }
    }

    private static Avatar BuildAvatar(ModelRigBuilder.Rig rig, AnimationImportSettings settings, string modelName)
    {
        string name = $"{modelName} Avatar";
        if (settings.RigType != ModelRigType.Humanoid)
            return Avatar.CreateGeneric(rig.Skeleton, 0, name);

        Avatar avatar = Avatar.CreateAutomatic(rig.Skeleton, out Motion.HumanoidMapResult report, name);
        avatar = ApplyBoneMap(avatar, rig.Skeleton, settings.HumanoidBoneMap, name);

        if (!avatar.IsHuman)
            Debug.LogWarning($"[Model] '{modelName}' was imported as humanoid but could not be mapped. Missing: {string.Join(", ", report.UnmappedBones)}. It plays as a generic rig until the mapping is fixed.");
        else if (!report.IsRestPoseTPose)
            Debug.LogWarning($"[Model] '{modelName}' does not rest in a T-pose. It retargets, but reach and hand orientation will be offset.");
        return avatar;
    }

    /// <summary>
    /// Lays the hand made mapping over the one the auto mapper found. Fixing the two bones it got wrong
    /// is two entries rather than a whole rig, and a bone the mapper should not have claimed is cleared
    /// by mapping it to nothing.
    /// </summary>
    private static Avatar ApplyBoneMap(Avatar avatar, Motion.Skeleton skeleton, Dictionary<string, string>? map, string name)
    {
        if (map is not { Count: > 0 }) return avatar;

        Motion.HumanDescription description = avatar.Description?.Clone() ?? new Motion.HumanDescription();
        foreach (KeyValuePair<string, string> entry in map)
        {
            if (!Enum.TryParse(entry.Key, ignoreCase: true, out Motion.HumanBodyBone humanBone)) continue;

            int bone = string.IsNullOrEmpty(entry.Value)
                ? Motion.Skeleton.InvalidIndex
                : skeleton.GetBoneIndex(new Motion.StringID(entry.Value));
            description.SetSkeletonBoneIndex(humanBone, bone);
        }

        return Avatar.CreateHumanoid(skeleton, description, name);
    }

    private static AnimationClip BuildClip(ClayAnim source, Clay.Model clayModel, ModelRigBuilder.Rig rig, Avatar avatar, AnimationImportSettings settings)
    {
        string sourceName = string.IsNullOrEmpty(source.Name) ? "Animation" : source.Name;
        ModelClipSettings overrides = default;
        settings.ClipOverrides?.TryGetValue(sourceName, out overrides);

        string name = string.IsNullOrWhiteSpace(overrides.Name) ? sourceName : overrides.Name!;

        // A humanoid moves by its hips; any other rig by the highest bone the clip moves.
        int body = avatar.Runtime is { IsHuman: true } && avatar.Description is { } description
            ? description.GetSkeletonBoneIndex(Motion.HumanBodyBone.Hips)
            : ModelRigBuilder.AnimatedRootBone(source, rig.Skeleton);
        int[]? feet = avatar.Runtime is { IsHuman: true } && avatar.Description is { } bodyMap
            ? [bodyMap.GetSkeletonBoneIndex(Motion.HumanBodyBone.LeftFoot), bodyMap.GetSkeletonBoneIndex(Motion.HumanBodyBone.RightFoot)]
            : null;
        var root = new ModelRigBuilder.RootExtraction(body,
            overrides.RootTravel ?? true, overrides.RootTurn ?? true, overrides.RootHeight ?? false, feet);

        // Sampling at the rate the clip was authored at keeps every authored frame. The cap keeps a
        // file set to FBX's 1000 fps mode from baking thousands of frames a second.
        const float DefaultFrameRate = 30f;
        float sampleRate = settings.AnimationSampleRate > 0f ? settings.AnimationSampleRate
            : source.FrameRate is float authored && authored > 0f ? MathF.Min(authored, 240)
            : DefaultFrameRate;

        // Humanoid clips are baked to full precision muscle values, so compressing them first only adds error.
        bool compress = settings.CompressAnimations && settings.RigType != ModelRigType.Humanoid;
        Motion.AnimationClipBase sampled = ModelRigBuilder.BuildClip(
            source, clayModel, rig, sampleRate, overrides.TrimStart, overrides.TrimEnd, root, compress);

        (float start, float end) = ModelRigBuilder.Trim(source, sampleRate, overrides.TrimStart, overrides.TrimEnd);
        List<ClipEvent>? events = overrides.Events is { Count: > 0 } onTake ? ModelRigBuilder.PlaceEvents(onTake, start, end) : null;

        // A humanoid rig bakes into muscle space, which is what lets the clip play on another rig at all.
        AnimationClip clip = settings.RigType == ModelRigType.Humanoid && avatar.Runtime is { IsHuman: true } human
            ? AnimationClip.FromHumanoid(Motion.HumanoidClip.Bake(human, sampled), avatar, name, events)
            : AnimationClip.FromSkeletal(sampled, avatar, name, events);

        clip.Loop = overrides.Loop ?? settings.LoopAnimations;
        clip.WrapMode = clip.Loop ? AnimationClipWrapMode.Loop : AnimationClipWrapMode.Once;
        clip.SourceName = sourceName;
        clip.TakeStart = start;
        if (overrides.PropertyEvents is { Count: > 0 } propOnTake)
            clip.PropertyEvents.AddRange(ModelRigBuilder.PlacePropertyEvents(propOnTake, start, end));
        return clip;
    }

    private static AnimationClip BuildPropertyClip(ClayAnim source, Clay.Model clayModel, GameObject[] nodeGOs, GameObject rootGO, AnimationImportSettings settings)
    {
        string sourceName = string.IsNullOrEmpty(source.Name) ? "Animation" : source.Name;
        ModelClipSettings overrides = default;
        settings.ClipOverrides?.TryGetValue(sourceName, out overrides);

        string name = string.IsNullOrWhiteSpace(overrides.Name) ? sourceName : overrides.Name!;
        const float DefaultFrameRate = 30f;
        float sampleRate = settings.AnimationSampleRate > 0f ? settings.AnimationSampleRate
            : source.FrameRate is float authored && authored > 0f ? MathF.Min(authored, 240)
            : DefaultFrameRate;

        (float start, float end) = ModelRigBuilder.Trim(source, sampleRate, overrides.TrimStart, overrides.TrimEnd);
        List<ClipEvent>? events = overrides.Events is { Count: > 0 } onTake ? ModelRigBuilder.PlaceEvents(onTake, start, end) : null;

        AnimationClip clip = ModelRigBuilder.BuildPropertyClip(
            source, clayModel, nodeGOs, rootGO, sampleRate, overrides.TrimStart, overrides.TrimEnd, name, events);

        clip.Loop = overrides.Loop ?? settings.LoopAnimations;
        clip.WrapMode = clip.Loop ? AnimationClipWrapMode.Loop : AnimationClipWrapMode.Once;
        clip.SourceName = sourceName;
        clip.TakeStart = start;
        if (overrides.PropertyEvents is { Count: > 0 } propOnTake)
            clip.PropertyEvents.AddRange(ModelRigBuilder.PlacePropertyEvents(propOnTake, start, end));
        return clip;
    }
}
