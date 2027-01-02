using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Prowl.Editor;

/// <summary> Types of file system changes that the asset watcher can detect. </summary>
public enum FileEventType { Created, Modified, Deleted, Renamed }

/// <summary> Represents a single file system change detected by the asset watcher. </summary>
public struct FileEvent
{
    /// <summary> The kind of file system change. </summary>
    public FileEventType Type;
    /// <summary> The full path of the affected file. </summary>
    public string Path;
    /// <summary> The previous path of the file, only set when Type is Renamed. </summary>
    public string? OldPath; // For renames
}

/// <summary>
/// Watches the Assets/ directory for file changes using FileSystemWatcher.
/// Debounces and coalesces events for processing on the main thread.
/// </summary>
public sealed class AssetWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly HashSet<FileSystemWatcher> _dead = [];
    private Func<IEnumerable<string>> _roots = () => [];
    private readonly Lock _lock = new();
    private readonly List<FileEvent> _pendingEvents = [];
    private DateTime _lastEventTime = DateTime.MinValue;
    private const double DebounceMs = 300;

    /// <summary> Creates a FileSystemWatcher on each existing root and begins monitoring for file changes. </summary>
    public void Start(params string[] roots) => Start(() => roots);

    /// <summary> Like <see cref="Start(string[])"/>, with the roots asked for again each time <see cref="WatchNewRoots"/> runs. </summary>
    public void Start(Func<IEnumerable<string>> roots)
    {
        // Dispose any existing watchers before creating new ones
        Stop();
        _roots = roots;
        WatchNewRoots();
    }

    // A root deleted since it was watched gets a new watcher, since the old one stopped with its folder.
    public void WatchNewRoots()
    {
        string[] roots = [.. _roots()];
        foreach (FileSystemWatcher dead in _watchers.Where(w => IsDead(w) || !Directory.Exists(w.Path) || !roots.Contains(w.Path)).ToList())
        {
            dead.Dispose();
            _watchers.Remove(dead);
            lock (_lock) _dead.Remove(dead);
        }

        foreach (string root in roots)
        {
            if (!Directory.Exists(root) || _watchers.Any(w => w.Path == root)) continue;

            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                             | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                             | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024, // 64KB buffer to reduce overflow risk
            };

            watcher.Created += (_, e) => QueueEvent(FileEventType.Created, e.FullPath);
            watcher.Changed += (_, e) => QueueEvent(FileEventType.Modified, e.FullPath);
            watcher.Deleted += (_, e) => QueueEvent(FileEventType.Deleted, e.FullPath);
            watcher.Renamed += (_, e) => QueueEvent(FileEventType.Renamed, e.FullPath, e.OldFullPath);
            watcher.Error += (_, e) =>
            {
                // Anything but an overflow (the folder deleted or moved, say) stops the watcher for good.
                if (e.GetException() is not InternalBufferOverflowException)
                {
                    lock (_lock) _dead.Add(watcher);
                    return;
                }
                Runtime.Debug.LogError($"AssetWatcher buffer overflow some file changes may have been missed. Consider reimporting. Error: {e.GetException().Message}");
            };

            // Enable after all handlers attached
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
    }

    /// <summary> Stops monitoring and disposes the underlying FileSystemWatchers. </summary>
    public void Stop()
    {
        foreach (FileSystemWatcher watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
        lock (_lock) _dead.Clear();
    }

    private bool IsDead(FileSystemWatcher watcher)
    {
        lock (_lock) return _dead.Contains(watcher);
    }

    internal void QueueEvent(FileEventType type, string path, string? oldPath = null)
    {
        lock (_lock)
        {
            _pendingEvents.Add(new FileEvent { Type = type, Path = path, OldPath = oldPath });
            _lastEventTime = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Called on the main thread each frame. Returns debounced, coalesced events.
    /// </summary>
    /// <param name="force">Skip the debounce wait and return whatever is queued right now. For callers
    /// that must not run against stale state (starting a build, regaining focus) and would otherwise
    /// race the debounce window.</param>
    public List<FileEvent> DrainEvents(bool force = false)
    {
        lock (_lock)
        {
            if (_pendingEvents.Count == 0) return [];

            // Wait for debounce period
            if (!force && (DateTime.UtcNow - _lastEventTime).TotalMilliseconds < DebounceMs)
                return [];

            // Coalesce: for each path, determine the net effect.
            // Renames are special they track OldPath.
            // For everything else, we just care about the final state:
            //   - If a Delete was the last event, it's deleted.
            //   - If Created or Modified was last, it needs import/reimport.
            //   - Created+Deleted cancels out.
            var coalesced = new Dictionary<string, FileEvent>(StringComparer.OrdinalIgnoreCase);

            foreach (FileEvent evt in _pendingEvents)
            {
                // Renames always win they're the most specific
                if (evt.Type == FileEventType.Renamed)
                {
                    // A file renamed more than once counts as renamed from its first path
                    FileEvent renamed = evt;
                    if (evt.OldPath != null && coalesced.Remove(evt.OldPath, out FileEvent before) && before.Type == FileEventType.Renamed)
                        renamed.OldPath = before.OldPath;
                    if (renamed.OldPath == renamed.Path)
                        renamed = new FileEvent { Type = FileEventType.Modified, Path = renamed.Path };
                    coalesced[evt.Path] = renamed;
                    continue;
                }

                if (coalesced.TryGetValue(evt.Path, out FileEvent existing))
                {
                    // Created + Deleted = cancel out entirely
                    if (existing.Type == FileEventType.Created && evt.Type == FileEventType.Deleted)
                    {
                        coalesced.Remove(evt.Path);
                        continue;
                    }

                    // Any event followed by Delete = Delete
                    if (evt.Type == FileEventType.Deleted)
                    {
                        // Its first path is gone too
                        if (existing is { Type: FileEventType.Renamed, OldPath: { } first })
                            coalesced.TryAdd(first, new FileEvent { Type = FileEventType.Deleted, Path = first });
                        coalesced[evt.Path] = evt;
                        continue;
                    }

                    // Created + Modified = still Created (creation includes the content)
                    if (existing.Type == FileEventType.Created && evt.Type == FileEventType.Modified)
                        continue;

                    // Multiple Modified = single Modified
                    if (existing.Type == FileEventType.Modified && evt.Type == FileEventType.Modified)
                        continue;

                    // Rename + Modified = keep the Rename (it already implies the file's presence and
                    // content). Letting the Modify win would drop OldPath and mint a duplicate GUID.
                    if (existing.Type == FileEventType.Renamed && evt.Type == FileEventType.Modified)
                        continue;

                    // Deleted + Created = Modified, so deleting it again still counts
                    if (existing.Type == FileEventType.Deleted && evt.Type == FileEventType.Created)
                    {
                        coalesced[evt.Path] = evt with { Type = FileEventType.Modified };
                        continue;
                    }

                    // Everything else: latest wins
                    coalesced[evt.Path] = evt;
                }
                else
                {
                    coalesced[evt.Path] = evt;
                }
            }

            _pendingEvents.Clear();
            return [.. coalesced.Values];
        }
    }

    /// <summary> Stops the watcher and releases all resources. </summary>
    public void Dispose()
    {
        Stop();
    }
}
