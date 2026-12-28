// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;

using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Video;

namespace Prowl.Editor.Inspector;

/// <summary>Shows a frame of a video and what the file holds.</summary>
[CustomAssetEditor(typeof(VideoClip))]
public sealed class VideoClipAssetEditor : AssetImporterEditor
{
    // The frame shown for each clip, decoded once for each version of it.
    private sealed record Preview(Texture2D? Frame, VideoInfo Info, long Size, int Version);

    private static readonly ConditionalWeakTable<VideoClip, Preview> s_previews = [];

    /// <inheritdoc/>
    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        id = $"{id}_{entry.Guid:N}";
        if (asset is not VideoClip clip || clip.IsNotValid())
        {
            EditorGUI.Note(paper, $"{id}_none", "This video could not be imported. Only WebM files with VP8 or VP9 video can be played.");
            return;
        }

        Preview preview = Get(clip);
        OrigamiMetrics m = Origami.Current.Metrics;

        if (preview.Frame.IsValid())
        {
            Texture2D frame = preview.Frame!;
            paper.Box($"{id}_preview").Height(200).Margin(m.PaddingLarge, m.PaddingLarge, m.PaddingLarge, m.Spacing)
                .Rounded(m.ContainerRounding).Clip()
                .BackgroundColor(EditorTheme.Neutral300)
                .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                {
                    float scale = Math.Min((float)r.Size.X / frame.Width, (float)r.Size.Y / frame.Height);
                    float w = frame.Width * scale, h = frame.Height * scale;
                    canvas.DrawImage(frame, (float)r.Min.X + (((float)r.Size.X - w) / 2), (float)r.Min.Y + (((float)r.Size.Y - h) / 2), w, h);
                }));
        }

        VideoInfo info = preview.Info;
        InfoRow(paper, $"{id}_video", "Video", $"{info.Codec}{(info.HasAlpha ? " with alpha" : "")}, {info.Width} x {info.Height}, {info.FrameRate:0.##} fps");
        InfoRow(paper, $"{id}_audio", "Sound", info.AudioCodec switch
        {
            VideoAudioCodec.None => "None",
            VideoAudioCodec.Unsupported => "Unsupported, so it plays without",
            _ => $"{info.AudioCodec}, {info.SampleRate:N0} Hz, {info.Channels} channel{(info.Channels == 1 ? "" : "s")}",
        });
        InfoRow(paper, $"{id}_length", "Length", TimeSpan.FromSeconds(info.Duration).ToString(info.Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss\.ff", System.Globalization.CultureInfo.InvariantCulture));
        InfoRow(paper, $"{id}_size", "Size", $"{preview.Size / 1024.0 / 1024.0:0.##} MB");
    }

    private static void InfoRow(Paper paper, string id, string label, string value)
        => EditorGUI.Row(paper, id, label, () =>
            paper.Box($"{id}_v").Height(EditorTheme.RowHeight)
                .Text(value, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft));

    // Only a loaded clip is checked for changes, so that drawing never keeps loading one that was unloaded.
    private static Preview Get(VideoClip clip)
    {
        if (s_previews.TryGetValue(clip, out Preview? preview))
        {
            if (!clip.IsLoaded || preview.Version == clip.ContentVersion) return preview;
            if (preview.Frame.IsValid()) preview.Frame!.Dispose();
        }

        if (!clip.IsLoaded) clip.Load();
        preview = new Preview(DecodeFrame(clip), clip.Info, clip.DataSize, clip.ContentVersion);
        s_previews.AddOrUpdate(clip, preview);
        return preview;
    }

    // From a tenth of the way in, as many videos start on black.
    private static Texture2D? DecodeFrame(VideoClip clip)
    {
        try
        {
            using VideoDecoder decoder = clip.OpenDecoder();
            decoder.Seek(decoder.Info.Duration / 10);
            if (!decoder.DecodeFrame(out VideoFrame frame)) return null;
            byte[] pixels = new byte[frame.Width * frame.Height * 4];
            decoder.CopyFrame(pixels, frame.Width, topRowFirst: true); // The canvas draws the first row at the top.
            var texture = new Texture2D((uint)frame.Width, (uint)frame.Height, srgb: true) { Name = "Video Preview" };
            texture.SetData(pixels, 0, 0, texture.Width, texture.Height);
            return texture;
        }
        catch (VideoException ex)
        {
            Debug.LogWarning($"Could not make a preview of the video {clip.Name}. {ex.Message}");
            return null;
        }
    }
}
