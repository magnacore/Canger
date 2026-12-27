// SPDX-License-Identifier: GPL-3.0-or-later
using Canger.Core.FileSystem;
using Canger.Core.Model;
using Canger.Tui.Rendering;
using Canger.Ui.Styling;
using Canger.Ui.Views;
using Canger.Ui.Widgets;
using Canger.Vcs;

namespace Canger.Ui.Tests;

/// <summary>
/// Which subdirectories are searched for a repository, which on a cold disk is a read of each.
/// </summary>
/// <remarks>
/// Drawn through the real view, because the defect was in who asked: three places each went over
/// the whole listing, so a folder of five hundred cost five hundred reads for forty rows. A test
/// that handed the right rows to the right method could not have seen it.
/// </remarks>
public sealed class ListedRepositoriesTests : IDisposable
{
    private const int Height = 10;
    private const int Subdirectories = 60;

    private readonly string _root = Directory.CreateTempSubdirectory("canger-listed-").FullName;
    private readonly VcsService _vcs = new();
    private readonly MillerView _view;
    private readonly ScreenBuffer _screen = new(90, Height);
    private readonly ListedRepositories _listed = new();

    public ListedRepositoriesTests()
    {
        for (int i = 0; i < Subdirectories; i++)
        {
            Directory.CreateDirectory(Child(i));
        }

        // The directory under the cursor has subdirectories of its own, for the preview column.
        for (int i = 0; i < 5; i++)
        {
            Directory.CreateDirectory(Path.Join(Child(0), $"inner{i}"));
        }

        _view = new MillerView(new DefaultColorScheme()) { Vcs = _vcs };
    }

    public void Dispose()
    {
        _vcs.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string Child(int i) => Path.Join(_root, $"d{i:D2}");

    private int SettledChildren() =>
        Enumerable.Range(0, Subdirectories).Count(i => _vcs.IsSettled(Child(i)));

    private void Frame(Tab tab)
    {
        _view.Render(_screen, new Rect(0, 0, 90, Height), tab);
        _listed.Request(_vcs, _view.MainColumn!);
    }

    [Fact]
    public void OnlyTheRowsOnScreenAreSearched()
    {
        Tab tab = new(new DirectoryCache(LocalFileSystem.Instance), _root);

        Frame(tab);

        Assert.True(SpinWait.SpinUntil(() => SettledChildren() >= Height, 10_000));

        // Room for the ones that should not have been asked about to turn up as well. They are
        // taken newest first, so asking about one more and waiting for it is not enough.
        Thread.Sleep(100);
        Assert.Equal(Height, SettledChildren());
        Assert.False(_vcs.IsSettled(Path.Join(Child(0), "inner0")),
                     "a row of the preview column was searched");
    }

    [Fact]
    public void RowsScrolledToAreSearchedThen()
    {
        Tab tab = new(new DirectoryCache(LocalFileSystem.Instance), _root);
        Frame(tab);

        tab.MoveCursor(Subdirectories - 1);
        Frame(tab);

        Assert.True(SpinWait.SpinUntil(() => _vcs.IsSettled(Child(Subdirectories - 1)), 10_000));
        Assert.False(_vcs.IsSettled(Child(Subdirectories / 2)));
    }

    [Fact]
    public void ARepositoryFoundInTheBackgroundHasItsStatusRead()
    {
        // Two steps now, finding it and then reading it, and the second has to follow the first
        // on a later frame. Ticked off too early, the row would never get its mark.
        VcsProcess.Run("git", Child(3), "init", "-q", "-b", "main", ".");
        Assert.SkipUnless(Directory.Exists(Path.Join(Child(3), ".git")), "git is not installed");
        Tab tab = new(new DirectoryCache(LocalFileSystem.Instance), _root);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            Frame(tab);
            return _vcs.Known(Child(3)) is { IsLoaded: true };
        }, 10_000));
    }

    [Fact]
    public void ADirectoryIsNotPreviewedWhenDirectoryPreviewsAreOff()
    {
        // `preview_directories false` was ignored: the folder was read and drawn all the same.
        DirectoryCache cache = new(LocalFileSystem.Instance);
        Tab tab = new(cache, _root);
        _view.PreviewDirectories = false;

        // Twice each way: the preview column gets its width a frame after there is something to
        // put in it, so one frame shows nothing whatever the setting says.
        Frame(tab);
        Frame(tab);

        Assert.False(cache.Get(Child(0)).IsLoaded);
        Assert.DoesNotContain(Enumerable.Range(0, Height),
                              r => _screen.TextAt(r).Contains("inner", StringComparison.Ordinal));

        _view.PreviewDirectories = true;
        _screen.Clear();
        Frame(tab);
        Frame(tab);
        Assert.Contains(Enumerable.Range(0, Height),
                        r => _screen.TextAt(r).Contains("inner", StringComparison.Ordinal));
    }
}
