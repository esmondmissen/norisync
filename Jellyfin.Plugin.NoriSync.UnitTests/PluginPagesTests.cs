using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// Tests for <see cref="Plugin.GetPages"/>: the dashboard serves a page from an embedded
/// resource, and one missing from the assembly only shows as a 404 when it's opened.
/// </summary>
public class PluginPagesTests
{
    [Fact]
    public void EveryPageIsEmbeddedInTheAssembly()
    {
        // GetPages reads no instance state; the constructor would open every database.
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        var resources = typeof(Plugin).Assembly.GetManifestResourceNames();

        var pages = plugin.GetPages().ToList();

        Assert.Equal(new[] { "NoriSync", "NoriSyncArtwork", "NoriSyncUsers" }, pages.Select(page => page.Name));
        Assert.All(pages, page => Assert.Contains(page.EmbeddedResourcePath, resources));
    }

    /// <summary>
    /// After a failed read of the approved songs, approving one must read the list again:
    /// built from nothing, the page showed that song as the only one approved. Should the list
    /// fail again, the song's row still offers Remove: it kept a dead Approve button.
    /// </summary>
    [Fact]
    public void ApprovingASongBeforeTheListWasReadReadsItAndKeepsItsRowUsable()
    {
        var setApproval = UsersPageFunction("setApproval", "renderApproved");

        var unread = setApproval[setApproval.IndexOf("if (!state.approved) {", System.StringComparison.Ordinal)..];
        unread = unread[..unread.IndexOf("return;", System.StringComparison.Ordinal)];
        Assert.Contains("state.approvals[idKey(id)] = isApproved;", unread);
        Assert.Contains("renderResults();", unread);
        Assert.Contains("loadApproved();", unread);
        Assert.DoesNotContain("state.approved || []", setApproval);

        Assert.Contains("state.approved ? {} : state.approvals", UsersPageFunction("renderResults", "explicitSongs"));
    }

    /// <summary>
    /// A list of users read while a switch was being saved may hold its old value: shown, it
    /// flipped the switch back though the server had taken the change.
    /// </summary>
    [Fact]
    public void AListReadAcrossASaveIsReadAgain()
    {
        var loadUsers = UsersPageFunction("loadUsers", "idKey");
        var rebuild = loadUsers.IndexOf("rows.textContent = '';", System.StringComparison.Ordinal);

        Assert.InRange(loadUsers.IndexOf("if (state.saving) { state.usersOwed = true; return; }", System.StringComparison.Ordinal), 0, rebuild);
        Assert.InRange(loadUsers.IndexOf("if (saves !== state.saves) { return loadUsers(); }", System.StringComparison.Ordinal), 0, rebuild);
        Assert.Contains("if (!state.saving && state.usersOwed) { loadUsers(); }", UsersPageFunction("accessSwitch", "userRow"));
    }

    /// <summary>
    /// A list dropped for a save that then fails is read again when no rows are on show:
    /// the page stayed on "Loading…" with no Try again.
    /// </summary>
    [Fact]
    public void AListOwedWithNoRowsOnShowIsReadAfterAFailedSave()
        => Assert.Contains("if (!state.saving && state.usersOwed && el('#NuUsers').hidden) { loadUsers(); }", UsersPageFunction("accessSwitch", "userRow"));

    /// <summary>
    /// Approving a song keeps the other rows: rebuilt, they lost a failed save's error and the
    /// keyboard focus, which disabling the button dropped as well.
    /// </summary>
    [Fact]
    public void ApprovingASongKeepsTheOtherRows()
    {
        Assert.Contains("showSongs(el('#NuApproved')", UsersPageFunction("renderApproved", "readItems"));
        Assert.Contains("showSongs(el('#NuResults')", UsersPageFunction("renderResults", "explicitSongs"));
        Assert.Contains("kept[rowKey(song)] || songRow(song)", UsersPageFunction("showSongs", "setApproval"));
        Assert.DoesNotContain(".disabled = true", UsersPageFunction("songRow", "rowKey"));
    }

    /// <summary>
    /// A list of approved songs on its way when one is approved is read again, not dropped:
    /// songs approved elsewhere stayed missing until the page was opened again.
    /// </summary>
    [Fact]
    public void AnApprovedListReadAcrossAnApprovalIsReadAgain()
        => Assert.Contains("if (state.approvedReading) { loadApproved(); }", UsersPageFunction("setApproval", "renderApproved"));

    /// <summary>
    /// The song search reads MusicBrainz's own apostrophes, quotes and hyphens as a keyboard
    /// types them: "don't" found no "Don’t Stop".
    /// </summary>
    [Fact]
    public void TheSongSearchFoldsTypographicPunctuation()
    {
        var searchable = UsersPageFunction("searchable", "search");
        foreach (var character in new[] { @"\u2018", @"\u2019", @"\u201c", @"\u201d", @"\u2010-\u2015", @"\u2026" })
        {
            Assert.Contains(character, searchable);
        }
    }

    /// <summary>The users page's script from one function up to the next.</summary>
    private static string UsersPageFunction(string name, string next)
    {
        var assembly = typeof(Plugin).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("usersManager.html", System.StringComparison.Ordinal));
        using var reader = new System.IO.StreamReader(assembly.GetManifestResourceStream(resource)!);
        var page = reader.ReadToEnd();
        var start = page.IndexOf($"function {name}(", System.StringComparison.Ordinal);
        return page[start..page.IndexOf($"function {next}(", start, System.StringComparison.Ordinal)];
    }
}
