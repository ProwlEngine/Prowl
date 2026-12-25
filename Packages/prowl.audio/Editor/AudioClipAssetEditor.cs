// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Importers;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Runtime;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Color = System.Drawing.Color;

namespace Prowl.Editor.Inspector;

/// <summary>
/// Inspector for imported audio clips: a waveform of what the file turned out to contain, and the
/// import settings that decide how it is stored.
/// </summary>
[CustomAssetEditor(typeof(AudioClip))]
public class AudioClipAssetEditor : ImportSettingsEditor
{
    // The rates offered for resampling, 0 meaning the file's own rate. Nothing above 48 kHz: clips
    // are mixed at the output device's rate, which is rarely higher, so a higher one only adds size.
    private static readonly int[] s_rates = [0, 8000, 11025, 16000, 22050, 32000, 44100, 48000];

    /// <summary>Draws the waveform preview, the clip's facts, the audition button and the import settings.</summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">The element id prefix for this inspector.</param>
    /// <param name="entry">The asset entry being inspected.</param>
    /// <param name="asset">The imported clip, or <c>null</c> if it failed to load.</param>
    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        id = $"{id}_{entry.Guid:N}";

        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;

        var clip = asset as AudioClip;
        ClipView? view = clip.IsValid() ? View(clip!) : null;

        if (view != null)
        {
            if (view.Lanes > 0)
            {
                DrawWaveform(paper, id, m, view);
                DrawStats(paper, id, m, font, view);
                DrawTransport(paper, id, m, view);
            }
            else
            {
                EditorGUI.Note(paper, $"{id}_undecodable", "This file could not be decoded.");
            }
        }

        EchoObject settings = Settings(entry);

        EditorGUI.SectionHeader(paper, $"{id}_settings_hdr", "Import Settings", first: view == null);

        EditorGUI.EnumRow(paper, $"{id}_encoding", "Encoding", (AudioAssetEncoding)Int(settings, AudioImportKeys.Encoding),
            v => settings[AudioImportKeys.Encoding] = new EchoObject((int)v),
            tooltip: "Keep Original: keeps the file as it is and decodes it while it plays, for the smallest asset.\n\n"
                + "16-bit PCM: stores audio uncompressed, so playing it costs less but the asset is larger.");

        EditorGUI.SettingsToggle(paper, $"{id}_mono", "Force Mono", Bool(settings, AudioImportKeys.ForceMono),
            v => settings[AudioImportKeys.ForceMono] = new EchoObject(v), separator: false,
            tooltip: "Mix all channels down to one, halving the size of a stereo clip.");

        // Any rate of zero or less keeps the source rate, so show them all as that.
        int rate = Math.Max(Int(settings, AudioImportKeys.SampleRateOverride), 0);
        EditorGUI.Row(paper, $"{id}_rate", "Sample Rate", () =>
            EditorGUI.NumericDropdown(paper, $"{id}_rate_v", rate,
                v => settings[AudioImportKeys.SampleRateOverride] = new EchoObject(v), s_rates, static r => r > 0 ? $"{r:N0} Hz" : "Keep Source Rate").Show(),
            tooltip: "Resample the clip on import. Lower rates make smaller assets but lose high frequencies.");

        // Either conversion forces a decode, and there is no encoder to put the result back into the
        // source format, so the stored asset becomes uncompressed either way.
        if (Bool(settings, AudioImportKeys.ForceMono) || Int(settings, AudioImportKeys.SampleRateOverride) > 0)
            EditorGUI.Note(paper, $"{id}_convnote", "Mono and resampled clips are always stored as 16-bit PCM.");

        AudioLoudnessNormalization loudnessMode = AudioImporter.ReadLoudnessMode(settings);
        EditorGUI.EnumRow(paper, $"{id}_norm", "Normalize Loudness", loudnessMode,
            v =>
            {
                if (v == AudioLoudnessNormalization.Custom && AudioImporter.PresetTargetLufs(loudnessMode) is float previous)
                    settings[AudioImportKeys.TargetLufs] = new EchoObject(previous);
                settings[AudioImportKeys.NormalizeLoudness] = new EchoObject((int)v);
            },
            tooltip: "Measure integrated loudness (ITU-R BS.1770) on import and store a non-destructive playback gain without re-encoding the clip. Presets balance SFX (-20 LUFS), Dialogue (-23 LUFS, EBU R128 / ASWG anchor), and Music (-26 LUFS). Gains stop at -1 dBFS peak.");

        if (loudnessMode == AudioLoudnessNormalization.Custom)
        {
            float targetLufs = AudioImporter.SanitizeTargetLufs(
                AudioImporter.ReadFloat(settings, AudioImportKeys.TargetLufs, AudioLoudness.DefaultTargetLufs));
            EditorGUI.Row(paper, $"{id}_lufs", "Target Loudness (LUFS)", () =>
                Origami.Slider(paper, $"{id}_lufs_v", targetLufs,
                    v => settings[AudioImportKeys.TargetLufs] = new EchoObject(MathF.Round(v, 1)),
                    AudioLoudness.MinTargetLufs, AudioLoudness.MaxTargetLufs)
                    .Format("0.0").Step(0.1f).ValueWidth(78f).Show(),
                tooltip: "Target integrated loudness in LUFS. Gains stop at -1 dBFS peak to prevent clipping.");
        }

        DrawApplyRevertBar(paper, id, entry, asset);
    }

    // ---- preview ------------------------------------------------------------------------------

    // Everything the inspector shows about one clip, worked out once. Building the envelope decodes
    // the whole clip, which is far too much to redo every frame, and the chip text and draw callback
    // are kept here too so drawing the inspector allocates nothing for them.
    //
    // Keyed on the clip instance rather than its GUID: an asset that had not been assigned a GUID,
    // which is every clip until it is imported, would miss the cache entirely and decode on every
    // frame the inspector drew. A reimport refills the same instance with the new content rather
    // than handing back a new one, so each entry remembers the clip's content version and is rebuilt
    // when it moves; otherwise a clip re-imported as mono or at a different rate would keep showing
    // what it was before.
    private static readonly ConditionalWeakTable<AudioClip, ClipView> s_views = [];

    /// <summary>The cached view of a clip, built again if the clip's content has changed since.</summary>
    /// <remarks>
    /// Only a loaded clip is checked. Nothing holds the clip while it is inspected, so it can be
    /// unloaded to save memory, and checking would load it again only to rebuild a view of the same
    /// audio. A clip that was unloaded and then changed is caught by <see cref="ApplyState"/>, or by
    /// whatever loads it next.
    /// </remarks>
    private static ClipView View(AudioClip clip)
    {
        if (s_views.TryGetValue(clip, out ClipView? view) && (!clip.IsLoaded || view.Version == clip.ContentVersion))
            return view;

        view = new ClipView(clip);
        s_views.AddOrUpdate(clip, view);
        return view;
    }

    /// <summary>Applies the import settings, then drops the clip's cached view so the next draw shows what the reimport made.</summary>
    /// <remarks>
    /// The version check alone misses a clip that had been unloaded: the reimport leaves it unloaded,
    /// and nothing loads it again to move its version.
    /// </remarks>
    protected override bool ApplyState(AssetEntry entry, EngineObject? asset)
    {
        if (!base.ApplyState(entry, asset)) return false;

        if (asset is AudioClip clip)
            s_views.Remove(clip);
        return true;
    }

    // Envelope columns built per lane: enough to stay sharp on a wide inspector.
    private const int MaxColumns = 1024;

    private const float WaveformHeight = 120.0f;

    // Space between the card's edge and the waveform, which clicks to seek are measured inside of.
    private const float WaveformInset = 6.0f;

    private sealed record LoudnessStats(string Loudness, string LoudnessTooltip, string GainChip, string GainTooltip);

    // Everything the inspector shows about one clip. The type is private, so its members are not
    // public API and carry plain comments rather than XML docs.
    private sealed class ClipView
    {
        // Waveforms drawn: one per channel for stereo, one mixed lane otherwise, none if the clip would not decode.
        public readonly int Lanes;

        // Envelope columns per lane: at most MaxColumns, fewer for a clip with fewer frames.
        public readonly int Columns;

        // Per lane, Columns entries each: the lowest and highest sample, and the RMS level.
        public readonly float[] Min;
        public readonly float[] Max;
        public readonly float[] Rms;

        // The text of the stat chips, worked out once so drawing them allocates nothing.
        public readonly string Layout = "", Rate = "", Duration = "", Encoding = "", Stored = "";

        // Filled in on a background thread so selecting a long music clip does not add BS.1770
        // filtering to the UI thread; published as one immutable snapshot.
        private volatile LoudnessStats? _loudness;
        public LoudnessStats? Loudness => _loudness;

        // The clip this view shows, and its length in seconds.
        public readonly AudioClip Clip;
        public readonly float Length;

        // The clip's content version this view was built from.
        public readonly int Version;

        // The canvas callback, made once so registering it each frame allocates nothing.
        public readonly Action<Canvas, Rect> Render;

        // The press and hold callback that follows the pointer, made once for the same reason.
        public readonly Action<ClickEvent> Scrub;

        // The release callback that plays from the point clicked, or the part selected.
        public readonly Action<ClickEvent> Release;

        // The Play button's callback: the selection if there is one, otherwise the whole clip.
        public readonly Action PlayButton;

        // The Resume button's callback, which carries on from where the clip was paused.
        public readonly Action ResumeButton;

        // Whether the mouse is down on the waveform, so the playhead or selection follows it instead of playback.
        public bool Scrubbing;

        // Where the pointer is while the mouse is down, as a fraction of the clip.
        public float ScrubPosition;

        // Where the mouse went down, in pixels across the card, which a drag is measured from.
        public float PressX;

        // Where the mouse went down, as a fraction of the clip, which a selection runs from.
        public float PressPosition;

        // Whether this press has moved far enough to be a drag that selects, rather than a click.
        public bool Selecting;

        // The selected part of the clip, as fractions of it. Empty when SelectionEnd is not past SelectionStart.
        public float SelectionStart, SelectionEnd;

        public bool HasSelection => SelectionEnd > SelectionStart;

        // When the scrub position was last updated, so a release that never arrives cannot leave the playhead stuck.
        public long ScrubTicks;

        // Scratch for the envelope resampled to the width on screen; reused every frame.
        public readonly float[] Top;
        public readonly float[] Bottom;

        /// <summary>Loads the clip if needed, decodes it, and builds its envelope and chip text.</summary>
        public ClipView(AudioClip clip)
        {
            Render = (canvas, rect) => DrawEnvelope(canvas, rect, this);
            Scrub = e => ScrubTo(this, e);
            Release = e => PlayFromScrub(this);
            PlayButton = () => PlaySelectionOrClip(this);
            ResumeButton = () => AudioPreview.Resume(Clip);
            Clip = clip;
            // Loaded here rather than by the first read below, which would warn about reading an unloaded asset.
            if (!clip.IsLoaded) clip.Load();

            Length = clip.LengthInSeconds;
            Version = clip.ContentVersion;

            int channels = clip.Channels;
            float[] samples = channels > 0 ? clip.GetSampleData() : [];
            int frames = channels > 0 ? samples.Length / channels : 0;

            Lanes = frames == 0 ? 0 : channels == 2 ? 2 : 1;
            Columns = Math.Min(MaxColumns, frames);
            Min = new float[Lanes * Columns];
            Max = new float[Lanes * Columns];
            Rms = new float[Lanes * Columns];
            Top = new float[Columns];
            Bottom = new float[Columns];

            if (Lanes == 0) return;

            Layout = channels switch { 1 => "Mono", 2 => "Stereo", _ => $"{channels} Channels" };
            Rate = $"{clip.SampleRate:N0} Hz";
            Duration = FormatDuration(clip.LengthInSeconds);
            Encoding = AudioEncoding.DescribeEncoding(clip);
            Stored = EditorUtils.FormatFileSize((long)clip.DataSize);

            float playbackGain = clip.PlaybackGain;
            int sampleRate = clip.SampleRate;
            if (playbackGain == 0.0f)
            {
                _loudness = new LoudnessStats("Muted", "Playback gain is 0.", "-\u221e dB", "Non-destructive playback gain is set to silence.");
            }
            else
            {
                // samples is freshly decoded by GetSampleData and read-only in both the background pass
                // and the envelope loop below, so running them concurrently is safe.
                _ = Task.Run(() => _loudness = BuildLoudnessStats(samples, channels, sampleRate, playbackGain));
            }

            for (int lane = 0; lane < Lanes; lane++)
            {
                // A stereo lane reads its own channel; a single lane takes in every channel.
                int firstChannel = Lanes == 2 ? lane : 0;
                int channelCount = Lanes == 2 ? 1 : channels;

                for (int column = 0; column < Columns; column++)
                {
                    int start = (int)((long)column * frames / Columns);
                    int end = Math.Max(start + 1, (int)((long)(column + 1) * frames / Columns));
                    float lo = 0.0f, hi = 0.0f;
                    double sumSquares = 0.0;
                    int count = 0;

                    for (int frame = start; frame < end && frame < frames; frame++)
                    {
                        for (int channel = firstChannel; channel < firstChannel + channelCount; channel++)
                        {
                            float sample = samples[frame * channels + channel] * playbackGain;
                            if (!float.IsFinite(sample))
                                sample = 0.0f;
                            lo = Math.Min(lo, sample);
                            hi = Math.Max(hi, sample);
                            sumSquares += sample * sample;
                            count++;
                        }
                    }

                    int index = lane * Columns + column;
                    Min[index] = Math.Max(-1.0f, lo);
                    Max[index] = Math.Min(1.0f, hi);
                    Rms[index] = count > 0 ? Math.Min(1.0f, (float)Math.Sqrt(sumSquares / count)) : 0.0f;
                }
            }
        }
    }

    private static LoudnessStats? BuildLoudnessStats(float[] samples, int channels, int sampleRate, float playbackGain)
    {
        float rawLufs = AudioLoudness.MeasureIntegratedLufs(samples, channels, sampleRate);
        if (!float.IsFinite(rawLufs))
        {
            return null;
        }

        string monoNote = channels == 1 ? " Mono is measured as dual-mono to match stereo playback." : "";
        float gainDb = 20.0f * MathF.Log10(playbackGain);
        float effectiveLufs = rawLufs + gainDb;
        string loudness = $"{effectiveLufs:F1} LUFS";

        if (playbackGain == 1.0f)
        {
            return new LoudnessStats(loudness, $"Integrated loudness (ITU-R BS.1770) of the imported clip.{monoNote}", "", "");
        }

        float rawPeak = AudioLoudness.MeasureSamplePeak(samples);
        bool peakLimited = rawPeak > 0.0f
            && MathF.Abs(20.0f * MathF.Log10(rawPeak * playbackGain) - AudioLoudness.DefaultPeakCeilingDbfs) <= 0.01f;
        string gainChip = peakLimited ? $"{gainDb:+0.0;-0.0;0.0} dB (peak cap)" : $"{gainDb:+0.0;-0.0;0.0} dB";
        string loudnessTooltip = $"Effective integrated loudness: {effectiveLufs:F1} LUFS (source {rawLufs:F1} LUFS, playback gain {gainDb:+0.0;-0.0;0.0} dB).{monoNote}";
        string gainTooltip = peakLimited
            ? "Playback gain applied from loudness normalization, capped to keep sample peaks at or below -1 dBFS."
            : "Non-destructive playback gain applied from loudness normalization.";
        return new LoudnessStats(loudness, loudnessTooltip, gainChip, gainTooltip);
    }

    /// <summary>The waveform card, drawn on the canvas in one pass.</summary>
    private static void DrawWaveform(Paper paper, string id, OrigamiMetrics m, ClipView view)
    {
        using (paper.Box($"{id}_wave").Height(WaveformHeight)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.PaddingLarge, m.Spacing)
            .Rounded(m.ContainerRounding).Clip()
            .BackgroundColor(EditorTheme.Neutral300)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Cursor(PaperCursor.Pointer)
            .Tooltip("Click to play from a point, or drag across part of the clip to play just that part.")
            .OnPress(view.Scrub).OnHeld(view.Scrub).OnRelease(view.Release).Enter())
        {
            paper.Draw(view.Render);
        }
    }

    // How far the pointer has to move while the mouse is down before the press selects instead of clicking.
    private const float DragThreshold = 4.0f;

    /// <summary>
    /// Follows the pointer while the mouse is down on the waveform, without touching playback: the
    /// playhead for what will be a click, and the selection once it has moved far enough to be a drag.
    /// </summary>
    /// <remarks>Playing while dragging would only jump around the clip, so nothing is heard until the release.</remarks>
    private static void ScrubTo(ClipView view, ClickEvent e)
    {
        if (e.Button != PaperMouseBtn.Left || view.Length <= 0.0f) return;

        float width = (float)e.ElementRect.Size.X - WaveformInset * 2.0f;
        if (width <= 0.0f) return;

        float x = (float)e.RelativePosition.X;
        float position = Math.Clamp((x - WaveformInset) / width, 0.0f, 1.0f);

        if (e.Phase == ClickPhase.Press)
        {
            view.PressX = x;
            view.PressPosition = position;
            view.Selecting = false;
        }
        else if (!view.Selecting && MathF.Abs(x - view.PressX) >= DragThreshold)
        {
            view.Selecting = true;
        }

        if (view.Selecting)
        {
            view.SelectionStart = Math.Min(view.PressPosition, position);
            view.SelectionEnd = Math.Max(view.PressPosition, position);
        }

        view.ScrubPosition = position;
        view.ScrubTicks = Environment.TickCount64;
        view.Scrubbing = true;
    }

    /// <summary>On release, plays the part dragged across, or for a click, plays from that point and drops the selection.</summary>
    private static void PlayFromScrub(ClipView view)
    {
        if (!view.Scrubbing) return;

        view.Scrubbing = false;

        if (view.Selecting)
        {
            view.Selecting = false;
            PlaySelectionOrClip(view);
            return;
        }

        view.SelectionStart = view.SelectionEnd = 0.0f;
        AudioPreview.Seek(view.Clip, view.ScrubPosition * view.Length);
    }

    /// <summary>Plays the selection if there is one, otherwise the whole clip.</summary>
    private static void PlaySelectionOrClip(ClipView view)
    {
        if (view.HasSelection)
            AudioPreview.PlayRange(view.Clip, view.SelectionStart * view.Length, view.SelectionEnd * view.Length);
        else
            AudioPreview.Play(view.Clip);
    }

    /// <summary>
    /// Whether the playhead is being dragged. A press that has not been heard from for a moment counts
    /// as over: the release goes nowhere if the inspector moves on to another asset mid-drag.
    /// </summary>
    private static bool IsScrubbing(ClipView view)
    {
        if (view.Scrubbing && Environment.TickCount64 - view.ScrubTicks > 500)
            view.Scrubbing = view.Selecting = false;
        return view.Scrubbing;
    }

    /// <summary>Draws every lane of a clip's envelope into the card's rectangle, and the playhead while it plays.</summary>
    private static void DrawEnvelope(Canvas canvas, Rect rect, ClipView view)
    {
        const float Inset = WaveformInset;
        const float LaneGap = 6.0f;

        float x0 = (float)rect.Min.X + Inset;
        float width = (float)rect.Size.X - Inset * 2.0f;
        float height = (float)rect.Size.Y - Inset * 2.0f - LaneGap * (view.Lanes - 1);
        if (width <= 2.0f || height <= 2.0f) return;

        float laneHeight = height / view.Lanes;

        // About one point every two pixels: finer than that is detail nobody can see.
        // A clip of a single frame has one column; two points still draw it, as a flat band.
        int points = Math.Clamp((int)(width / 2.0f), 2, Math.Max(2, view.Columns));

        Color accent = EditorTheme.Accent;
        Color32 peakColor = Color32.FromArgb(110, accent.R, accent.G, accent.B);
        Color32 rmsColor = Color32.FromArgb(230, accent.R, accent.G, accent.B);
        Color32 edgeColor = Color32.FromArgb(255, EditorTheme.AccentBright.R, EditorTheme.AccentBright.G, EditorTheme.AccentBright.B);
        Color32 axisColor = Color32.FromArgb(40, 255, 255, 255);

        canvas.SaveState();
        canvas.ClearBrush();

        for (int lane = 0; lane < view.Lanes; lane++)
        {
            float laneTop = (float)rect.Min.Y + Inset + lane * (laneHeight + LaneGap);
            float center = laneTop + laneHeight * 0.5f;
            float scale = laneHeight * 0.5f;

            canvas.RectFilled(x0, center - 0.5f, width, 1.0f, axisColor);

            // Peaks: the full swing of the signal, faint, with a crisp outline along its edges.
            Resample(view, lane, points, center, scale, rms: false);
            FillBand(canvas, view, points, x0, width, peakColor);
            StrokeEdges(canvas, view, points, x0, width, edgeColor);

            // RMS: how loud it sounds, solid, inside the peaks.
            Resample(view, lane, points, center, scale, rms: true);
            FillBand(canvas, view, points, x0, width, rmsColor);
        }

        DrawSelection(canvas, rect, view, x0, width);
        DrawPlayhead(canvas, rect, view, x0, width);

        canvas.RestoreState();
    }

    /// <summary>Shades the selected part of the clip, with a line at each end.</summary>
    private static void DrawSelection(Canvas canvas, Rect rect, ClipView view, float x0, float width)
    {
        if (!view.HasSelection) return;

        float left = x0 + view.SelectionStart * width;
        float right = x0 + view.SelectionEnd * width;
        float top = (float)rect.Min.Y;
        float height = (float)rect.Size.Y;

        Color accent = EditorTheme.AccentBright;
        Color32 edge = Color32.FromArgb(200, accent.R, accent.G, accent.B);

        canvas.RectFilled(left, top, right - left, height, Color32.FromArgb(40, 255, 255, 255));
        canvas.RectFilled(left - 0.5f, top, 1.0f, height, edge);
        canvas.RectFilled(right - 0.5f, top, 1.0f, height, edge);
    }

    /// <summary>
    /// Draws a line where playback is, if this clip is the one playing, or where the playhead is
    /// being dragged to.
    /// </summary>
    private static void DrawPlayhead(Canvas canvas, Rect rect, ClipView view, float x0, float width)
    {
        if (view.Length <= 0.0f) return;

        float t;
        if (IsScrubbing(view))
        {
            // While selecting, the selection's moving edge already shows where the pointer is.
            if (view.Selecting) return;
            t = view.ScrubPosition;
        }
        else if (AudioPreview.PlayingClip == view.Clip.AssetID)
            t = Math.Clamp((float)(AudioPreview.PlaybackTime / view.Length), 0.0f, 1.0f);
        else if (AudioPreview.PausedClip == view.Clip.AssetID)
            t = Math.Clamp((float)(AudioPreview.PausedTime / view.Length), 0.0f, 1.0f);
        else
            return;

        float x = x0 + t * width;
        float top = (float)rect.Min.Y;
        float height = (float)rect.Size.Y;

        canvas.RectFilled(x - 1.0f, top, 2.0f, height, Color32.FromArgb(235, 255, 255, 255));
    }

    /// <summary>Folds a lane's envelope down to <paramref name="points"/> screen columns in the view's scratch arrays.</summary>
    private static void Resample(ClipView view, int lane, int points, float center, float scale, bool rms)
    {
        int offset = lane * view.Columns;

        for (int point = 0; point < points; point++)
        {
            int start = (int)((long)point * view.Columns / points);
            int end = Math.Max(start + 1, (int)((long)(point + 1) * view.Columns / points));
            float hi = 0.0f, lo = 0.0f;

            for (int column = start; column < end; column++)
            {
                if (rms)
                {
                    // Kept inside the peaks, which an asymmetric signal could otherwise poke past.
                    float level = view.Rms[offset + column];
                    hi = Math.Max(hi, Math.Min(level, view.Max[offset + column]));
                    lo = Math.Min(lo, Math.Max(-level, view.Min[offset + column]));
                }
                else
                {
                    hi = Math.Max(hi, view.Max[offset + column]);
                    lo = Math.Min(lo, view.Min[offset + column]);
                }
            }

            // At least a hairline, so silence still reads as a line rather than a gap.
            float top = center - hi * scale;
            float bottom = center - lo * scale;
            if (bottom - top < 1.0f)
            {
                float mid = (top + bottom) * 0.5f;
                top = mid - 0.5f;
                bottom = mid + 0.5f;
            }

            view.Top[point] = top;
            view.Bottom[point] = bottom;
        }
    }

    /// <summary>Fills the band between the resampled top and bottom edges.</summary>
    /// <remarks>
    /// The outline is not convex, which the canvas's plain fill needs, so it goes down as a strip of
    /// trapezoids in one path and one fill. Anti-aliasing is off for them because each one's soft edge
    /// would show as a faint seam against its neighbour; the outline stroke smooths the real edges.
    /// </remarks>
    private static void FillBand(Canvas canvas, ClipView view, int points, float x0, float width, Color32 color)
    {
        float step = width / (points - 1);

        bool antiAlias = canvas.AntiAlias;
        canvas.SetAntiAlias(false);
        canvas.SetFillColor(color);
        canvas.BeginPath();

        for (int point = 0; point < points - 1; point++)
        {
            float left = x0 + point * step, right = left + step;
            canvas.MoveTo(left, view.Top[point]);
            canvas.LineTo(right, view.Top[point + 1]);
            canvas.LineTo(right, view.Bottom[point + 1]);
            canvas.LineTo(left, view.Bottom[point]);
            canvas.ClosePath();
        }

        canvas.Fill();
        canvas.SetAntiAlias(antiAlias);
    }

    /// <summary>Strokes the resampled top and bottom edges as two anti-aliased polylines.</summary>
    private static void StrokeEdges(Canvas canvas, ClipView view, int points, float x0, float width, Color32 color)
    {
        float step = width / (points - 1);

        canvas.SetStrokeColor(color);
        canvas.SetStrokeWidth(1.0f);
        canvas.BeginPath();

        canvas.MoveTo(x0, view.Top[0]);
        for (int point = 1; point < points; point++)
            canvas.LineTo(x0 + point * step, view.Top[point]);

        canvas.MoveTo(x0, view.Bottom[0]);
        for (int point = 1; point < points; point++)
            canvas.LineTo(x0 + point * step, view.Bottom[point]);

        canvas.Stroke();
    }

    /// <summary>The chip strip with the clip's format, length and stored size.</summary>
    private static void DrawStats(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, ClipView view)
    {
        using (paper.Row($"{id}_stats").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge).Gap(m.SpacingMedium).Enter())
        {
            EditorGUI.StatChip(paper, $"{id}_st_layout", view.Layout, font,
                "The number of channels in the imported clip.");
            EditorGUI.StatChip(paper, $"{id}_st_rate", view.Rate, font,
                "The sample rate of the imported clip, in samples per second. Higher sample rates capture higher frequencies, but also increase file size.");
            EditorGUI.StatChip(paper, $"{id}_st_length", view.Duration, font,
                "The duration of the imported clip.");
            EditorGUI.StatChip(paper, $"{id}_st_encoding", view.Encoding, font,
                "The encoding of the imported audio data. PCM is uncompressed, while compressed formats like MP3 can reduce the file size at the cost of a small loss in quality.");
            EditorGUI.StatChip(paper, $"{id}_st_size", view.Stored, font,
                "The size of the imported audio data. This varies depending on the channel count, duration, sample rate and encoding.");
            if (view.Loudness is { } loudness)
            {
                EditorGUI.StatChip(paper, $"{id}_st_lufs", loudness.Loudness, font, loudness.LoudnessTooltip);
                if (loudness.GainChip.Length > 0)
                {
                    EditorGUI.StatChip(paper, $"{id}_st_gain", loudness.GainChip, font, loudness.GainTooltip);
                }
            }
            paper.Box($"{id}_st_pad").Height(1).IsNotInteractable();
        }
    }

    // Width of each transport button, fixed so the row does not shift as their labels change.
    private const float TransportButtonWidth = 96.0f;

    /// <summary>
    /// The audition buttons: Play (the selection when there is one) or Stop, and Pause or Resume.
    /// </summary>
    private static void DrawTransport(Paper paper, string id, OrigamiMetrics m, ClipView view)
    {
        AudioClip clip = view.Clip;

        using (paper.Row($"{id}_transport").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge).Gap(m.SpacingMedium).Enter())
        {
            bool playing = AudioPreview.PlayingClip == clip.AssetID && AudioPreview.IsPlaying;

            bool paused = AudioPreview.PausedClip == clip.AssetID;

            if (playing)
                Origami.Button(paper, $"{id}_stop", $"{EditorIcons.Stop}  Stop", AudioPreview.Stop)
                    .Primary().Width(TransportButtonWidth).Show();
            else
                Origami.Button(paper, $"{id}_play", $"{EditorIcons.Play}  Play", view.PlayButton)
                    .Width(TransportButtonWidth).Show();

            if (paused)
                Origami.Button(paper, $"{id}_pause", $"{EditorIcons.Play}  Resume", view.ResumeButton)
                    .Width(TransportButtonWidth).Show();
            else
                Origami.Button(paper, $"{id}_pause", $"{EditorIcons.Pause}  Pause", AudioPreview.Pause)
                    .Disabled(!playing).Width(TransportButtonWidth).Show();
        }
    }

    private static string FormatDuration(float seconds)
    {
        if (seconds < 1.0f) return $"{seconds * 1000.0f:F0} ms";

        int minutes = (int)(seconds / 60.0f);
        return minutes > 0 ? $"{minutes}m {seconds - minutes * 60:F1}s" : $"{seconds:F2} s";
    }

    private static int Int(EchoObject settings, string key)
        => settings.TryGet(key, out EchoObject? value) && value != null ? value.IntValue : 0;

    private static bool Bool(EchoObject settings, string key)
        => settings.TryGet(key, out EchoObject? value) && value != null && value.BoolValue;
}
