using System;
using UnityEngine;

internal static class WorldBackgroundBudget
{
    internal const double FrameBudgetMs = 4.0;
    private static int frame = -1;
    private static double spent;

    internal static double TakeRemaining(double desiredMs)
    {
        if (!Application.isPlaying) return Math.Max(0, desiredMs);
        if (frame != Time.frameCount)
        {
            frame = Time.frameCount;
            spent = 0;
        }
        return Math.Max(0, Math.Min(desiredMs, FrameBudgetMs - spent));
    }

    internal static void Record(double elapsedMs)
    {
        TakeRemaining(0);
        if (Application.isPlaying) spent += Math.Max(0, elapsedMs);
    }
}
