// SPDX-License-Identifier: GPL-3.0-or-later
namespace Canger.Vcs.Tests;

/// <summary>Finding out which repository a directory belongs to, without making anybody wait.</summary>
public sealed class LookupTests : IDisposable
{
    private readonly string _root =
        Directory.CreateTempSubdirectory("canger-lookup-").FullName;

    public LookupTests()
    {
        // The marker is all that is looked for, so git itself is not needed.
        Directory.CreateDirectory(Path.Join(_root, "repo", ".git"));
        Directory.CreateDirectory(Path.Join(_root, "repo", "src"));
        Directory.CreateDirectory(Path.Join(_root, "plain"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheFirstAskingAnswersNothingAndFindsOutInTheBackground()
    {
        int updates = 0;
        using VcsService vcs = new(() => Interlocked.Increment(ref updates));
        string source = Path.Join(_root, "repo", "src");

        Assert.Null(vcs.Lookup(source));

        // Asked for a redraw, because there is now something to draw.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref updates) == 1, 10_000));
        Assert.Equal(Path.Join(_root, "repo"), vcs.Lookup(source)?.Root);
        Assert.Same(vcs.Lookup(source), vcs.Known(source));
    }

    [Fact]
    public void FindingNoneIsRememberedToo()
    {
        using VcsService vcs = new();
        string plain = Path.Join(_root, "plain");

        Assert.False(vcs.IsSettled(plain));
        vcs.Lookup(plain);

        Assert.True(SpinWait.SpinUntil(() => vcs.IsSettled(plain), 10_000));
        Assert.Null(vcs.Lookup(plain));
    }

    [Fact]
    public void AskingWhatIsKnownFindsNothingOut()
    {
        using VcsService vcs = new();

        Assert.Null(vcs.Known(Path.Join(_root, "repo")));

        Assert.False(vcs.IsSettled(Path.Join(_root, "repo")));
    }

    [Fact]
    public void ACommandStillGetsItsAnswerAtOnce()
    {
        using VcsService vcs = new();

        Assert.Equal(Path.Join(_root, "repo"),
                     vcs.RepositoryFor(Path.Join(_root, "repo", "src"))?.Root);
    }
}
