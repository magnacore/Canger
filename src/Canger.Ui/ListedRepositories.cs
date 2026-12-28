// SPDX-License-Identifier: GPL-3.0-or-later
using Canger.Core.Model;
using Canger.Ui.Widgets;
using Canger.Vcs;

namespace Canger.Ui;

/// <summary>
/// Asks for the status of the repositories that appear as rows in the current listing.
/// </summary>
/// <remarks>
/// <para>
/// A repository is only drawn once its status has been read, and otherwise only the one the user
/// is standing in is ever read. Without this a listing of project directories — the one place a
/// mark per row is worth anything — shows none.
/// </para>
/// <para>
/// Only the rows on screen. Whether a subdirectory is a repository is a read of that
/// subdirectory, so asking about a whole listing of five hundred meant five hundred reads for the
/// forty that could be seen; the rest are asked about when they are scrolled to.
/// </para>
/// </remarks>
internal sealed class ListedRepositories
{
    private (string Path, int Revision) _listing;
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);

    /// <summary>Asks about whichever rows of a column have not been asked about.</summary>
    /// <param name="vcs">The service.</param>
    /// <param name="column">The column showing the current directory, already drawn.</param>
    public void Request(VcsService vcs, BrowserColumn column)
    {
        ArgumentNullException.ThrowIfNull(vcs);
        ArgumentNullException.ThrowIfNull(column);

        if (column.Directory is not { } directory)
        {
            return;
        }

        // Once per listing, not once per frame, or every repository on screen would have its
        // status read again every couple of seconds. The revision changes whenever the listing is
        // rebuilt, which is exactly when the answer could differ.
        if (_listing != (directory.Path, directory.Revision))
        {
            _listing = (directory.Path, directory.Revision);
            _asked.Clear();
        }

        foreach (FsNode entry in directory.Entries.Skip(column.ScrollPosition)
                                                  .Take(column.Bounds.Height))
        {
            if (!entry.IsDirectory || _asked.Contains(entry.Path))
            {
                continue;
            }

            // Looked at before asking. Settled only afterwards, the answer may have come in
            // between, and the row would be ticked off without its status ever being read.
            bool settled = vcs.IsSettled(entry.Path);

            vcs.Request(entry.Path);

            if (settled)
            {
                _asked.Add(entry.Path);
            }
        }
    }
}
