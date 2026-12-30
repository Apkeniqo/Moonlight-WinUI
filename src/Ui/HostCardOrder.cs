using System;
using System.Collections.Generic;

namespace MoonlightWinUI;

internal static class HostCardOrder
{
    internal static int Nearest(double x, double y, IReadOnlyList<(double X, double Y)> centers)
    {
        if (centers is null || centers.Count == 0 || double.IsNaN(x) || double.IsNaN(y)) return -1;

        var nearest = -1;
        var rowDistance = double.PositiveInfinity;
        for (var i = 0; i < centers.Count; i++)
        {
            var center = centers[i];
            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y)) continue;
            var distance = Math.Abs(center.Y - y);
            if (distance < rowDistance)
            {
                nearest = i;
                rowDistance = distance;
            }
        }
        if (nearest < 0) return -1;

        var rowY = centers[nearest].Y;
        var columnDistance = double.PositiveInfinity;
        for (var i = nearest; i < centers.Count && centers[i].Y == rowY; i++)
        {
            var distance = Math.Abs(centers[i].X - x);
            if (distance < columnDistance)
            {
                nearest = i;
                columnDistance = distance;
            }
        }
        return nearest;
    }

    internal static bool TryMove<T>(List<T> items, int from, int to, Func<List<T>, bool> save)
    {
        if (items is null || save is null || from < 0 || from >= items.Count || to < 0 || to >= items.Count || from == to) return false;
        var candidate = new List<T>(items);
        var moved = candidate[from];
        candidate.RemoveAt(from);
        candidate.Insert(to, moved);
        if (!save(candidate)) return false;
        items.RemoveAt(from);
        items.Insert(to, moved);
        return true;
    }
}
