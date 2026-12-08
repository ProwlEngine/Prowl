// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Aperture;
using Prowl.Editor.Packages;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.GUI.Panels;

/// <summary>
/// Package icons as textures: the hidden icon a converted package keeps on disk, or an icon address from a catalog,
/// fetched once in the background. A missing or undecodable icon is just null, and the badge keeps its glyph.
/// </summary>
internal static class PackageIcons
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private const long MaxPixels = 1024 * 1024;
    private const int MaxEntries = 256;

    private sealed class Entry
    {
        public Task<byte[]?>? Pending;
        public Texture2D? Texture;
        public bool Failed;
        public long LastUsed;
    }

    private static long s_uses;

    private static readonly Dictionary<string, Entry> s_entries = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (string? Path, DateTime At)> s_folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (long Stamp, DateTime At)> s_stamps = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan s_recheck = TimeSpan.FromSeconds(5);
    private static readonly Lazy<HttpClient> s_http = new(() => PackageHttp.Create());

    /// <summary>The icon file in a package folder, or null. Looked up at most every few seconds.</summary>
    public static string? OnDisk(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        if (s_folders.TryGetValue(folder, out var known) && DateTime.UtcNow - known.At < s_recheck) return known.Path;

        string? found = null;
        try { found = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, ".icon.*", SearchOption.TopDirectoryOnly).FirstOrDefault() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        s_folders[folder] = (found, DateTime.UtcNow);
        return found;
    }

    /// <summary>The texture for a file path or an http(s) address, or null until it has arrived or when it cannot be had.</summary>
    public static Texture2D? Get(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;

        bool isUrl = key.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || key.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        string cacheKey = isUrl ? key : key + "|" + StampOf(key);
        if (!s_entries.TryGetValue(cacheKey, out Entry? entry))
        {
            if (!isUrl) Drop(k => k.StartsWith(key + "|", StringComparison.Ordinal));
            if (s_entries.Count >= MaxEntries) DropLeastUsed();
            entry = new Entry { Pending = isUrl ? Download(key) : Task.FromResult(ReadFile(key)) };
            s_entries[cacheKey] = entry;
        }
        entry.LastUsed = ++s_uses;
        if (entry.Texture.IsValid()) return entry.Texture;
        if (entry.Failed || entry.Pending is not { IsCompleted: true } pending) return null;

        // Decoding makes a texture, so it happens here on the UI thread, not in the download.
        byte[]? bytes = pending.IsCompletedSuccessfully ? pending.Result : null;
        entry.Texture = bytes == null ? null : Decode(bytes);
        entry.Failed = !entry.Texture.IsValid();
        entry.Pending = null;
        return entry.Texture;
    }

    private static void Drop(Func<string, bool> which)
    {
        foreach (string key in s_entries.Keys.Where(which).ToList())
        {
            // A badge drawn this frame may still use it.
            if (s_entries[key].Texture is { } texture && texture.IsValid()) Graphics.DeferDispose(texture);
            s_entries.Remove(key);
        }
    }

    // A quarter of the entries go at once, so a long scroll through results does not evict on every new icon.
    private static void DropLeastUsed()
    {
        var oldest = s_entries.OrderBy(e => e.Value.LastUsed).Take(MaxEntries / 4).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        Drop(oldest.Contains);
    }

    // A file's time, read again at most every few seconds as the folders are.
    private static long StampOf(string path)
    {
        if (s_stamps.TryGetValue(path, out var known) && DateTime.UtcNow - known.At < s_recheck) return known.Stamp;
        long stamp = SafeStamp(path);
        s_stamps[path] = (stamp, DateTime.UtcNow);
        return stamp;
    }

    private static long SafeStamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static byte[]? ReadFile(string path)
    {
        try { return new FileInfo(path).Length <= MaxBytes ? File.ReadAllBytes(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Task<byte[]?> Download(string url) => Task.Run(async () =>
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using HttpResponseMessage response = await s_http.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            using var buffer = new MemoryStream();
            await GitHubClient.CopyLimitedAsync(response, buffer, MaxBytes, url, null, timeout.Token, CancellationToken.None);
            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or PackageException
            or UriFormatException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    });

    private static Texture2D? Decode(byte[] bytes)
    {
        try
        {
            using Aperture.Image image = Aperture.Image.Load(bytes, new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8, MaxPixels = MaxPixels });
            var texture = new Texture2D((uint)image.Width, (uint)image.Height);
            texture.SetData<byte>(image.RootFrame.Pixels.ToArray());
            return texture;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
