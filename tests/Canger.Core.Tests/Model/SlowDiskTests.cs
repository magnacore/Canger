// SPDX-License-Identifier: GPL-3.0-or-later
using Canger.Core.Model;
using Canger.TestSupport;

// The token would only cancel the test's own patience; every wait below has a limit already.
#pragma warning disable xUnit1051

namespace Canger.Core.Tests.Model;

/// <summary>
/// What the browser does while a disk is taking its time.
/// </summary>
/// <remarks>
/// The defect: selecting a folder on a USB disk the kernel was still scanning froze the interface
/// for half a minute, because the listing was read on the thread that draws. The slow disk here is
/// a gate a read waits at until the test opens it, and the reader is given no patience at all, so
/// nothing depends on how fast the machine running the tests happens to be.
/// </remarks>
public sealed class SlowDiskTests : IDisposable
{
    private readonly ManualResetEventSlim _gate = new(initialState: false);
    private readonly InMemoryFileSystem _fs = new InMemoryFileSystem()
        .AddFile("/disk/slow/a.txt")
        .AddFile("/disk/slow/b.txt")
        .AddFile("/disk/slow/c.txt")
        .AddFile("/disk/other/inside.txt")
        .AddFile("/disk/precious.txt");

    private readonly HashSet<string> _slow = new(StringComparer.Ordinal);
    private readonly DirectoryCache _cache;
    private readonly BackgroundReader _reader;
    private int _announced;
    private int _answered;

    public SlowDiskTests()
    {
        _fs.BeforeRead = path =>
        {
            bool held;

            lock (_slow)
            {
                held = _slow.Contains(path);
            }

            if (held)
            {
                _gate.Wait(TimeSpan.FromSeconds(3));
                Interlocked.Increment(ref _answered);
            }
        };

        _reader = new BackgroundReader(() => Interlocked.Increment(ref _announced))
        {
            FramePatience = TimeSpan.Zero,
            EntryPatience = TimeSpan.Zero,
        };

        _cache = new DirectoryCache(_fs);
    }

    public void Dispose()
    {
        _gate.Set();
        _reader.Dispose();
        _gate.Dispose();
    }

    private void HoldUp(params string[] paths)
    {
        lock (_slow)
        {
            _slow.UnionWith(paths);
        }
    }

    /// <summary>A tab in <c>/disk</c>, every listing so far read, and from here on a reader.</summary>
    private Tab TabInDisk()
    {
        Tab tab = new(_cache, "/disk");
        _cache.Reader = _reader;
        return tab;
    }

    private static void Eventually(Func<bool> condition, string what)
    {
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "never: " + what);
    }

    /// <summary>Lets the disk answer, and does what each frame does until the tab has caught up.</summary>
    private void Finish(Tab tab)
    {
        _gate.Set();
        Eventually(() =>
        {
            tab.Current.LoadIfOutdated();
            tab.Settle();
            return tab.Current.IsLoaded;
        }, "the listing arriving");
    }

    private static FsNode Entry(DirectoryNode directory, string name) =>
        directory.Entries.Single(e => e.Basename == name);

    [Fact]
    public void EnteringASlowDirectoryDoesNotWaitForIt()
    {
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();

        // Were this read here and now it would stand at the gate, which nobody has opened.
        Assert.True(tab.Enter("/disk/slow"));

        Assert.Equal("/disk/slow", tab.Path);
        Assert.False(tab.Current.IsLoaded);

        Finish(tab);
        Assert.Equal(3, tab.Current.Count);
        Assert.Equal("a.txt", tab.Selected?.Basename);
    }

    [Fact]
    public void NothingIsSelectedUntilTheListingArrives()
    {
        // The dangerous half. The tab's cursor is its own, and still held the file selected in
        // the directory just left: `dD` pressed at an empty screen would have deleted it.
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();
        tab.MoveCursorTo(Entry(tab.Current, "precious.txt"));
        Assert.Equal("precious.txt", tab.Selected?.Basename);

        tab.Enter("/disk/slow");

        Assert.Null(tab.Selected);
        Assert.Empty(tab.Selection);
    }

    [Fact]
    public void AnEntryAskedForOnTheWayInIsSelectedWhenItArrives()
    {
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();

        tab.Enter("/disk/slow", select: "/disk/slow/b.txt");
        Finish(tab);

        Assert.Equal("b.txt", tab.Selected?.Basename);
        Assert.Equal("b.txt", tab.Current.Selected?.Basename);
    }

    [Fact]
    public void GoingUpIntoASlowDirectorySelectsTheOneJustLeft()
    {
        HoldUp("/disk");
        _cache.Reader = _reader;
        // Not the first row, where the cursor would end up anyway.
        Tab tab = new(_cache, "/disk/slow");

        Assert.True(tab.GoUp());
        Assert.False(tab.Current.IsLoaded);

        Finish(tab);
        Assert.NotEqual("slow", tab.Current.Entries[0].Basename);
        Assert.Equal("slow", tab.Selected?.Basename);
    }

    [Fact]
    public void KeysPressedWhileWaitingDoNotLoseTheRowTheDirectoryWasLeftOn()
    {
        Tab tab = TabInDisk();
        tab.Enter("/disk/slow");
        Finish(tab);
        tab.MoveCursor(2);
        tab.Enter("/disk");
        Finish(tab);

        _gate.Reset();
        _cache.Get("/disk/slow").Unload();
        HoldUp("/disk/slow");

        tab.Enter("/disk/slow");
        tab.MoveCursor(1);
        tab.Activate();
        Finish(tab);

        Assert.Equal("c.txt", tab.Selected?.Basename);
    }

    [Fact]
    public void ABreadcrumbColumnThatArrivesLateStillPointsAtItsChild()
    {
        HoldUp("/disk");
        _cache.Reader = _reader;
        Tab tab = new(_cache, "/disk/slow");
        Finish(tab);

        DirectoryNode parent = _cache.Get("/disk");
        Eventually(() =>
        {
            tab.Settle();
            return parent.IsLoaded;
        }, "the parent arriving");

        Assert.Equal("slow", parent.Selected?.Basename);
    }

    [Fact]
    public void AnOutdatedListingStaysOnScreenWhileItIsReadAgain()
    {
        Tab tab = TabInDisk();
        HoldUp("/disk");
        _fs.AddFile("/disk/new.txt").Touch("/disk", DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.False(tab.Current.LoadIfOutdated());
        Assert.True(tab.Current.IsLoaded);
        Assert.Equal(3, tab.Current.Count);
        tab.MoveCursorTo(Entry(tab.Current, "precious.txt"));
        Entry(tab.Current, "precious.txt").IsMarked = true;

        _gate.Set();
        Eventually(() => tab.Current.LoadIfOutdated(), "the second reading");

        Assert.Equal(4, tab.Current.Count);
        Assert.Equal("precious.txt", tab.Selected?.Basename);
        Assert.True(Entry(tab.Current, "precious.txt").IsMarked);
    }

    [Fact]
    public void AChangeMadeWhileTheDirectoryIsBeingReadIsNoticed()
    {
        // The listing is stamped with the directory's time, and which time matters once reading
        // takes long enough for something to happen during it.
        DateTimeOffset before = DateTimeOffset.UtcNow.AddMinutes(-5);
        _fs.Touch("/disk/slow", before);
        Tab tab = TabInDisk();
        bool changed = false;

        Action<string>? gate = _fs.BeforeRead;
        _fs.BeforeRead = path =>
        {
            gate?.Invoke(path);

            if (path == "/disk/slow" && !changed)
            {
                changed = true;
                _fs.Touch("/disk/slow", before.AddMinutes(1));
            }
        };

        tab.Enter("/disk/slow");
        Finish(tab);

        Eventually(() => tab.Current.LoadIfOutdated(), "a second reading, for what the first missed");
    }

    [Fact]
    public void AnExplicitReloadIsNotUndoneByAnOlderReadingStillOnItsWay()
    {
        Tab tab = TabInDisk();
        int listed = _fs.ListCount;
        _fs.Touch("/disk", DateTimeOffset.UtcNow.AddMinutes(5));
        tab.Current.LoadIfOutdated();

        // Read to the end, but not yet taken up: it holds the directory as it was.
        Eventually(() => _fs.ListCount == listed + 1, "the older reading");

        _fs.AddFile("/disk/new.txt");
        tab.Current.Load(TestContext.Current.CancellationToken);
        Assert.Equal(4, tab.Current.Count);

        tab.Current.LoadIfOutdated();
        Assert.Equal(4, tab.Current.Count);
    }

    [Fact]
    public void ACountArrivesLaterAndIsReadOnce()
    {
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();
        DirectoryNode slow = _cache.Get("/disk/slow");

        Assert.Null(slow.EnsureCounted());
        Assert.Null(slow.EnsureCounted());

        _gate.Set();
        Eventually(() => slow.EnsureCounted() == 3, "the count");
        Assert.Equal(1, _fs.CountEntriesCount);
        Assert.Equal(3, slow.Size);
        Assert.NotNull(tab);
    }

    [Fact]
    public void DirectoriesTheCursorHasLeftBehindAreNeverRead()
    {
        // Holding `j` down a list of folders. Enough of them are held up to occupy every worker,
        // so the rest are still waiting their turn when the cursor has gone.
        string[] passed = [.. Enumerable.Range(0, 20).Select(i => $"/many/d{i:D2}")];

        foreach (string path in passed)
        {
            _fs.AddFile(path + "/inside.txt");
        }

        HoldUp(passed);
        _cache.Reader = _reader;

        foreach (string path in passed)
        {
            _reader.BeginFrame();
            _cache.Get(path).LoadIfOutdated();
            _reader.EndFrame();
        }

        _reader.EndFrame();
        int before = _fs.ListCount;

        DirectoryNode wanted = _cache.Get("/disk/other");
        _gate.Set();
        Eventually(() =>
        {
            wanted.LoadIfOutdated();
            return wanted.IsLoaded;
        }, "the directory the cursor stopped on");

        // The few already being read had to finish; the queue behind them did not have to start.
        Assert.InRange(_fs.ListCount - before, 1, 6);
    }

    [Fact]
    public void ADirectoryGivenUpOnIsReadWhenItIsLookedAtAgain()
    {
        HoldUp("/disk/slow");
        _cache.Reader = _reader;
        DirectoryNode slow = _cache.Get("/disk/slow");

        slow.LoadIfOutdated();
        _reader.EndFrame();
        _reader.EndFrame();

        _gate.Set();
        Eventually(() =>
        {
            slow.LoadIfOutdated();
            return slow.IsLoaded;
        }, "the listing, on the second visit");
        Assert.Equal(3, slow.Count);
    }

    [Fact]
    public void CountsWaitForAListingBeingWaitedFor()
    {
        // One disk, and it does one thing at a time: thirty-six counts read alongside the listing
        // the user is waiting for made it arrive later than it did before any of this.
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();
        tab.Enter("/disk/slow");
        DirectoryNode other = _cache.Get("/disk/other");

        other.EnsureCounted();
        Thread.Sleep(100);
        Assert.Equal(0, _fs.CountEntriesCount);

        Finish(tab);
        Eventually(() => other.EnsureCounted() == 1, "the count, once the listing is there");
    }

    [Fact]
    public void AListingGivenUpOnHoldsNothingUp()
    {
        // A share that has stopped answering never finishes. Once the user has moved on from it,
        // the rest has to carry on without it.
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();
        DirectoryNode other = _cache.Get("/disk/other");
        _cache.Get("/disk/slow").LoadIfOutdated();
        _reader.EndFrame();
        _reader.EndFrame();

        Eventually(() => other.EnsureCounted() == 1, "the count, with the listing still stuck");
        Assert.Equal(0, Volatile.Read(ref _answered));
        Assert.NotNull(tab);
    }

    [Fact]
    public void ALateReadingAsksForTheFrameThatWillShowIt()
    {
        HoldUp("/disk/slow");
        Tab tab = TabInDisk();
        tab.Enter("/disk/slow");
        Assert.Equal(0, Volatile.Read(ref _announced));

        _gate.Set();

        Eventually(() => Volatile.Read(ref _announced) == 1, "a redraw being asked for");
    }

    [Fact]
    public void AReadingThatArrivesInTimeAsksForNothing()
    {
        // On an ordinary disk every folder would otherwise be drawn twice.
        int announced = 0;
        using BackgroundReader patient = new(() => Interlocked.Increment(ref announced))
        {
            EntryPatience = TimeSpan.FromSeconds(10),
        };
        _cache.Reader = patient;

        Tab tab = new(_cache, "/disk/slow");

        Assert.True(tab.Current.IsLoaded);
        Assert.Equal("a.txt", tab.Selected?.Basename);
        Assert.Equal(0, Volatile.Read(ref announced));
    }

    [Fact]
    public void ADirectoryThatCannotBeReadSaysSoRatherThanWaitingForEver()
    {
        _fs.MakeInaccessible("/disk/slow");
        Tab tab = TabInDisk();

        tab.Enter("/disk/slow");
        Finish(tab);

        Assert.NotNull(tab.Current.LoadError);
    }
}
