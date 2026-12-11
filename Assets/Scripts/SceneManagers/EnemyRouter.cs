using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// INTENTIONAL: the app hang this demo exists to show off.
/// </summary>
/// <remarks>
/// <para>
/// On level up, every enemy re-plans its route to the player across a grid laid over the spawn
/// area, all of it on the main thread. Two mistakes a real game makes turn that into a hang of
/// several seconds: each enemy samples the obstacles again with a physics query per cell, and
/// the search keeps the cells it visited in a list, so every lookup scans it. The more enemies
/// are alive, the longer it takes, so each level up hangs for longer than the last.
/// </para>
/// <para>
/// Gated on <see cref="DemoConfiguration.HangOnLevelUp"/>, so Sentry's app-hang tracking has
/// something to catch. The routes go nowhere: the hang is the point. See CONTRIBUTING.md.
/// </para>
/// </remarks>
public static class EnemyRouter
{
    // Cells per side of the routing grid.
    private const int GridSide = 192;

    private const float DiagonalCost = 1.41421356f;

    public static void RerouteAll(Transform enemies, Bounds area, Vector2 target)
    {
        var stopwatch = Stopwatch.StartNew();
        var waypoints = 0;

        foreach (Transform enemy in enemies)
        {
            waypoints += PlanRoute(area, enemy.position, target).Count;
        }

        Debug.Log(
            $"EnemyRouter: rerouted {enemies.childCount} enemies ({waypoints} waypoints) "
                + $"in {stopwatch.ElapsedMilliseconds} ms"
        );
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<int> PlanRoute(Bounds area, Vector2 from, Vector2 to)
    {
        var blocked = SampleObstacles(area);
        var start = CellAt(area, from);
        var goal = CellAt(area, to);

        // The enemy's own collider and the player's would otherwise block both ends.
        blocked[start] = false;
        blocked[goal] = false;

        return FindPath(blocked, start, goal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool[] SampleObstacles(Bounds area)
    {
        var blocked = new bool[GridSide * GridSide];
        var cellSize = new Vector2(area.size.x / GridSide, area.size.y / GridSide);

        for (var y = 0; y < GridSide; y++)
        {
            for (var x = 0; x < GridSide; x++)
            {
                var point = new Vector2(
                    area.min.x + (x + 0.5f) * cellSize.x,
                    area.min.y + (y + 0.5f) * cellSize.y
                );
                blocked[y * GridSide + x] = Physics2D.OverlapPoint(point) != null;
            }
        }

        return blocked;
    }

    /// <summary>Dijkstra over the grid, eight neighbours per cell.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<int> FindPath(bool[] blocked, int start, int goal)
    {
        var cost = new float[blocked.Length];
        var cameFrom = new int[blocked.Length];
        for (var i = 0; i < cost.Length; i++)
        {
            cost[i] = float.MaxValue;
            cameFrom[i] = -1;
        }

        var open = new List<int> { start };
        var visited = new List<int>();
        cost[start] = 0;

        while (open.Count > 0)
        {
            var cell = PopCheapest(open, cost);
            if (cell == goal)
            {
                break;
            }

            visited.Add(cell);

            var cellX = cell % GridSide;
            var cellY = cell / GridSide;

            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    var x = cellX + dx;
                    var y = cellY + dy;
                    if ((dx == 0 && dy == 0) || x < 0 || y < 0 || x >= GridSide || y >= GridSide)
                    {
                        continue;
                    }

                    var neighbour = y * GridSide + x;
                    if (blocked[neighbour] || visited.Contains(neighbour))
                    {
                        continue;
                    }

                    var step = dx != 0 && dy != 0 ? DiagonalCost : 1f;
                    if (cost[cell] + step < cost[neighbour])
                    {
                        if (!open.Contains(neighbour))
                        {
                            open.Add(neighbour);
                        }

                        cost[neighbour] = cost[cell] + step;
                        cameFrom[neighbour] = cell;
                    }
                }
            }
        }

        var path = new List<int>();
        for (var cell = goal; cell != -1; cell = cameFrom[cell])
        {
            path.Add(cell);
        }

        return path;
    }

    private static int PopCheapest(List<int> open, float[] cost)
    {
        var best = 0;
        for (var i = 1; i < open.Count; i++)
        {
            if (cost[open[i]] < cost[open[best]])
            {
                best = i;
            }
        }

        var cell = open[best];
        open.RemoveAt(best);
        return cell;
    }

    private static int CellAt(Bounds area, Vector2 point)
    {
        var x = Mathf.Clamp((int)((point.x - area.min.x) / area.size.x * GridSide), 0, GridSide - 1);
        var y = Mathf.Clamp((int)((point.y - area.min.y) / area.size.y * GridSide), 0, GridSide - 1);
        return y * GridSide + x;
    }
}
