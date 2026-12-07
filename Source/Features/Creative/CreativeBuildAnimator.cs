using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    /// <summary>
    /// Places a blueprint a few pieces at a time for build time-lapse capture. The default order is bottom-up and
    /// from the center outward; order=plan uses the player build order from <see cref="CreativeBuildPlanner"/>.
    /// Pieces in a creative zone never lose support (client CreativeZoneSupport), so the order is for the look only.
    /// </summary>
    internal static class CreativeBuildAnimator
    {
        internal const int DefaultPiecesPerStep = 20;
        internal const float DefaultSecondsPerStep = 0.25f;
        private const float HeightBand = 0.5f;

        private static BuildJob? _job;

        internal static bool IsRunning => _job != null;

        internal static IEnumerable<string> Start(BlueprintLoad load, int piecesPerStep, float secondsPerStep, long? builderPeer)
        {
            List<BlueprintPlacement> order = load.Placements
                .OrderBy(placement => Mathf.Floor((placement.Position.y - load.Origin.y) / HeightBand))
                .ThenBy(placement => HorizontalDistance(placement.Position, load.Origin))
                .ToList();
            return Start(new BuildJob(load, order, null, piecesPerStep, secondsPerStep, 0f, builderPeer));
        }

        internal static IEnumerable<string> Start(BlueprintLoad load, BuildPlan plan, int piecesPerStep, float secondsPerStep, float pauseSeconds, long? builderPeer)
        {
            Dictionary<int, BlueprintPlacement> byIndex = load.Placements.ToDictionary(placement => placement.Index);
            List<BlueprintPlacement> order = plan.Order.Select(index => byIndex[index]).ToList();
            return Start(new BuildJob(load, order, plan, piecesPerStep, secondsPerStep, pauseSeconds, builderPeer));
        }

        private static IEnumerable<string> Start(BuildJob job)
        {
            if (_job != null)
            {
                return Lines($"A build is already running ({_job.Next}/{_job.Order.Count} pieces). Use !creative build stop first.");
            }

            _job = job;
            int steps = job.Plan == null
                ? (job.Order.Count + job.PiecesPerStep - 1) / job.PiecesPerStep
                : job.Plan.Stages.Sum(stage => (stage.Last - stage.First + job.PiecesPerStep) / job.PiecesPerStep);
            float seconds = steps * job.SecondsPerStep + (job.Plan == null ? 0f : (job.Plan.Stages.Count - 1) * job.PauseSeconds);
            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Build animation started: {job.Load.BlueprintName} in {job.Load.SlotId}, {job.Order.Count} piece(s), order {(job.Plan == null ? "height" : "plan")}, " +
                $"{job.PiecesPerStep} per step, {Format(job.SecondsPerStep)} s per step, {Format(job.PauseSeconds)} s pause, {steps} step(s), " +
                $"builder {(job.BuilderPeer.HasValue ? "peer " + job.BuilderPeer.Value : "none")}, " +
                $"missing {job.Load.MissingPrefabs.Count} prefab(s), at {Utc()}.");
            return Lines($"Building {job.Load.BlueprintName}: {job.Order.Count} piece(s) in {steps} step(s), about {seconds.ToString("0", CultureInfo.InvariantCulture)} s.");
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

            BuildPlanStage? stage = job.Plan?.Stages[job.Stage];
            if (stage != null && job.Next == stage.First)
            {
                job.StageStarts.Add(Time.time - job.StartTime);
                job.StageStartsUtc.Add(Utc());
                ValheimCreativePlugin.ModLogger.LogInfo(
                    $"Build stage {job.Stage + 1}/{job.Plan!.Stages.Count} started: {stage.Name}, {stage.Last - stage.First + 1} piece(s), " +
                    $"at {Format(job.StageStarts[job.Stage])} s ({job.StageStartsUtc[job.Stage]}).");
            }

            int end = Math.Min(job.Next + job.PiecesPerStep, stage != null ? stage.Last + 1 : job.Order.Count);
            int first = job.Next;
            Vector3 centre = Vector3.zero;
            for (; job.Next < end; job.Next++)
            {
                BlueprintPlacement placement = job.Order[job.Next];
                CreativeBlueprintService.SpawnPlacement(job.Load, placement);
                centre += placement.Position;
            }

            job.StepCount++;
            if (job.BuilderPeer.HasValue)
            {
                CreativeBuildAnimationRpc.Send(job.BuilderPeer.Value, centre / (end - first));
            }

            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Build step {job.StepCount}: pieces {first}-{end - 1}{(stage != null ? ", stage " + stage.Name : "")}, " +
                $"centre {CreativeBuildPlanner.Format(centre / (end - first))}, at {Format(Time.time - job.StartTime)} s.");

            job.NextStepTime = Time.time + job.SecondsPerStep;
            if (stage != null && job.Next > stage.Last)
            {
                job.StageEnds.Add(Time.time - job.StartTime);
                job.StageEndsUtc.Add(Utc());
                ValheimCreativePlugin.ModLogger.LogInfo(
                    $"Build stage {job.Stage + 1}/{job.Plan!.Stages.Count} ended: {stage.Name}, at {Format(job.StageEnds[job.Stage])} s ({job.StageEndsUtc[job.Stage]}).");
                job.Stage++;
                job.NextStepTime += job.PauseSeconds;
            }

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
            if (job.Plan != null)
            {
                WriteTimings(job, state);
            }
        }

        /// <summary>Adds the stage times of this build to the plan file, so an edit can place stage labels.</summary>
        private static void WriteTimings(BuildJob job, string state)
        {
            BuildPlan plan = job.Plan!;
            plan.Json["build"] = new JObject
            {
                ["state"] = state,
                // start and end are game seconds (Time.time) since the first piece: the clock of cameraTools
                // replays. Wall-clock time runs ahead of it when spawning stalls frames.
                ["clock"] = "game seconds since the first piece",
                ["startedUtc"] = job.StartUtc,
                ["piecesPerStep"] = job.PiecesPerStep,
                ["secondsPerStep"] = job.SecondsPerStep,
                ["pauseSeconds"] = job.PauseSeconds,
                ["stages"] = new JArray(job.StageStarts.Select((start, i) => new JObject
                {
                    ["stage"] = i + 1,
                    ["name"] = plan.Stages[i].Name,
                    ["start"] = Math.Round(start, 2),
                    ["end"] = i < job.StageEnds.Count ? new JValue(Math.Round(job.StageEnds[i], 2)) : JValue.CreateNull(),
                    ["startUtc"] = job.StageStartsUtc[i],
                    ["endUtc"] = i < job.StageEndsUtc.Count ? new JValue(job.StageEndsUtc[i]) : JValue.CreateNull()
                }))
            };
            CreativeBuildPlanner.Write(plan);
            ValheimCreativePlugin.ModLogger.LogInfo($"Build stage times written to {plan.Path}.");
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x;
            float z = a.z - b.z;
            return x * x + z * z;
        }

        private static string Format(float value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string Utc()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        private static IEnumerable<string> Lines(string line)
        {
            return new[] { line };
        }

        private sealed class BuildJob
        {
            internal BuildJob(
                BlueprintLoad load, List<BlueprintPlacement> order, BuildPlan? plan, int piecesPerStep, float secondsPerStep, float pauseSeconds, long? builderPeer)
            {
                BuilderPeer = builderPeer;
                Load = load;
                Order = order;
                Plan = plan;
                PiecesPerStep = Math.Max(1, piecesPerStep);
                SecondsPerStep = Mathf.Max(0f, secondsPerStep);
                PauseSeconds = Mathf.Max(0f, pauseSeconds);
                StartTime = Time.time;
                StartUtc = Utc();
                NextStepTime = Time.time;
            }

            internal BlueprintLoad Load { get; }
            internal List<BlueprintPlacement> Order { get; }
            internal BuildPlan? Plan { get; }

            /// <summary>The peer whose player plays the hammer build animation at each step, or null.</summary>
            internal long? BuilderPeer { get; }
            internal int PiecesPerStep { get; }
            internal float SecondsPerStep { get; }
            internal float PauseSeconds { get; }
            internal float StartTime { get; }
            internal string StartUtc { get; }
            internal float NextStepTime { get; set; }
            internal int Next { get; set; }
            internal int Stage { get; set; }
            internal int StepCount { get; set; }
            internal List<float> StageStarts { get; } = new();
            internal List<float> StageEnds { get; } = new();
            internal List<string> StageStartsUtc { get; } = new();
            internal List<string> StageEndsUtc { get; } = new();
        }
    }
}
