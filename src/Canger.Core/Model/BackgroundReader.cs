// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Canger.Core.Model;

/// <summary>Which queue a read waits in.</summary>
public enum ReadLane
{
    /// <summary>A listing: what the user is waiting to see.</summary>
    Listing,

    /// <summary>
    /// Something that decorates a listing already on screen, such as an entry count. Holds off
    /// while a listing is being read.
    /// </summary>
    Detail,
}

/// <summary>
/// Reads directories away from the thread that draws and handles keys.
/// </summary>
/// <remarks>
/// <para>
/// A cold disk can take a tenth of a second over a single read, and a folder needs dozens. Done
/// while drawing, that froze the whole interface: measured on a 4 TB USB disk whose free-space
/// maps the kernel was still scanning after the mount, for the better part of half a minute.
/// </para>
/// <para>
/// The interface still waits a moment — <see cref="FramePatience"/>, or
/// <see cref="EntryPatience"/> on entering a directory. Anything on a solid-state disc or already
/// cached arrives within it, so nothing flickers and a command that enters a directory and then
/// looks at it finds it there. Only a disk that is slow in fact is ever seen to be slow.
/// </para>
/// <para>
/// A read nobody asked about during the last frame is abandoned, so running the cursor down a
/// list does not leave every folder passed over waiting its turn on the disk.
/// </para>
/// <para>
/// A disk with one head does one thing at a time, so counts read alongside a listing do not come
/// for free: they made the listing take half as long again. While somebody is waiting for a
/// listing, everything less wanted waits for it too.
/// </para>
/// <para>
/// Everything here is called from the interface's own thread. Only the work handed to
/// <see cref="Start{T}"/> runs elsewhere, so it must touch nothing the interface owns: it returns
/// what it read, and the caller puts that to use.
/// </para>
/// </remarks>
public sealed class BackgroundReader : IDisposable
{
    private readonly Action? _onCompleted;

    /// <summary>Prepares a reader. Its threads start with its first read.</summary>
    /// <param name="onCompleted">
    /// Called, on a worker thread, when a read finishes that the interface had stopped waiting
    /// for.
    /// </param>
    public BackgroundReader(Action? onCompleted = null)
    {
        _onCompleted = onCompleted;
        _listings = new Lane("canger-listing", yieldTo: null);
        _details = new Lane("canger-detail", yieldTo: _turn);
    }

    /// <summary>How long all the reads of one frame may hold it up between them.</summary>
    public TimeSpan FramePatience { get; init; } = TimeSpan.FromMilliseconds(30);

    /// <summary>How long entering a directory may wait for its listing.</summary>
    public TimeSpan EntryPatience { get; init; } = TimeSpan.FromMilliseconds(100);

    private readonly Turn _turn = new();
    private readonly Lane _listings;
    private readonly Lane _details;
    private readonly List<BackgroundRead> _outstanding = [];

    private long _patienceEndsAt;

    /// <summary>Allows this frame's reads their share of time.</summary>
    public void BeginFrame() => WaitAtMost(FramePatience);

    /// <summary>Allows reads made on entering a directory a little longer.</summary>
    public void BeginEntry() => WaitAtMost(EntryPatience);

    /// <summary>Abandons every read the frame just drawn had no use for.</summary>
    public void EndFrame()
    {
        for (int i = _outstanding.Count - 1; i >= 0; i--)
        {
            BackgroundRead read = _outstanding[i];

            if (!read.IsCompleted && read.WasWanted)
            {
                read.WasWanted = false;
                continue;
            }

            if (!read.IsCompleted)
            {
                read.Abandon();
            }

            _outstanding.RemoveAt(i);
        }
    }

    /// <summary>Starts a read.</summary>
    /// <typeparam name="T">What it produces.</typeparam>
    /// <param name="lane">Which queue it waits in.</param>
    /// <param name="work">The read. Runs on a worker thread.</param>
    /// <returns>The read, to be asked about with <see cref="Await"/>.</returns>
    public BackgroundRead<T> Start<T>(ReadLane lane, Func<CancellationToken, T> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        BackgroundRead<T> read = new(work, _onCompleted);
        _outstanding.Add(read);

        if (lane is ReadLane.Listing)
        {
            _turn.Take();
            read.Retired = _turn.GiveBack;
        }

        (lane is ReadLane.Listing ? _listings : _details).Add(read);

        return read;
    }

    /// <summary>
    /// Whether a read has finished, waiting for it if there is patience left to spend.
    /// </summary>
    /// <param name="read">The read.</param>
    /// <returns><see langword="true"/> when its result is there to be taken.</returns>
    /// <remarks>
    /// Waited for once only. A read that outlasted the patience it was given is merely looked at
    /// from then on, or a slow disk would cost every frame the whole allowance again.
    /// </remarks>
    public bool Await(BackgroundRead read)
    {
        ArgumentNullException.ThrowIfNull(read);

        read.WasWanted = true;

        return read.IsOverdue
            ? read.IsCompleted
            : read.WaitUntil(_patienceEndsAt);
    }

    /// <summary>
    /// Holds the calling thread until no listing is being waited for.
    /// </summary>
    /// <param name="cancellationToken">Gives up.</param>
    /// <remarks>
    /// For work that reads the same disk and belongs to somebody else, which is what looking for
    /// repositories is. Never called on the interface's thread.
    /// </remarks>
    public void YieldToListings(CancellationToken cancellationToken) =>
        _turn.WaitUntilFree(cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (BackgroundRead read in _outstanding)
        {
            read.Abandon();
        }

        _outstanding.Clear();
        _listings.Close();
        _details.Close();
    }

    private void WaitAtMost(TimeSpan patience) =>
        _patienceEndsAt = Environment.TickCount64 + (long)patience.TotalMilliseconds;

    /// <summary>Whether a listing somebody is waiting for has the disk.</summary>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
                     Justification = "Threads still winding down after the reader is disposed "
                                   + "may yet look at it, and it holds no handle to release.")]
    private sealed class Turn
    {
        private readonly ManualResetEventSlim _free = new(initialState: true);
        private readonly Lock _gate = new();
        private int _holders;

        public void Take()
        {
            lock (_gate)
            {
                _holders++;
                _free.Reset();
            }
        }

        public void GiveBack()
        {
            lock (_gate)
            {
                if (--_holders == 0)
                {
                    _free.Set();
                }
            }
        }

        public void WaitUntilFree(CancellationToken cancellationToken) =>
            _free.Wait(cancellationToken);
    }

    /// <summary>A queue and the threads that serve it.</summary>
    /// <remarks>
    /// Threads of its own rather than the shared pool's. These block for as long as a disk or a
    /// network share pleases, and a pool with a few of its threads stuck like that starts running
    /// everything else — previews, version control — late. Background threads, so one stuck on a
    /// share that has stopped answering cannot keep the program from exiting.
    /// </remarks>
    private sealed class Lane(string name, Turn? yieldTo)
    {
        /// <summary>Enough that one stuck read does not hold up the next.</summary>
        private const int Workers = 2;

        private readonly BlockingCollection<BackgroundRead> _queue = [];
        private bool _started;

        public void Add(BackgroundRead read)
        {
            if (!_started)
            {
                _started = true;

                for (int i = 0; i < Workers; i++)
                {
                    new Thread(Serve) { IsBackground = true, Name = name }.Start();
                }
            }

            _queue.Add(read);
        }

        public void Close() => _queue.CompleteAdding();

        private void Serve()
        {
            foreach (BackgroundRead read in _queue.GetConsumingEnumerable())
            {
                yieldTo?.WaitUntilFree(CancellationToken.None);
                read.Run();
            }
        }
    }
}

/// <summary>A read under way, or waiting to be.</summary>
public abstract class BackgroundRead
{
    /// <summary>Whether anything asked about it since the last frame ended.</summary>
    internal bool WasWanted { get; set; } = true;

    /// <summary>Called once, when nobody has to wait for it any longer.</summary>
    /// <remarks>
    /// On being given up on as much as on finishing. A listing stuck on a share that has stopped
    /// answering would otherwise hold everything else up for good.
    /// </remarks>
    internal Action? Retired { get; set; }

    private int _retired;

    private protected void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0)
        {
            Retired?.Invoke();
        }
    }

    /// <summary>Whether it has finished, one way or another.</summary>
    public abstract bool IsCompleted { get; }

    /// <summary>Whether it was given up on, so its result will never be used.</summary>
    public abstract bool IsAbandoned { get; }

    /// <summary>Whether the interface has already waited for it as long as it is going to.</summary>
    internal abstract bool IsOverdue { get; }

    /// <summary>Gives up on it. A read already running stops at the next entry.</summary>
    public abstract void Abandon();

    internal abstract void Run();

    internal abstract bool WaitUntil(long tickCount);
}

/// <summary>A read under way, and what it produced once it has finished.</summary>
/// <typeparam name="T">What it produces.</typeparam>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
                 Justification = "The source has no timer and no wait handle, so there is nothing "
                               + "to release, and a worker may still be reading its token.")]
public sealed class BackgroundRead<T> : BackgroundRead
{
    private readonly Func<CancellationToken, T> _work;
    private readonly Action? _onCompleted;
    private readonly CancellationTokenSource _abandoned = new();
    private readonly TaskCompletionSource<T> _outcome =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _overdue;

    internal BackgroundRead(Func<CancellationToken, T> work, Action? onCompleted)
    {
        _work = work;
        _onCompleted = onCompleted;
    }

    /// <inheritdoc />
    public override bool IsCompleted => _outcome.Task.IsCompleted;

    /// <inheritdoc />
    public override bool IsAbandoned => _abandoned.IsCancellationRequested;

    /// <inheritdoc />
    internal override bool IsOverdue => Volatile.Read(ref _overdue) != 0;

    /// <summary>What was read. Only once <see cref="IsCompleted"/> says so.</summary>
    /// <remarks>Whatever the read threw is thrown again here, on the interface's thread.</remarks>
    public T Result => _outcome.Task.GetAwaiter().GetResult();

    /// <inheritdoc />
    public override void Abandon()
    {
        _abandoned.Cancel();
        Retire();
    }

    /// <inheritdoc />
    internal override void Run()
    {
        if (IsAbandoned)
        {
            _outcome.TrySetCanceled();
            return;
        }

        try
        {
            _outcome.TrySetResult(_work(_abandoned.Token));
        }
        catch (OperationCanceledException)
        {
            _outcome.TrySetCanceled();
        }
#pragma warning disable CA1031 // Handed over to be thrown where the result is taken.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _outcome.TrySetException(e);
        }

        Retire();

        // Only when nobody is standing there waiting for it: announcing every read would draw a
        // second frame after each one that arrived in time for the first.
        if (IsOverdue && !IsAbandoned)
        {
            _onCompleted?.Invoke();
        }
    }

    /// <inheritdoc />
    internal override bool WaitUntil(long tickCount)
    {
        long left = Math.Max(tickCount - Environment.TickCount64, 0);

        if (Task.WaitAny([_outcome.Task], (int)left) == 0)
        {
            return true;
        }

        // Marked first and looked at again second. The worker does the two the other way round,
        // so whichever of them is later sees the other, and a read finishing at this very moment
        // is either taken here or announced there — never neither.
        Interlocked.Exchange(ref _overdue, 1);

        return IsCompleted;
    }
}
