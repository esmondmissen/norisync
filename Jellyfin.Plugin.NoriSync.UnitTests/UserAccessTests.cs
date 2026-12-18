using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.NoriSync.Api;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// Tests for <see cref="UserAccessStore"/> and <see cref="UserAccessRules"/>: what an
/// administrator sets for another user in Nori, and what that user may then do.
/// </summary>
public sealed class UserAccessTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly UserAccessStore _store;

    public UserAccessTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norisync-useraccess-tests-" + Guid.NewGuid().ToString("N"));
        _store = new UserAccessStore(_tempDir, NullLogger.Instance);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Leave the temp dir on file-lock contention; nothing important leaks.
        }
    }

    [Fact]
    public void AnUpdateChangesOnlyTheFieldsItNames()
    {
        var user = Guid.NewGuid();
        _store.Update(user, allowExplicit: false, requestAlbums: true, requestSongs: null, Now);

        var record = _store.Update(user, allowExplicit: null, requestAlbums: null, requestSongs: false, Now);

        Assert.Equal(new UserAccessRecord(user, false, true, false), record);
        Assert.Null(_store.Get(Guid.NewGuid()));
    }

    [Fact]
    public void ASeedNeverOverwritesWhatAnAdministratorSet()
    {
        var user = Guid.NewGuid();
        _store.Update(user, allowExplicit: true, requestAlbums: null, requestSongs: null, Now);

        Assert.True(_store.SeedExplicit(user, false, Now));
        Assert.True(_store.Get(user)!.AllowExplicit);
    }

    [Fact]
    public void ASeedFillsAnUnsetExplicitSettingAndKeepsTheRest()
    {
        var user = Guid.NewGuid();
        _store.Update(user, allowExplicit: null, requestAlbums: true, requestSongs: null, Now);

        Assert.False(_store.SeedExplicit(user, false, Now));
        Assert.Equal(new UserAccessRecord(user, false, true, null), _store.Get(user));
    }

    [Fact]
    public void ApprovalsAreKeptOnceAndCanBeTakenBack()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var admin = Guid.NewGuid();

        Assert.True(_store.Approve(a, admin, Now));
        Assert.False(_store.Approve(a, admin, Now.AddMinutes(1)));
        Assert.True(_store.Approve(b, admin, Now.AddMinutes(2)));

        Assert.Equal(new[] { b, a }, _store.ApprovedTrackIds());
        Assert.True(_store.Unapprove(a));
        Assert.False(_store.Unapprove(a));
        Assert.Equal(new[] { b }, _store.ApprovedTrackIds());
    }

    [Fact]
    public void AnAdministratorMayDoEverythingWhateverIsStored()
    {
        var access = UserAccessRules.Effective(true, new UserAccessRecord(Guid.NewGuid(), false, false, false), jellyfinBlocksExplicit: true, requestsRequireAdmin: true);

        Assert.Equal(new UserAccess(true, true, true), access);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AUserWithNothingSetFollowsTheServersRequestDefault(bool requestsRequireAdmin, bool mayRequest)
    {
        var access = UserAccessRules.Effective(false, null, jellyfinBlocksExplicit: false, requestsRequireAdmin);

        Assert.Equal(new UserAccess(true, mayRequest, mayRequest), access);
    }

    [Fact]
    public void WhatWasSetForAUserOutranksTheDefaults()
    {
        var record = new UserAccessRecord(Guid.NewGuid(), true, true, false);

        var access = UserAccessRules.Effective(false, record, jellyfinBlocksExplicit: true, requestsRequireAdmin: true);

        Assert.Equal(new UserAccess(true, true, false), access);
    }

    [Theory]
    [InlineData("Explicit", true)]
    [InlineData(" explicit ", true)]
    [InlineData("Explicit Content", false)]
    [InlineData("Clean", false)]
    public void JellyfinsBlockIsReadAsTheSyncReadsTheTag(string tag, bool blocks)
    {
        Assert.Equal(blocks, UserAccessRules.BlocksExplicit(new[] { "Horror", tag }));
        Assert.False(UserAccessRules.BlocksExplicit(null));
    }

    [Fact]
    public void AUserJellyfinBlocksStaysBlockedOnceJellyfinsBlockIsTakenOff()
    {
        var jane = NewUser("jane");
        jane.SetPreference(PreferenceKind.BlockedTags, new[] { "Explicit" });

        Assert.False(UserAccessRules.For(jane, _store, requestsRequireAdmin: true, Now).AllowExplicit);

        jane.SetPreference(PreferenceKind.BlockedTags, Array.Empty<string>());

        Assert.False(UserAccessRules.For(jane, _store, requestsRequireAdmin: true, Now).AllowExplicit);
    }

    [Fact]
    public void AUserNobodyRestrictedIsNotWrittenToTheStore()
    {
        var user = NewUser("sam");

        Assert.True(UserAccessRules.For(user, _store, requestsRequireAdmin: true, Now).AllowExplicit);
        Assert.Empty(_store.GetAll());
    }

    [Fact]
    public void AnAdministratorIsNeverSeededOrRestricted()
    {
        var admin = NewUser("admin");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        admin.SetPreference(PreferenceKind.BlockedTags, new[] { "Explicit" });
        _store.Update(admin.Id, allowExplicit: false, requestAlbums: false, requestSongs: false, Now);

        Assert.Equal(new UserAccess(true, true, true), UserAccessRules.For(admin, _store, requestsRequireAdmin: true, Now));
    }

    [Fact]
    public void ThePushCarriesOnlyItsKind()
    {
        var user = Guid.NewGuid();

        var message = UserAccessController.PushMessage(user);

        Assert.Equal(UserAccessController.PushKind, message.Data!.Arguments["NoriSync"]);
        Assert.Single(message.Data.Arguments);
        Assert.Equal(user, message.Data.ControllingUserId);
    }

    [Fact]
    public void APicturesTagMovesWithThePictureAndIsNullWithoutOne()
    {
        var jane = NewUser("jane");
        Assert.Null(UserAccessController.ImageTag(jane));

        jane.ProfileImage = new ImageInfo("/config/users/jane.png") { LastModified = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc) };
        var first = UserAccessController.ImageTag(jane);
        jane.ProfileImage = new ImageInfo("/config/users/jane.png") { LastModified = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc) };

        Assert.NotNull(first);
        Assert.NotEqual(first, UserAccessController.ImageTag(jane));
    }

    private static User NewUser(string name) => new(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
}

/// <summary>
/// The user listing behind <c>GET /api/norisync/users</c> on both Jellyfin majors: a direct
/// <c>IUserManager.Users</c> read throws <see cref="MissingMethodException"/> on Jellyfin 12.
/// </summary>
public sealed class JellyfinUsersTests
{
    private static readonly User Jane = new("jane", "auth", "reset");

    private interface IUsersAsMethod
    {
        IEnumerable<User> GetUsers();
    }

    private interface IUsersAsProperty
    {
        IEnumerable<User> Users { get; }
    }

    [Fact]
    public void Jellyfin12sMethodIsUsed()
    {
        var list = JellyfinUsers.Resolve(typeof(IUsersAsMethod));

        Assert.Equal(new[] { Jane }, list(new MethodManager()));
    }

    [Fact]
    public void Jellyfin1011sPropertyIsUsed()
    {
        var list = JellyfinUsers.Resolve(typeof(IUsersAsProperty));

        Assert.Equal(new[] { Jane }, list(new PropertyManager()));
    }

    [Fact]
    public void TheBuiltAgainstInterfaceResolvesWithoutThrowing()
    {
        var list = JellyfinUsers.Resolve(typeof(MediaBrowser.Controller.Library.IUserManager));

        Assert.NotNull(list);
    }

    private sealed class MethodManager : IUsersAsMethod
    {
        public IEnumerable<User> GetUsers() => new[] { Jane };
    }

    private sealed class PropertyManager : IUsersAsProperty
    {
        public IEnumerable<User> Users => new[] { Jane };
    }
}
