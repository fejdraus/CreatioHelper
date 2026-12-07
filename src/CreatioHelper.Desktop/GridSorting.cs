using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace CreatioHelper;

internal static class GridSorting
{
    public static void Use<T>(DataGrid grid, Func<string, Comparison<T>?> comparisons, Action<Comparison<T>?> apply)
    {
        var buttons = new Dictionary<string, Button>(StringComparer.Ordinal);
        var captions = new Dictionary<string, string>(StringComparer.Ordinal);
        string? sortedBy = null;
        bool descending = false;

        foreach (var column in grid.Columns)
        {
            string path = column.SortMemberPath;
            if (string.IsNullOrEmpty(path) || column.Header is not string caption || comparisons(path) is null)
            {
                continue;
            }

            var button = new Button
            {
                Content = caption,
                Background = Brushes.Transparent,
                BorderThickness = default,
                Padding = default,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            string own = path;
            button.Click += (_, _) =>
            {
                var comparison = comparisons(own);
                if (comparison is null)
                {
                    return;
                }

                descending = string.Equals(sortedBy, own, StringComparison.Ordinal) && !descending;
                sortedBy = own;
                foreach (var pair in buttons)
                {
                    pair.Value.Content = pair.Key == own
                        ? captions[pair.Key] + (descending ? "  \u25BC" : "  \u25B2")
                        : captions[pair.Key];
                }

                apply(descending ? Reversed(comparison) : comparison);
            };

            buttons[path] = button;
            captions[path] = caption;
            column.Header = button;
        }

        grid.CanUserSortColumns = false;
    }

    private static Comparison<T> Reversed<T>(Comparison<T> comparison)
    {
        return (left, right) => comparison(right, left);
    }
}