using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    /// <summary>
    /// Places a blueprint a few pieces at a time, bottom-up and from the center outward, for build time-lapse capture.
    /// Pieces in a creative zone never lose support (client CreativeZoneSupport), so the order is for the look only.
    /// </summary>
    internal static class CreativeBuildAnimator
    {
        internal const int DefaultPiecesPerStep = 20;
        internal const float DefaultSecondsPerStep = 0.25f;
        private const float HeightBand = 0.5f;

        private static BuildJob? _job;

        internal static bool IsRunning => _job != null;

        internal static IEnumerable<string> Start(BlueprintLoad load, int piecesPerStep, float secondsPerStep)
        {
            if (_job != null)
            {
                return Lines($"A build is already running ({_job.Next}/{_job.Order.Count} pieces). Use !creative build stop first.");
            }

            List<BlueprintPlacement> order = load.Placements
                .OrderBy(placement => Mathf.Floor((placement.Position.y - load.Origin.y) / HeightBand))
                .ThenBy(placement => HorizontalDistance(placement.Position, load.Origin))
                .ToList();
            _job = new BuildJob(load, order, Math.Max(1, piecesPerStep), Mathf.Max(0f, secondsPerStep));
            int steps = (order.Count + _job.PiecesPerStep - 1) / _job.PiecesPerStep;
            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Build animation started: {load.BlueprintName} in {load.SlotId}, {order.Count} piece(s), " +
                $"{_job.PiecesPerStep} per step, {_job.SecondsPerStep.ToString("0.###", CultureInfo.InvariantCulture)} s per step, {steps} step(s), " +
                $"missing {load.MissingPrefabs.Count} prefab(s).");
            return Lines($"Building {load.BlueprintName}: {order.Count} piece(s) in {steps} step(s), about {(steps * _job.SecondsPerStep).ToString("0", CultureInfo.InvariantCulture)} s.");
        }

        internal static IEnumerable<string> Stop()
        {
            if (_job == null)
            {
                return Lines("No build is running.");
            }

            string line = $"Build stopped at {_job.Next}/{_job.Order.Count} piece(s).";
            Finish("stopped");
            return Lines(line);
        }

        internal static void Update()
        {
            BuildJob? job = _job;
            if (job == null || Time.time < job.NextStepTime)
            {
                return;
            }

            if (ZNetScene.instance == null)
            {
                Finish("cancelled: the scene closed");
                return;
            }

            int end = Math.Min(job.Next + job.PiecesPerStep, job.Order.Count);
            for (; job.Next < end; job.Next++)
            {
                CreativeBlueprintService.SpawnPlacement(job.Load, job.Order[job.Next]);
            }

            job.NextStepTime = Time.time + job.SecondsPerStep;
            if (job.Next >= job.Order.Count)
            {
                Finish("finished");
            }
        }

        private static void Finish(string state)
        {
            BuildJob? job = _job;
            _job = null;
            if (job == null)
            {
                return;
            }

            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Build animation {state}: {job.Load.BlueprintName}, placed {job.Next}/{job.Order.Count} piece(s) in {(Time.time - job.StartTime).ToString("0.0", CultureInfo.InvariantCulture)} s.");
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x;
            float z = a.z - b.z;
            return x * x + z * z;
        }

        private static IEnumerable<string> Lines(string line)
        {
            return new[] { line };
        }

        private sealed class BuildJob
        {
            internal BuildJob(BlueprintLoad load, List<BlueprintPlacement> order, int piecesPerStep, float secondsPerStep)
            {
                Load = load;
                Order = order;
                PiecesPerStep = piecesPerStep;
                SecondsPerStep = secondsPerStep;
                StartTime = Time.time;
                NextStepTime = Time.time;
            }

            internal BlueprintLoad Load { get; }
            internal List<BlueprintPlacement> Order { get; }
            internal int PiecesPerStep { get; }
            internal float SecondsPerStep { get; }
            internal float StartTime { get; }
            internal float NextStepTime { get; set; }
            internal int Next { get; set; }
        }
    }
}
