using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Blindsided;
using Blindsided.SaveData;
using Newtonsoft.Json;
using TimelessEchoes.Buffs;
using TimelessEchoes.Hero;
using TimelessEchoes.MapGeneration;
using TimelessEchoes.Stats;
using UnityEngine;

namespace TimelessEchoes
{
    public partial class GameManager
    {
        private bool backgroundSuspended, backgroundSettling, backgroundDemoStarted, activityVisible;
        internal bool SettlingBackground => backgroundSettling;
        private float backgroundTimeScale = 1, nextBackgroundForecast;
        public bool BackgroundProgressPaused => backgroundSuspended || backgroundSettling || resumeScheduled ||
            runLoadingActive || RunRestorePending;

        private void EnterRunBackground()
        {
            if (resumeScheduled || runLoadingActive || RunRestorePending) return;
            if (Oracle.oracle?.saveData?.Hardcore == true)
            {
                if (HardcoreFallen || IsInTown || backgroundSuspended || runLoadingActive) return;
                SaveActiveRun();
                backgroundTimeScale = Time.timeScale;
                backgroundSuspended = true;
                Time.timeScale = 0;
                return;
            }
            if (!BackgroundRunPrototype.Enabled || backgroundSuspended || runLoadingActive) return;
            SaveActiveRun();
            if (Oracle.oracle?.HasLoadedCurrentSlotData != true) return;
            Oracle.oracle.saveData.BackgroundProgressUtcTicks = DateTime.UtcNow.Ticks;
            try { RefreshBackgroundForecast(); }
            catch (Exception ex) { Debug.LogWarning($"Could not prepare the background display ({ex.GetType().Name})."); }
            // Saves must retain the departure time until this checkpoint is settled
            // and the world is rebuilt, just as they do during run generation.
            loadingRun = Oracle.oracle?.saveData?.ActiveRun;
            backgroundSuspended = true;
            backgroundTimeScale = Time.timeScale;
            Time.timeScale = 0;
        }

        private void ExitRunBackground()
        {
            if (!backgroundSuspended) return;
            backgroundSuspended = false;
            if (Oracle.oracle?.saveData?.Hardcore == true)
            {
                Time.timeScale = HardcoreFallen ? 0 : backgroundTimeScale;
                return;
            }
            var saved = Oracle.oracle?.saveData?.ActiveRun;
            if (saved == null)
            {
                if (!TrySettleBackground(null, null)) return;
                Time.timeScale = backgroundTimeScale;
                return;
            }
            // Lock/authentication can briefly reactivate before pausing again. The
            // existing settlement threshold awards nothing for this interval; keep
            // the live world ready to capture a new departure instead of rebuilding.
            if ((DateTime.UtcNow.Ticks - saved.CheckpointUtcTicks) / (double)TimeSpan.TicksPerSecond < 2)
            {
                if (!TrySettleBackground(saved, null)) return;
                loadingRun = null;
                Time.timeScale = backgroundTimeScale;
                return;
            }
            StartCoroutine(ResumeBackgroundRun(saved));
        }

        private IEnumerator ResumeBackgroundRun(RunSaveData saved)
        {
            runLoadingActive = true;
            yield return null;
            Time.timeScale = backgroundTimeScale;
            runLoadingActive = false;
            RestoreSavedRun(saved, resumedInSameProcess: true);
        }

        private BackgroundRunEstimator.Input BackgroundInput(RunSaveData run, MapGenerationButton entry, double seconds)
        {
            var data = Oracle.oracle.saveData;
            data.BackgroundSamples ??= new();
            if (!data.BackgroundSamples.TryGetValue(run.Map, out var samples))
            {
                samples = data.General.RecentRuns.Where(r => r.MapType == run.Map && !r.Estimated && !r.Abandoned && r.Duration >= 5)
                    .TakeLast(10).Select(BackgroundRunSample.From).ToList();
                // Once bootstrapped, estimated display history must never replace real calibration.
                data.BackgroundSamples[run.Map] = samples;
            }
            var snapshot = HeroStatSystem.GetSnapshot();
            var config = entry.Config;
            var content = new BackgroundRunContent(config, entry.ScalingMode == MapScalingMode.KillBased,
                entry.KillsPerLevel, KillLevelIncreasePerTier, run);
            var gate = double.PositiveInfinity;
            foreach (var npc in config.taskGeneratorSettings.npcTasks)
                if (npc != null && npc.spawnOnlyOnce && !data.CompletedNpcTasks.Contains(npc.id))
                    gate = Math.Min(gate, Math.Max(0, npc.localX - 2));
            if (IvanReturnPending || StaticReferences.ActiveNpcMeetings.Count > 0 || UI.Toolkit.BuffIntroductionGuidance.Active)
                gate = run.Distance;
            return new BackgroundRunEstimator.Input
            {
                Run = run, Samples = samples, Seconds = seconds, BaseCap = statTracker.MaxRunDistance,
                StartingDistance = config.entryIntroduction ? Math.Max(startingDistance, config.entryIntroduction.StartingInset) : startingDistance,
                MaxHealth = Math.Max(1, snapshot.maxHealth),
                EnemyDensity = Math.Max(0, config.taskGeneratorSettings.enemyDensity) *
                    (config.name == "Farmlands" && statTracker.CompletedAdventures == 0 ? .5 : 1),
                RestartSeconds = SkipRestartCountdown ? 0 : deathWindowDuration,
                DistanceReaping = entry.ScalingMode != MapScalingMode.KillBased,
                CapGain = config.allowMaxDistanceReapGain && !Oracle.oracle.demo,
                GateDistance = gate, StopOnFirstReap = !data.General.FirstReapTownVisited, Combat = content.CombatRates,
                CapModifiers = content.CapModifiers,
                NextBuffExpiry = run.Buffs?.Active?.Where(b => !float.IsFinite(b.ExpireAtDistance) || b.ExpireAtDistance <= 0).Select(b => (double)b.Remaining)
                    .DefaultIfEmpty(double.PositiveInfinity).Min() ?? double.PositiveInfinity
            };
        }

        public BackgroundRunEstimator.Result ForecastBackgroundRun(double seconds)
        {
            var run = Oracle.oracle?.saveData?.ActiveRun;
            if (run == null) return null;
            var entry = generationButtons.FirstOrDefault(e => e?.Config && e.Config.name == run.Map);
            return entry == null ? null : BackgroundRunEstimator.Forecast(BackgroundInput(run, entry, seconds));
        }

        private bool TrySettleBackground(RunSaveData run, MapGenerationButton entry)
        {
            var oracle = Oracle.oracle;
            var owner = oracle?.saveData;
            if (!BackgroundRunPrototype.Enabled || owner == null || backgroundSettling) return true;
            var checkpoint = owner.BackgroundProgressUtcTicks > 0
                ? owner.BackgroundProgressUtcTicks : run?.CheckpointUtcTicks ?? 0;
            if (checkpoint <= 0 || checkpoint > DateTime.MaxValue.Ticks) return true;
            var now = DateTime.UtcNow;
            var seconds = Math.Max(0, (now.Ticks - checkpoint) / (double)TimeSpan.TicksPerSecond);
            var allowance = Math.Min(seconds, BackgroundRunEstimator.MaxAwaySeconds);
            var fieldsAllowance = owner.BackgroundProgressUtcTicks > 0 ? allowance : 0;
            var hasFields = owner.Farm?.Beds?.Any(pair => TimelessEchoes.Farming.FarmCommands.KnownBed(pair.Key) &&
                (pair.Value?.IsPlanted == true || pair.Value?.Repeat == true)) == true;
            if (seconds < 2 && !hasFields) return true;
            BackgroundRunEstimator.Input input = null;
            BackgroundRunEstimator.Result forecast = null;
            BackgroundRunContent content = null;
            if (run != null && entry != null && seconds >= 2)
            {
                try
                {
                    input = BackgroundInput(run, entry, seconds);
                    forecast = BackgroundRunEstimator.Forecast(input);
                    content = new BackgroundRunContent(entry.Config, entry.ScalingMode == MapScalingMode.KillBased,
                        entry.KillsPerLevel, KillLevelIncreasePerTier, run, forecast.EchoTaskShare, forecast.EchoKillShare);
                }
                catch (Exception ex)
                {
                    oracle.ReportOfflineEstimateFailure(ex);
                    forecast = null;
                }
            }
            backgroundSettling = true;
            loadingRun = run;
            var initialResources = statTracker ? statTracker.TotalResourcesGathered : 0;
            try
            {
                var committed = oracle.CommitBackgroundProgress(() =>
                {
                    var inventory = TimelessEchoes.Upgrades.ResourceManager.Instance;
                    double fieldsElapsed = 0;
                    void AdvanceFields(double duration)
                    {
                        // Run drops become available to the next planting at their actual step boundary.
                        if (owner.Farm?.Beds?.Count > 0)
                        {
                            inventory?.SaveState();
                            var fieldSeconds = Math.Min(duration, Math.Max(0, fieldsAllowance - fieldsElapsed));
                            TimelessEchoes.Farming.FarmCommands.AdvanceFields(owner, fieldSeconds,
                                new DateTime(checkpoint, DateTimeKind.Utc).AddSeconds(Math.Min(fieldsElapsed, fieldsAllowance)),
                                TimelessEchoes.Farming.FarmContent.Load(), oracle.ApplyBackgroundFarmProposal);
                        }
                        fieldsElapsed += duration;
                    }
                    var oldRandom = UnityEngine.Random.state;
                    UnityEngine.Random.InitState(unchecked((int)checkpoint));
                    inventory?.BeginBatch();
                    try
                    {
                        if (forecast != null)
                        {
                            statTracker.RestoreRunState(run.Stats, entry.Config, entry.ScalingMode);
                            runResourceTracker?.RestoreRunState(run.Loot);
                            double elapsed = 0, runSeconds = 0;
                            var firstRun = true;
                            foreach (var step in forecast.Steps)
                            {
                                AdvanceFields(step.Seconds);
                                statTracker.AdvanceEstimatedRun(step);
                                elapsed += step.Seconds;
                                runSeconds += step.Seconds;
                                content.Award(step, elapsed, runSeconds, firstRun);
                                AdvanceFields(0);
                                if (!step.EndsRun) continue;
                                content.EndRun();
                                if (step.Reaped)
                                {
                                    statTracker.AddTimesReaped();
                                    if (step.CapIncrease > 0) statTracker.IncreaseMaxRunDistance((float)step.CapIncrease);
                                }
                                else statTracker.AddDeath();
                                AdvanceFields(step.RestartSeconds);
                                var restarts = !(step.Reaped && input.StopOnFirstReap) &&
                                    step.RestartSeconds + .00001 >= input.RestartSeconds;
                                if (!restarts) continue;
                                statTracker.EndRun(true, step.Reaped, true);
                                statTracker.BeginRun(entry.Config, entry.ScalingMode);
                                runSeconds = 0;
                                firstRun = false;
                                statTracker.RecordHeroPosition(new Vector3((float)input.StartingDistance, 0, 0));
                                elapsed += step.RestartSeconds;
                            }
                            statTracker.SetEstimatedRemainders(forecast);
                            var last = forecast.Steps.LastOrDefault();
                            var dead = last == null ? run.Dead : last.EndsRun &&
                                ((last.Reaped && input.StopOnFirstReap) || last.RestartSeconds + .00001 < input.RestartSeconds);
                            run.Distance = (float)forecast.Distance;
                            run.HealthFraction = dead ? 0 : (float)forecast.HealthFraction;
                            run.Dead = dead;
                            run.Reaped = dead && (last == null ? run.Reaped : last.Reaped);
                            run.Stats = statTracker.CaptureRunState();
                            run.Loot = runResourceTracker ? runResourceTracker.CaptureRunState() : run.Loot;
                            if (forecast.Reaps + forecast.Deaths > 0) run.Buffs = null;
                            else if (run.Buffs != null)
                            {
                                foreach (var buff in run.Buffs.Active) buff.Remaining -= (float)forecast.MovingSeconds;
                                run.Buffs.Active.RemoveAll(b => b.Remaining <= 0 || b.ExpireAtDistance > 0 && b.ExpireAtDistance <= run.Distance);
                                foreach (var key in run.Buffs.Cooldowns.Keys.ToArray())
                                    run.Buffs.Cooldowns[key] = Math.Max(0, run.Buffs.Cooldowns[key] - (float)forecast.MovingSeconds);
                            }
                            owner.Shop.GatheringSeconds = Math.Max(0, owner.Shop.GatheringSeconds - forecast.Seconds);
                        }
                        // Fields continue through dialogue stops and maps without usable run history.
                        AdvanceFields(Math.Max(0, allowance - fieldsElapsed));
                        if (run != null) run.CheckpointUtcTicks = now.Ticks;
                        owner.ActiveRun = run;
                        owner.BackgroundProgressUtcTicks = now.Ticks;
                    }
                    finally
                    {
                        UnityEngine.Random.state = oldRandom;
                        inventory?.EndBatch();
                    }
                });
                if (!committed) return false;
                backgroundSettlementCommitted = true;
                var report = new { map = run?.Map, awaySeconds = seconds, fieldsSeconds = fieldsAllowance,
                    sampleCount = forecast?.SampleCount ?? 0, estimatedSeconds = forecast?.Seconds ?? 0,
                    distance = forecast?.Distance, reaps = forecast?.Reaps, deaths = forecast?.Deaths,
                    tasks = forecast?.Tasks, kills = forecast?.Kills, stopReason = forecast?.StopReason,
                    resources = (statTracker ? statTracker.TotalResourcesGathered : 0) - initialResources,
                    checkpointUtcTicks = now.Ticks, prototype = true };
                GameplayAnalytics.Background(report.map, report.awaySeconds, report.fieldsSeconds, report.sampleCount,
                    report.estimatedSeconds, report.distance ?? 0, report.reaps ?? 0, report.deaths ?? 0,
                    report.tasks ?? 0, report.kills ?? 0, report.resources);
                try
                {
                    var json = JsonConvert.SerializeObject(report, Formatting.Indented);
                    File.WriteAllText(Path.Combine(Platform.StartupDiagnostics.EditorScreenshotRoot ?? Application.persistentDataPath,
                        "background-last-settlement.json"), json);
                    Debug.Log("[Background prototype] " + json);
                }
                catch (Exception ex) { Debug.LogWarning($"Could not write background settlement diagnostics ({ex.GetType().Name})."); }
                try
                {
                    BackgroundRunPrototype.End();
                    activityVisible = false;
                }
                catch (Exception ex) { Debug.LogWarning($"Background settlement succeeded but its presentation could not be updated ({ex.GetType().Name})."); }
                return true;
            }
            finally { backgroundSettling = false; }
        }

        private void RefreshBackgroundForecast()
        {
            if (!BackgroundRunPrototype.Enabled || IsInTown || runLoadingActive || backgroundSettling || !statTracker || !hero) return;
            SaveActiveRun();
            var run = Oracle.oracle?.saveData?.ActiveRun;
            if (run == null) return;
            var entry = generationButtons.FirstOrDefault(e => e?.Config && e.Config.name == run.Map);
            if (entry == null) return;
            var input = BackgroundInput(run, entry, BackgroundRunEstimator.MaxAwaySeconds);
            var forecast = BackgroundRunEstimator.Forecast(input);
            var content = new BackgroundRunContent(entry.Config, entry.ScalingMode == MapScalingMode.KillBased,
                entry.KillsPerLevel, KillLevelIncreasePerTier, run);
            var seedRates = new Dictionary<TimelessEchoes.Upgrades.Resource, double>();
            var resourcesPerTask = content.EstimateResourcesPerWork(false, run.Distance, seedRates);
            var resourcesPerKill = content.EstimateResourcesPerWork(true, run.Distance);
            var fields = TimelessEchoes.Farming.FarmBackgroundProjection.Create(Oracle.oracle.saveData,
                TimelessEchoes.Farming.FarmContent.Load(), forecast, BackgroundRunEstimator.MaxAwaySeconds, seedRates);
            var resources = forecast.Tasks * resourcesPerTask + forecast.Kills * resourcesPerKill + (fields?.Total ?? 0);
            var timeline = WatchForecastTimeline.Create(input, forecast, resourcesPerTask, resourcesPerKill, fields);
            BackgroundRunPrototype.Publish(run.Map, forecast, run.Distance, resources, timeline);
            activityVisible = true;
        }

        private void UpdateBackgroundPrototype()
        {
            if (!BackgroundRunPrototype.Enabled) return;
            if (BackgroundRunPrototype.Demo && !backgroundDemoStarted && IsInTown && Oracle.oracle?.HasLoadedCurrentSlotData == true)
                StartBackgroundDemo();
            if (backgroundSuspended || backgroundSettling) return;
            if (IsInTown && activityVisible) { BackgroundRunPrototype.End(); activityVisible = false; }
            if (!IsInTown && !runLoadingActive && (!activityVisible || Time.unscaledTime >= nextBackgroundForecast))
            { nextBackgroundForecast = Time.unscaledTime + 15; RefreshBackgroundForecast(); }
        }

        private void StartBackgroundDemo()
        {
            // Demo input may only modify an isolated prototype app/Editor screenshot bank.
            if (!Application.identifier.EndsWith(".prototype", StringComparison.Ordinal) && !Platform.StartupDiagnostics.EditorScreenshotSession) return;
            backgroundDemoStarted = true;
            // Relaunching the demonstration must restore its outing, not reseed it.
            if (Oracle.oracle.saveData.ActiveRun != null) return;
            var entry = generationButtons.FirstOrDefault(e => e?.Config && e.Config.name == "River");
            if (entry == null) return;
            var data = Oracle.oracle.saveData;
            data.General.FirstReapTownVisited = true;
            data.General.BuffTutorialStage = 4;
            data.Character = Characters.CharacterProfile.Legacy();
            data.Quests["Meeting Ivan"] = new GameData.QuestRecord { Completed = true };
            if (entry.Config.entryIntroduction) data.CompletedNpcTasks.Add(entry.Config.entryIntroduction.npcId);
            foreach (var npc in entry.Config.taskGeneratorSettings.npcTasks) if (npc != null) data.CompletedNpcTasks.Add(npc.id);
            foreach (var category in new[] { entry.Config.taskGeneratorSettings.fishing, entry.Config.taskGeneratorSettings.farming,
                entry.Config.taskGeneratorSettings.mining, entry.Config.taskGeneratorSettings.woodcutting, entry.Config.taskGeneratorSettings.looting })
                if (!string.IsNullOrEmpty(category.requiredNpcId)) data.CompletedNpcTasks.Add(category.requiredNpcId);
            data.BackgroundSamples["River"] = Enumerable.Range(0, 10).Select(i => new BackgroundRunSample
            { Seconds = 300 + i * 3, Distance = 180 + i * 2, EndDistance = 180 + i * 2, Tasks = 80 + i, Kills = 18 + i, DamageTaken = 1, Reaped = true }).ToList();
            statTracker.IncreaseMaxRunDistance(Mathf.Max(0, 200 - statTracker.MaxRunDistance));
            var run = new RunSaveData { Map = "River", Distance = 30, HealthFraction = 1, CheckpointUtcTicks = DateTime.UtcNow.Ticks };
            data.ActiveRun = run;
            BeginAdventure(entry.Config, run);
        }
    }
}
