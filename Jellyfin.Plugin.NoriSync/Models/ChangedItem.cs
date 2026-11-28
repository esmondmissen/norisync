using System;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// One item a change window touched, and how: the part of a change record <c>/changes</c> decides on.
/// </summary>
/// <param name="ItemId">The item.</param>
/// <param name="ItemType">The item's tracked type.</param>
/// <param name="ChangeType">What happened to it.</param>
public readonly record struct ChangedItem(Guid ItemId, TrackedItemType ItemType, ChangeType ChangeType);
