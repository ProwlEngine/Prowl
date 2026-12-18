using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Prowl.Aperture;
using Prowl.Aperture.Processing;
using Prowl.Editor.GUI;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Graphite.Rendering;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Thumbnails;

/// <summary>
/// Lazily generates small thumbnail images for assets. Queues work and generates one thumbnail at a
/// time, a rendered one finishing frames later once its readback arrives. Thumbnails are stored BC7 compressed (top-down),
/// so they are a quarter the size of raw RGBA on disk and on the GPU, with premultiplied alpha so they filter cleanly
/// when drawn at another size.
/// </summary>
public static class ThumbnailGenerator
{
    /// <summary> Size in pixels of the square thumbnails generated and stored by this system. </summary>
    public static int ThumbnailSize => EditorSettings.Instance.ThumbnailSize;

    // Identifies a BC7 thumbnail file. Files without it (such as the older raw RGBA format) are deleted and regenerated.
    private static ReadOnlySpan<byte> FileMagic => "PTB7"u8;
    private const int HeaderSize = 12; // [magic:4][width:int32 LE][height:int32 LE]

    private static readonly TextureEncodeOptions s_encodeOptions = new() { Quality = TextureEncodeQuality.Fast };

    private static readonly Queue<ThumbnailJob> s_queue = new();
    private static readonly HashSet<Guid> s_queued = [];
    private static ThumbnailJob? s_active;
    private static PreviewCapture? s_capture;

    private sealed class ThumbnailJob
    {
        public Guid Guid;
        public Asset Asset;
        public string? SourceFilePath;
        // Stopwatch timestamp when this job first started waiting on dependencies (0 = not waiting yet).
        public long FirstWaitTimestamp;
        public Task<Image>? Result;
        // BC7 blocks being encoded on a worker thread once Result has its image.
        public Task<byte[]>? Encoded;
        public int Width, Height;
        public bool Stale;
    }

    // Wall-clock (not frame-count) cap on waiting for dependencies to stream in. Frame rate is a
    // bad unit here a fast machine on a slow disk would blow through a frame budget while the
    // assets are still loading. After this we render best-effort so a genuinely missing/broken
    // dependency can't keep a job cycling forever.
    private const double MaxDependencyWaitSeconds = 10.0;

    /// <summary>
    /// Queues a thumbnail generation job for the given asset. The asset need not be loaded: it is loaded in the
    /// background when its job starts, one job at a time, and released once the thumbnail is done.
    /// </summary>
    /// <param name="guid">The GUID the thumbnail is stored under.</param>
    /// <param name="asset">The asset to generate a thumbnail for, loaded or not.</param>
    /// <param name="sourceFilePath">The absolute path of the asset's source file, or <c>null</c> if it has none.</param>
    /// <remarks>No-op if the guid is empty, the asset is null, the guid is already queued, or a thumbnail file already exists on disk.</remarks>
    public static void Enqueue(Guid guid, Asset asset, string? sourceFilePath = null)
    {
        if (guid == Guid.Empty || asset.IsNotValid()) return;
        if (s_queued.Contains(guid)) return;

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return;

        if (File.Exists(GetThumbnailPath(guid, db.ThumbnailsPath))) return;

        s_queued.Add(guid);
        s_queue.Enqueue(new ThumbnailJob { Guid = guid, Asset = asset, SourceFilePath = sourceFilePath });
    }

    /// <summary> Advances thumbnail generation by one frame. Finishes the job in flight once its pixels arrive, otherwise starts the next queued job, waiting for its asset dependencies to load (up to a time budget). Call once per frame. </summary>
    public static void ProcessOne()
    {
        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db == null) return;

        if (s_active != null)
        {
            if (s_active.Result == null)
            {
                TryStart(db);
            }
            else if (s_active.Encoded != null)
            {
                if (s_active.Encoded.IsCompleted) Save(db);
            }
            else
            {
                s_capture?.Step();
                if (s_active.Result.IsCompleted) Finish();
            }
            return;
        }

        if (s_queue.Count == 0) return;

        ThumbnailJob job = s_queue.Dequeue();
        s_queued.Remove(job.Guid);

        if (job.Asset.IsDisposed || File.Exists(GetThumbnailPath(job.Guid, db.ThumbnailsPath))) return;

        // The job holds what it renders until it is done, since nothing else may. Holding starts the
        // load, so only the active job holds anything and a long queue doesn't load everything at once.
        AssetDatabase.Hold(job.Asset, job);
        s_active = job;
        TryStart(db);
    }

    /// <summary>Starts generating the active job's thumbnail once its dependencies have loaded, or the wait for them has timed out.</summary>
    private static void TryStart(EditorAssetBackend db)
    {
        ThumbnailJob job = s_active!;
        if (job.Stale || job.Asset.IsDisposed)
        {
            s_active = null;
            AssetDatabase.ReleaseAll(job);
            return;
        }

        // A thumbnail is a one-shot render + readback. With async asset loading on, the asset and its
        // dependencies (a material's shader/textures, a model's materials, etc.) may not be loaded yet,
        // and we'd cache a blank thumbnail. Rather than block the main thread loading them, request the
        // missing ones in the background and check again next frame; only render once everything is
        // cached. Give up after a time budget so a broken dependency can't hold up the queue forever.
        if (!RequestDependencies(db, job))
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (job.FirstWaitTimestamp == 0) job.FirstWaitTimestamp = now;
            double waitedSeconds = (now - job.FirstWaitTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;

            if (waitedSeconds < MaxDependencyWaitSeconds) return;
            // Timed out waiting render best-effort below with whatever loaded.
        }

        IThumbnailGenerator? gen = EditorRegistries.GetThumbnailGenerator(job.Asset.GetType());
        if (gen == null)
        {
            s_active = null;
            AssetDatabase.ReleaseAll(job);
            return;
        }

        try
        {
            job.Result = gen.Generate(job.Asset, job.SourceFilePath);
        }
        catch (Exception ex)
        {
            job.Result = Task.FromException<Image>(ex);
        }

        if (job.Result.IsCompleted) Finish();
    }

    /// <summary>
    /// Releases the active job's assets once its image is ready and starts compressing the image to BC7 on a worker
    /// thread, which takes tens of milliseconds. Ends the job instead if generating the image failed.
    /// </summary>
    private static void Finish()
    {
        ThumbnailJob job = s_active!;
        AssetDatabase.ReleaseAll(job);

        Task<Image> result = job.Result!;
        if (!result.IsCompletedSuccessfully)
        {
            s_active = null;
            if (!job.Stale && result.Exception?.InnerException is { } ex)
                Debug.LogExceptionOnce($"Thumbnail.Generate.{job.Guid}", $"Thumbnail generation failed for {job.Guid}:", ex);
            return;
        }

        Image image = result.Result;
        job.Width = image.RootFrame.Width;
        job.Height = image.RootFrame.Height;
        if (job.Stale)
        {
            s_active = null;
            image.Dispose();
            return;
        }

        job.Encoded = Task.Run(() =>
        {
            using (image)
                return TextureEncoder.Encode(image.RootFrame, Aperture.TextureFormat.Bc7Unorm, s_encodeOptions);
        });
    }

    /// <summary>
    /// Ends the active job, writing its BC7 thumbnail to disk. Runs on the main thread so a thumbnail deleted while it
    /// was encoding is never written.
    /// </summary>
    private static void Save(EditorAssetBackend db)
    {
        ThumbnailJob job = s_active!;
        s_active = null;
        if (job.Stale) return;

        Task<byte[]> encoded = job.Encoded!;
        if (!encoded.IsCompletedSuccessfully)
        {
            if (encoded.Exception?.InnerException is { } ex)
                Debug.LogExceptionOnce($"Thumbnail.Compress.{job.Guid}", $"Compressing thumbnail failed for {job.Guid}:", ex);
            return;
        }

        try
        {
            Directory.CreateDirectory(db.ThumbnailsPath);

            // [magic][width:int32 LE][height:int32 LE][BC7 blocks]
            byte[] blocks = encoded.Result;
            byte[] fileData = new byte[HeaderSize + blocks.Length];
            FileMagic.CopyTo(fileData);
            BitConverter.TryWriteBytes(fileData.AsSpan(4, 4), job.Width);
            BitConverter.TryWriteBytes(fileData.AsSpan(8, 4), job.Height);
            blocks.CopyTo(fileData, HeaderSize);
            File.WriteAllBytes(GetThumbnailPath(job.Guid, db.ThumbnailsPath), fileData);
        }
        catch (Exception ex)
        {
            Debug.LogExceptionOnce($"Thumbnail.Save.{job.Guid}", $"Saving thumbnail failed for {job.Guid}:", ex);
        }
    }

    /// <summary>
    /// Returns true when every asset in the thumbnail subject's forward dependency closure is
    /// already loaded. For any that aren't, kicks off a background load. Non-blocking.
    /// </summary>
    private static bool RequestDependencies(EditorAssetBackend db, ThumbnailJob job)
    {
        bool ready = true;
        try
        {
            foreach (Guid dep in db.Dependencies.GetTransitiveDependencies(new[] { job.Guid }))
            {
                if (AssetDatabase.Get(dep) is not { } asset) continue;
                AssetDatabase.Hold(asset, job);
                if (asset.State is AssetState.Unloaded or AssetState.Loading) ready = false;
            }
        }
        catch (Exception ex)
        {
            Debug.LogExceptionOnce($"Thumbnail.Dependencies.{job.Guid}", $"Thumbnail dependency check failed for {job.Guid}:", ex);
        }
        return ready;
    }

    /// <summary>
    /// Loads a thumbnail from disk as BC7 compressed blocks, ready to upload to a <see cref="Runtime.TextureFormat.BC7"/>
    /// texture. The file holds a magic tag, the width and height as little-endian int32s, then the blocks. A file in an
    /// older format or a corrupt one is deleted so it regenerates.
    /// </summary>
    /// <param name="guid">The asset whose thumbnail to load.</param>
    /// <param name="thumbnailsPath">The folder thumbnails are stored in.</param>
    /// <param name="discarded">Set to <c>true</c> when a file existed but was outdated or corrupt and has been deleted,
    /// so the caller can queue the thumbnail to be generated again.</param>
    /// <returns>The thumbnail's size in pixels and its BC7 blocks, or <c>null</c> if there is no valid thumbnail.</returns>
    public static (int width, int height, byte[] blocks)? LoadThumbnail(Guid guid, string thumbnailsPath, out bool discarded)
    {
        discarded = false;
        string path = GetThumbnailPath(guid, thumbnailsPath);
        if (!File.Exists(path)) return null;
        try
        {
            byte[] data = File.ReadAllBytes(path);
            int w = data.Length >= HeaderSize ? BitConverter.ToInt32(data, 4) : 0;
            int h = data.Length >= HeaderSize ? BitConverter.ToInt32(data, 8) : 0;

            if (!data.AsSpan().StartsWith(FileMagic) || w <= 0 || h <= 0
                || data.Length != HeaderSize + TextureEncoder.GetEncodedSize(Aperture.TextureFormat.Bc7Unorm, w, h))
            {
                // Older format or corrupt: delete so it regenerates.
                try { File.Delete(path); discarded = true; } catch { }
                return null;
            }

            return (w, h, data[HeaderSize..]);
        }
        catch { return null; }
    }

    /// <summary> Deletes the thumbnail file for the given guid from disk and removes the guid from the queue. </summary>
    public static void DeleteThumbnail(Guid guid, string thumbnailsPath)
    {
        string path = GetThumbnailPath(guid, thumbnailsPath);
        if (File.Exists(path))
            try { File.Delete(path); } catch { }
        s_queued.Remove(guid);
        if (s_active != null && s_active.Guid == guid) s_active.Stale = true;
    }

    /// <summary>Deletes all thumbnail files on disk and clears the queue, abandoning the job in flight.</summary>
    /// <returns>
    /// The GUIDs that had a thumbnail file or a queued or in-flight job, so the caller can queue them again.
    /// Empty if no project is open.
    /// </returns>
    public static HashSet<Guid> DeleteAll()
    {
        var removed = new HashSet<Guid>();
        Project? project = Project.Current;
        if (project == null) return removed;

        try
        {
            foreach (string file in Directory.GetFiles(project.ThumbnailsPath, "*.thumb"))
            {
                File.Delete(file);
                if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out Guid guid)) removed.Add(guid);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex)
        {
            Debug.LogWarning($"Deleting thumbnails failed: {ex.Message}");
        }

        foreach (ThumbnailJob job in s_queue) removed.Add(job.Guid);
        if (s_active != null) removed.Add(s_active.Guid);

        s_queue.Clear();
        s_queued.Clear();
        s_capture?.Abandon();
        s_capture = null;
        if (s_active != null) AssetDatabase.ReleaseAll(s_active);
        s_active = null;
        return removed;
    }

    /// <summary> Returns the full file path for a thumbnail with the given guid, using the .thumb extension. </summary>
    public static string GetThumbnailPath(Guid guid, string thumbnailsPath)
        => Path.Combine(thumbnailsPath, $"{guid}.thumb");

    /// <summary> Gets the number of thumbnail generation jobs currently queued and awaiting processing. </summary>
    public static int QueuedCount => s_queue.Count;

    // ================================================================
    //  Generators all produce ThumbnailSize x ThumbnailSize premultiplied RGBA, top-down
    // ================================================================

    /// <summary>Decodes an image file, scales it to fit a transparent thumbnail square, and premultiplies it.</summary>
    internal static Image GenerateForTextureFile(string filePath)
    {
        // A file that says nothing of its colour is taken as sRGB, as most are. Alpha decodes straight, as the resize
        // below needs.
        ImageInfo info = Image.Identify(filePath);
        using Image image = Image.Load(filePath, new DecodeOptions
        {
            ColorSpace = info.ColorSpace == ColorSpace.Unspecified ? ColorSpace.Srgb : ColorSpace.Unspecified,
        });

        // Only the first picture is shown, so an animated image, an array or a multi-entry icon still gets one.
        ImageFrame source = image.RootFrame;
        int size = ThumbnailSize;
        double scale = Math.Min((double)size / source.Width, (double)size / source.Height);
        int width = Math.Clamp((int)Math.Round(source.Width * scale), 1, size);
        int height = Math.Clamp((int)Math.Round(source.Height * scale), 1, size);

        // Resizing weights colour by straight alpha, so the colour of transparent pixels doesn't bleed into the edges.
        using Image fitted = ImageProcessor.Run(source,
        [
            new ConvertColorSpaceOperation { ColorSpace = ColorSpace.Srgb },
            new ResizeOperation { Width = width, Height = height, Filter = ResizeFilter.Box },
            new ConvertPixelFormatOperation { Format = PixelFormat.Rgba8 },
        ]);
        Premultiply(fitted.RootFrame);

        return CentredOnSquare(fitted.RootFrame, size);
    }

    /// <summary>Centres RGBA8 pixels on a transparent square of the given size, which they fit inside.</summary>
    private static Image CentredOnSquare(ImageFrame frame, int size)
    {
        byte[] pixels = new byte[size * size * 4];
        int left = (size - frame.Width) / 2, top = (size - frame.Height) / 2;
        for (int y = 0; y < frame.Height; y++)
            frame.GetRow(y)[..(frame.Width * 4)].CopyTo(pixels.AsSpan((((top + y) * size) + left) * 4));
        return Image.FromPixels(pixels, size, size, PixelFormat.Rgba8);
    }

    /// <summary>Renders a preview of an asset into a thumbnail. The task completes frames later, once the GPU has drawn and read it back.</summary>
    internal static Task<Image> GenerateFor3D(Action<PreviewRenderer> setup)
    {
        if (Graphics.Renderer is not { } renderer)
            throw new InvalidOperationException("No renderer is available to draw the thumbnail.");

        var preview = new PreviewRenderer(ThumbnailSize, ThumbnailSize) { TransparentBackground = true };
        try
        {
            setup(preview);
        }
        catch
        {
            preview.Dispose();
            throw;
        }

        var capture = new PreviewCapture(preview, renderer);
        s_capture = capture;
        capture.Step();
        return capture.Task;
    }

    /// <summary>
    /// Draws a preview each frame until its shaders are compiled, then reads it back after the frame that draws it.
    /// Camera.Render only adds a view to the frame, so the pixels exist once the renderer has run that frame.
    /// </summary>
    private sealed class PreviewCapture(PreviewRenderer preview, Renderer renderer)
    {
        private readonly TaskCompletionSource<Image> _completion = new();

        public Task<Image> Task => _completion.Task;

        // A frame's draws are prepared while the next one is built, so its shader compiles show two frames later
        private const int MinFrames = 3;

        private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
        private int _frames;
        private bool _requested;
        private TextureReadback? _result;

        public void Step()
        {
            try
            {
                if (_result is { } result)
                {
                    if (result.Failed) Fail(new InvalidOperationException("Reading the rendered thumbnail back from the GPU failed."));
                    else Complete(result.Data);
                    return;
                }
                if (_requested) return;

                preview.Render();
                _frames++;

                bool compiling = _frames < MinFrames || renderer.ShaderCompilesPending > 0;
                if (compiling && System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalSeconds < MaxDependencyWaitSeconds) return;

                if (preview.Result.IsNotValid() || preview.Result!.MainTexture.GpuTexture is not { } texture)
                {
                    Fail(new InvalidOperationException("The preview produced no texture to read back."));
                    return;
                }
                renderer.Readback(texture, r => _result = r);
                _requested = true;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>Drops the capture without finishing it, cancelling its task.</summary>
        public void Abandon()
        {
            preview.Dispose();
            _completion.TrySetCanceled();
        }

        /// <summary>Turns the read-back pixels into the thumbnail image and completes the task.</summary>
        private void Complete(byte[] pixels)
        {
            int w = preview.Width, h = preview.Height;
            End();

            if (pixels.Length != w * h * 4)
            {
                _completion.TrySetException(new InvalidOperationException(
                    $"The read-back thumbnail has {pixels.Length} bytes; expected {w * h * 4}."));
                return;
            }

            // Render targets hold their bottom row first, thumbnails top first
            FlipVertical(pixels, w, h);
            // The preview draws premultiplied colour, which is how thumbnails are stored
            _completion.TrySetResult(Image.FromPixels(pixels, w, h, PixelFormat.Rgba8));
        }

        /// <summary>Ends the capture and faults its task with the given exception.</summary>
        private void Fail(Exception ex)
        {
            End();
            _completion.TrySetException(ex);
        }

        private void End()
        {
            if (s_capture == this) s_capture = null;
            preview.Dispose();
        }
    }

    /// <summary>
    /// Renders a <see cref="Sprite"/>'s sub-rect (of its source texture) into a thumbnail. Reads the texture
    /// pixels directly (sub-assets have no source file), crops the sprite rect, flips to top-down, and
    /// letterboxes it into the square with transparent padding.
    /// </summary>
    internal static Image GenerateForSprite(Sprite sprite)
    {
        Texture2D? tex = sprite.Texture;
        if (tex.IsNotValid()) throw new InvalidOperationException("The sprite has no texture.");
        return GenerateForTextureRect(tex, sprite.Rect.X, sprite.Rect.Y, sprite.Rect.Width, sprite.Rect.Height);
    }

    /// <summary>Makes a thumbnail from a texture's loaded pixels, for a texture with no source file of its own (an embedded one, for example).</summary>
    internal static Image GenerateForTexture(Texture2D texture)
        => GenerateForTextureRect(texture, 0, 0, (int)texture.Width, (int)texture.Height);

    /// <summary>Crops a rect (bottom-left origin) of a texture's pixels, flips it top-down, letterboxes it into a transparent thumbnail square, and premultiplies it.</summary>
    private static Image GenerateForTextureRect(Texture2D tex, int rectX, int rectY, int rectWidth, int rectHeight)
    {
        int tw = (int)tex.Width, th = (int)tex.Height;
        if (tw <= 0 || th <= 0) throw new InvalidOperationException("The texture is empty.");

        byte[] src = ReadTextureRgba(tex, tw, th) // bottom-left origin
            ?? throw new NotSupportedException($"Thumbnails of {tex.Format} textures are not supported.");

        int rx = Math.Clamp(rectX, 0, tw - 1), ry = Math.Clamp(rectY, 0, th - 1);
        int rw = Math.Clamp(rectWidth, 1, tw - rx), rh = Math.Clamp(rectHeight, 1, th - ry);

        int size = ThumbnailSize;
        byte[] dst = new byte[size * size * 4]; // transparent by default

        // Letterbox the rect's aspect into the square.
        float aspect = rw / (float)rh;
        int dw = size, dh = size;
        if (aspect >= 1f) dh = Math.Max(1, (int)MathF.Round(size / aspect));
        else dw = Math.Max(1, (int)MathF.Round(size * aspect));
        int ox = (size - dw) / 2, oy = (size - dh) / 2;

        for (int y = 0; y < dh; y++)
        {
            int spriteRowFromTop = Math.Min(rh - 1, (int)((y + 0.5f) / dh * rh));
            int srcY = ry + (rh - 1 - spriteRowFromTop); // texture is bottom-up
            for (int x = 0; x < dw; x++)
            {
                int srcX = rx + Math.Min(rw - 1, (int)((x + 0.5f) / dw * rw));
                int si = (srcY * tw + srcX) * 4;
                int di = ((oy + y) * size + (ox + x)) * 4;
                dst[di + 0] = src[si + 0];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }
        Image thumbnail = Image.FromPixels(dst, size, size, PixelFormat.Rgba8, usePooledMemory: false);
        Premultiply(thumbnail.RootFrame);
        return thumbnail;
    }

    private static byte[]? ReadTextureRgba(Texture2D tex, int tw, int th)
    {
        int count = tw * th;
        byte[] outp = new byte[count * 4];
        if (tex.GetMipRgba8() is byte[] expanded)
        {
            expanded.AsSpan(0, outp.Length).CopyTo(outp);
        }
        else if (tex.Format == Runtime.TextureFormat.RGBA16)
        {
            ushort[] s = new ushort[count * 4];
            tex.GetData(s.AsMemory());
            for (int i = 0; i < count * 4; i++) outp[i] = (byte)(s[i] >> 8);
        }
        else
        {
            return null;
        }
        return outp;
    }

    /// <summary>Multiplies a straight-alpha RGBA8 frame's colour by its alpha in place.</summary>
    internal static void Premultiply(ImageFrame frame)
    {
        for (int y = 0; y < frame.Height; y++)
        {
            Span<byte> row = frame.GetRow(y)[..(frame.Width * 4)];
            for (int i = 0; i < row.Length; i += 4)
            {
                int alpha = row[i + 3];
                if (alpha == 255) continue;
                for (int channel = 0; channel < 3; channel++)
                    row[i + channel] = (byte)(((row[i + channel] * alpha) + 127) / 255);
            }
        }
    }

    /// <summary>Flip RGBA pixel data vertically in-place.</summary>
    internal static void FlipVertical(byte[] pixels, int width, int height)
    {
        int stride = width * 4;
        byte[] row = new byte[stride];
        for (int y = 0; y < height / 2; y++)
        {
            int topOffset = y * stride;
            int botOffset = (height - 1 - y) * stride;
            // Swap rows
            Buffer.BlockCopy(pixels, topOffset, row, 0, stride);
            Buffer.BlockCopy(pixels, botOffset, pixels, topOffset, stride);
            Buffer.BlockCopy(row, 0, pixels, botOffset, stride);
        }
    }
}
