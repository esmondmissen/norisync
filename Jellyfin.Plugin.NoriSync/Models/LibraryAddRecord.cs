using System;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// The latest change to whether an album or song is in a user's Nori library — the albums and
/// songs they added from a library set to show only what they add.
/// </summary>
/// <param name="ItemId">The album or audio item.</param>
/// <param name="IsTrack">Whether the item is a song; an album otherwise.</param>
/// <param name="Added">Whether it is in the library after this change.</param>
/// <param name="At">When the change was made, in Unix milliseconds on the client's clock, moved
/// past any change it had seen (the server's clock when the client's ran more than 24 h ahead);
/// the newest change of an item wins.</param>
/// <param name="DeviceId">The device that made it.</param>
public sealed record LibraryAddRecord(Guid ItemId, bool IsTrack, bool Added, long At, string DeviceId);
