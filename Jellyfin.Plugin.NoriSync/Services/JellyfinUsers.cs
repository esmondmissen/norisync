using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Every user on the server, on Jellyfin 10.11 and 12 alike: 10.11 lists them as the
/// <c>IUserManager.Users</c> property, 12 as <c>GetUsers()</c>. Built against 10.11, a direct
/// <c>Users</c> read throws <see cref="MissingMethodException"/> on a 12 server (the whole route
/// answered 500), so the member is found once, by reflection.
/// </summary>
internal static class JellyfinUsers
{
    private static readonly Func<object, IEnumerable<User>> ListFromUserManager = Resolve(typeof(IUserManager));

    /// <summary>
    /// Lists every user.
    /// </summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <returns>The users.</returns>
    public static IEnumerable<User> All(IUserManager userManager)
    {
        ArgumentNullException.ThrowIfNull(userManager);
        return ListFromUserManager(userManager);
    }

    /// <summary>
    /// How to list users on <paramref name="userManagerType"/>: its <c>GetUsers()</c> method,
    /// else its <c>Users</c> property.
    /// </summary>
    /// <param name="userManagerType">The user manager's interface.</param>
    /// <returns>The listing.</returns>
    /// <exception cref="MissingMemberException">When the type has neither.</exception>
    internal static Func<object, IEnumerable<User>> Resolve(Type userManagerType)
    {
        ArgumentNullException.ThrowIfNull(userManagerType);
        var method = userManagerType.GetMethod("GetUsers", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
        if (method != null && typeof(IEnumerable<User>).IsAssignableFrom(method.ReturnType))
        {
            return manager => (IEnumerable<User>?)method.Invoke(manager, null) ?? Enumerable.Empty<User>();
        }

        var property = userManagerType.GetProperty("Users", BindingFlags.Public | BindingFlags.Instance);
        if (property != null && typeof(IEnumerable<User>).IsAssignableFrom(property.PropertyType))
        {
            return manager => (IEnumerable<User>?)property.GetValue(manager) ?? Enumerable.Empty<User>();
        }

        return _ => throw new MissingMemberException(userManagerType.FullName, "GetUsers");
    }
}
