#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;

using IFSEngine.Model;

using WpfDisplay.Properties;

namespace WpfDisplay.Models;

/// <summary>
/// The transforms the user marked as favorite.
/// Saved in the user settings and identified by name.
/// </summary>
internal static class TransformFavorites
{
    private static readonly HashSet<string> _names = Load();

    public static bool IsFavorite(TransformPlugin transform) => _names.Contains(transform.Name);

    public static void SetFavorite(string transformName, bool isFavorite)
    {
        if (isFavorite)
            _names.Add(transformName);
        else
            _names.Remove(transformName);

        Settings.Default.FavoriteTransforms = [.. _names];
        Settings.Default.Save();
    }

    private static HashSet<string> Load()
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        StringCollection storedNames = Settings.Default.FavoriteTransforms;
        if (storedNames is not null)
        {
            foreach (object? storedName in storedNames)
            {
                if (storedName is string name)
                    names.Add(name);
            }
        }
        return names;
    }
}
