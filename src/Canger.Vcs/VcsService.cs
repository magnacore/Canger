// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Canger.Vcs.Backends;

namespace Canger.Vcs;

/// <summary>
/// Finds repositories and keeps their status up to date, off the drawing path.
/// </summary>
/// <remarks>
/// <para>
/// Asking git for a status can take anything from a millisecond to several seconds depending on
/// the size of the tree and how warm the cache is. None of that can happen while a frame is being
/// drawn, so a request is queued and a single worker answers it; the listing shows whatever was
/// last known and is redrawn when a fresh answer arrives.
/// </para>
/// <para>
/// One worker rather than many on purpose. Several git processes over the same repository
/// contend for the same index lock and end up slower than one, and the queue keeps the most
/// recently asked-for directory at the front, which is the one the user is looking at.
/// </para>
/// </remarks>
/// <param name="onUpdated">Called when a repository's status changes, so the caller can redraw.</param>
public sealed class VcsService(Action? onUpdated = null) : IDisposable
{
    /// <summary>How long a repository's status is trusted before it is read again.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Called on the searching thread before each directory is looked into, to let more urgent
    /// reading go first.
    /// </summary>
    /// <remarks>It may block, and is given a token that ends the wait when shutting down.</remarks>
    public Action<CancellationToken>? BeforeLookup { get; init; }

    /// <summary>Which backends are enabled, by name.</summary>
    public HashSet<string> EnabledBackends { get; } = new(StringComparer.Ordinal) { "git" };

    /// <summary>Every backend Canger knows about.</summary>
    public static IReadOnlyList<IVcsBackend> AllBackends { get; } =
    [
        new GitBackend(),
        new MercurialBackend(),
        new SubversionBackend(),
        new BazaarBackend(),
    ];

    private readonly ConcurrentDictionary<string, VcsRepository?> _byDirectory =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, VcsRepository> _byRoot =
        new(StringComparer.Ordinal);

    private readonly Channel<VcsRepository> _queue =
        Channel.CreateUnbounded<VcsRepository>(new UnboundedChannelOptions
        {
            SingleReader = true,
        });

    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _worker;

    /// <summary>
    /// The repository a directory belongs to, if any.
    /// </summary>
    /// <param name="directory">The directory.</param>
    /// <returns>The repository, or <see langword="null"/> when it is not under one.</returns>
    /// <remarks>
    /// The answer is remembered per directory, including the negative one: walking up to the root
    /// looking for a marker directory is a handful of filesystem calls, and it would otherwise
    /// happen for every entry of every listing. Those calls are made here and now, so this is for
    /// a command that needs the answer to go on; anything drawing asks <see cref="Lookup"/>.
    /// </remarks>
    public VcsRepository? RepositoryFor(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        return _byDirectory.GetOrAdd(directory, Find);
    }

    /// <summary>The repository a directory is already known to belong to. Never reads the disk.</summary>
    /// <param name="directory">The directory.</param>
    /// <returns>The repository, or <see langword="null"/> when none is known of.</returns>
    public VcsRepository? Known(string directory) => _byDirectory.GetValueOrDefault(directory);

    /// <summary>Whether it has been settled which repository, if any, a directory belongs to.</summary>
    /// <param name="directory">The directory.</param>
    /// <returns><see langword="true"/> when <see cref="Known"/> is the last word.</returns>
    public bool IsSettled(string directory) => _byDirectory.ContainsKey(directory);

    /// <summary>
    /// The repository a directory belongs to, found out in the background when it is not known.
    /// </summary>
    /// <param name="directory">The directory.</param>
    /// <returns>The repository, or <see langword="null"/> when there is none or not yet.</returns>
    /// <remarks>
    /// On a cold disk looking for a marker inside a directory is a read of that directory, and
    /// a listing has many. Finding one asks for a redraw; finding nothing does not, since nothing
    /// is what is on screen already.
    /// </remarks>
    public VcsRepository? Lookup(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        if (_byDirectory.TryGetValue(directory, out VcsRepository? known))
        {
            return known;
        }

        lock (_lookups)
        {
            // Asked about again means still on screen, so it goes back to the front.
            bool waiting = _lookups.Remove(directory);
            _lookups.Add(directory);

            if (!waiting)
            {
                if (_lookups.Count > MaximumLookups)
                {
                    _lookups.RemoveAt(0);
                }

                _lookupAdded.Release();
            }

            if (!_lookingUp)
            {
                _lookingUp = true;

                // A thread rather than a task: it blocks for as long as the disk does, and must
                // not hold one of the pool's threads, nor the program open, while it does.
                new Thread(LookUp) { IsBackground = true, Name = "canger-vcs-lookup" }.Start();
            }
        }

        return null;
    }

    /// <summary>Directories still to be looked into, the most recently asked about last.</summary>
    /// <remarks>
    /// Short, so what has scrolled away is forgotten rather than read. A row that comes back into
    /// view asks again.
    /// </remarks>
    private readonly List<string> _lookups = [];

    private const int MaximumLookups = 128;

    private readonly SemaphoreSlim _lookupAdded = new(0);
    private bool _lookingUp;

    private void LookUp()
    {
        try
        {
            while (true)
            {
                _lookupAdded.Wait(_shutdown.Token);
                BeforeLookup?.Invoke(_shutdown.Token);

                string directory;

                lock (_lookups)
                {
                    if (_lookups.Count == 0)
                    {
                        continue;
                    }

                    directory = _lookups[^1];
                    _lookups.RemoveAt(_lookups.Count - 1);
                }

                if (RepositoryFor(directory) is not null)
                {
                    onUpdated?.Invoke();
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// Asks for a directory's repository to be brought up to date.
    /// </summary>
    /// <param name="directory">The directory being shown.</param>
    /// <returns>
    /// The repository, whose status may still be the previous one, or <see langword="null"/> when
    /// there is none or it has not been found yet.
    /// </returns>
    public VcsRepository? Request(string directory)
    {
        if (Lookup(directory) is not { } repository)
        {
            return null;
        }

        if (IsStale(repository) && _queued.TryAdd(repository.Root, 0))
        {
            EnsureWorker();

            if (!_queue.Writer.TryWrite(repository))
            {
                _queued.TryRemove(repository.Root, out _);
            }
        }

        return repository;
    }

    /// <summary>Forgets everything, so the next request looks afresh.</summary>
    public void Reset()
    {
        _byDirectory.Clear();
        _byRoot.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();

        try
        {
            // A brief wait so a command that is mid-flight is not orphaned; not longer, because
            // quitting should never appear to hang.
            _worker?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (e is AggregateException or OperationCanceledException)
        {
            // Shutting down; nothing it could report now is worth acting on.
        }

        _shutdown.Dispose();
    }

    /// <summary>Whether a repository's status is old enough to be worth reading again.</summary>
    private bool IsStale(VcsRepository repository) =>
        repository.UpdatedAt is not { } updated ||
        DateTimeOffset.UtcNow - updated > RefreshInterval;

    /// <summary>Walks up from a directory looking for a repository marker.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
                     Justification = "A path that cannot be examined — a broken mount, a "
                                   + "permission denied — simply has no repository.")]
    private VcsRepository? Find(string directory)
    {
        try
        {
            DirectoryInfo current = new(directory);

            foreach (IVcsBackend backend in AllBackends)
            {
                if (!EnabledBackends.Contains(backend.Name))
                {
                    continue;
                }

                string marker = Path.Join(current.FullName, backend.MarkerDirectory);

                // A submodule's .git is a file rather than a directory, so both count.
                if (!Directory.Exists(marker) && !File.Exists(marker))
                {
                    continue;
                }

                // Interned by root, so every directory of one repository shares one object
                // and therefore one refresh.
                return _byRoot.GetOrAdd(current.FullName,
                                        root => new VcsRepository(root, backend));
            }

            // Whatever holds the parent holds this too. Asked rather than walked, so the
            // subdirectories of one listing look above it once between them and not once each.
            return current.Parent is { } parent ? RepositoryFor(parent.FullName) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void EnsureWorker() => _worker ??= Task.Run(WorkAsync, CancellationToken.None);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
                     Justification = "The worker must outlive any single repository's failure; "
                                   + "one unreadable repository cannot be allowed to stop status "
                                   + "updates for every other.")]
    private async Task WorkAsync()
    {
        try
        {
            await foreach (VcsRepository repository in
                           _queue.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    repository.Refresh();
                }
                catch (Exception)
                {
                    // Refresh already handles what it can; anything reaching here is beyond
                    // this repository's control.
                }
                finally
                {
                    // Removed after refreshing, not before, so a request arriving mid-refresh
                    // queues another pass rather than being dropped.
                    _queued.TryRemove(repository.Root, out _);
                }

                onUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
