using System.Collections.Generic;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// A page of a user's library-add feed.
/// </summary>
/// <param name="Changes">The changes, oldest sequence first.</param>
/// <param name="NextSince">The cursor to pass as <c>since</c> for the next page.</param>
/// <param name="HasMore">Whether more changes were waiting past this page.</param>
public sealed record LibraryAddPage(IReadOnlyList<LibraryAddRecord> Changes, long NextSince, bool HasMore);
