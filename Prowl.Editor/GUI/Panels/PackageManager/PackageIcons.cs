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

    private sealed class Entry
    {
        public Task<byte[]?>? Pending;
        public Texture2D? Texture;
        public bool Failed;
    }

    private static readonly Dictionary<string, Entry> s_entries = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (string? Path, DateTime At)> s_folders = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<HttpClient> s_http = new(() => PackageHttp.Create());

    /// <summary>The icon file in a package folder, or null. Looked up at most every few seconds.</summary>
    public static string? OnDisk(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        if (s_folders.TryGetValue(folder, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromSeconds(5)) return known.Path;

        string? found = null;
        try { found = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, ".icon.*", SearchOption.TopDirectoryOnly).FirstOrDefault() : null; }
        catch (IOException) { }
        s_folders[folder] = (found, DateTime.UtcNow);
        return found;
    }

    /// <summary>The texture for a file path or an http(s) address, or null until it has arrived or when it cannot be had.</summary>
    public static Texture2D? Get(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;

        bool isUrl = key.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || key.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        string cacheKey = isUrl ? key : key + "|" + SafeStamp(key);
        if (!s_entries.TryGetValue(cacheKey, out Entry? entry))
        {
            entry = new Entry { Pending = isUrl ? Download(key) : Task.FromResult(ReadFile(key)) };
            s_entries[cacheKey] = entry;
        }
        if (entry.Texture.IsValid()) return entry.Texture;
        if (entry.Failed || entry.Pending is not { IsCompleted: true } pending) return null;

        // Decoding makes a texture, so it happens here on the UI thread, not in the download.
        byte[]? bytes = pending.IsCompletedSuccessfully ? pending.Result : null;
        entry.Texture = bytes == null ? null : Decode(bytes);
        entry.Failed = !entry.Texture.IsValid();
        entry.Pending = null;
        return entry.Texture;
    }

    private static long SafeStamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path).Ticks; }
        catch (IOException) { return 0; }
    }

    private static byte[]? ReadFile(string path)
    {
        try { return new FileInfo(path).Length <= MaxBytes ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
    }

    private static Task<byte[]?> Download(string url) => Task.Run(async () =>
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using HttpResponseMessage response = await s_http.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes) return null;
            await using Stream body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            await body.CopyToAsync(buffer, timeout.Token);
            return buffer.Length <= MaxBytes ? buffer.ToArray() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    });

    private static Texture2D? Decode(byte[] bytes)
    {
        try
        {
            using Aperture.Image image = Aperture.Image.Load(bytes, new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8 });
            var texture = new Texture2D((uint)image.Width, (uint)image.Height);
            texture.SetData<byte>(image.RootFrame.Pixels.ToArray());
            return texture;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
