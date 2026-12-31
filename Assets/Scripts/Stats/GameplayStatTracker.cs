#if !(UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX || STEAMWORKS_WIN || STEAMWORKS_LIN_OSX)
#define DISABLESTEAMWORKS
#endif
using System;
using System.Collections.Generic;
using Blindsided.SaveData;
using Blindsided.Utilities;
using TimelessEchoes.Enemies;
using TimelessEchoes.Buffs;
using TimelessEchoes.MapGeneration;
using TimelessEchoes.Tasks;
using TimelessEchoes.Upgrades;
using UnityEngine;
using static Blindsided.EventHandler;
using static Blindsided.Oracle;

namespace TimelessEchoes.Stats
{
    [DefaultExecutionOrder(-1)]
    public partial class GameplayStatTracker : MonoBehaviour
    {
        public static GameplayStatTracker Instance { get; private set; }
        public event Action<float> OnMaxRunDistanceChanged;
        public event Action<float> OnDistanceAdded;
        public event Action<bool> OnRunEnded;
        public event Action OnTaskCompletedEvent;
        private readonly Dictionary<TaskData, GameData.TaskRecord> taskRecords = new();

        private readonly List<GameData.RunRecord> recentRuns = new();
        private readonly Dictionary<string, RunHistoryTotals> previousRuns = new();
        public IReadOnlyDictionary<string, RunHistoryTotals> PreviousRuns => previousRuns;
        public bool EarlierRunDetailsUnavailable { get; private set; }
        private int nextRunNumber = 1;
        public int CompletedAdventures => Mathf.Max(0, nextRunNumber - 1);
        private float runStartTime;
        private int currentRunTasks;
        private double currentRunResources;
        private double currentRunDamageDealt;
        private double currentRunDamageTaken;
        private readonly Dictionary<string, GameData.MapStatistics> mapStats = new();
        private string currentMapKey;
        private readonly Dictionary<string, double> currentRunResourceAmounts = new();

        public double DistanceTravelled { get; private set; }

        public float HighestDistance { get; private set; }

        public int TotalKills { get; private set; }

        /// <summary>
        ///     Number of slime enemies defeated.
        /// </summary>
        public int SlimesKilled { get; private set; }

        public int TasksCompleted { get; private set; }

        public int Deaths { get; private set; }

        public double DamageDealt { get; private set; }

        public double DamageTaken { get; private set; }

        public int TimesReaped { get; private set; }

        /// <summary>
        ///     Number of times a buff has been cast.
        /// </summary>
        public int BuffsCast { get; private set; }

        /// <summary>
        ///     Number of critical hits dealt by the hero.
        /// </summary>
        public int CriticalHits { get; private set; }

        public double TotalResourcesGathered { get; private set; }

        public IReadOnlyList<GameData.RunRecord> RecentRuns => recentRuns;
        public IReadOnlyDictionary<string, GameData.MapStatistics> MapStats => mapStats;
        public float LongestRun { get; private set; }

        public float ShortestRun { get; private set; }

        public float AverageRun { get; private set; }

        public int MostKillsSingleRun { get; private set; }

        private float maxRunDistance = 50f;
        private TimelessEchoes.GameManager.MapScalingMode currentRunScalingMode = TimelessEchoes.GameManager.MapScalingMode.DistanceBased;
        private const string HalloweenMapKey = "Haloween";
        private bool bypassDemoCapOnNextSet;

        public float MaxRunDistance
        {
            get
            {
                var isDemo = oracle != null && oracle.demo;
                return isDemo ? Mathf.Min(maxRunDistance, 300f) : maxRunDistance;
            }
            private set
            {
                var isDemo = oracle != null && oracle.demo;
                // In demo, ignore any attempt to set above 300 unless explicitly bypassed.
                // This avoids both clamping up or down and preserves existing higher saved values.
                if (isDemo && !bypassDemoCapOnNextSet && value > 300f)
                    return; // do not change the backing value in demo if above cap

                maxRunDistance = value;
                // One-shot bypass reset to avoid unintended future sets ignoring the cap
                bypassDemoCapOnNextSet = false;
            }
        }

        public int CurrentRunKills { get; private set; }

        public double CurrentRunBonusResources { get; private set; }

        public float CurrentRunDistance { get; private set; }

        public double CurrentRunDamageDealt => currentRunDamageDealt;
        public double CurrentRunDamageTaken => currentRunDamageTaken;

        public float CurrentRunElapsedSeconds => RunInProgress ? Time.unscaledTime - runStartTime : 0f;

        public bool RunInProgress { get; private set; }

        private Vector3 lastHeroPos;
        public float CurrentRunSteps { get; private set; }
        public float LastRunSteps { get; private set; }

        public float LastRunDuration { get; private set; }

        // Aggregates across multiple runs until returning to town
        public int SessionDeaths { get; private set; }
        public int SessionKills { get; private set; }
        public double SessionDamageDealt { get; private set; }
        public int SessionReaps { get; private set; }
        public float SessionSteps { get; private set; }
        public float SessionDuration { get; private set; }
        private static Dictionary<string, Resource> lookup;
        private static Dictionary<int, TaskData> taskLookup;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Instance = null;
            lookup = null;
            taskLookup = null;
        }

        private float runScaledDuration;

        private void Awake()
        {
            Instance = this;
            LoadState();
            OnSaveData += SaveState;
            OnLoadData += LoadState;
        }

        private void Start()
        {
            var rm = ResourceManager.Instance;
            if (rm != null)
                rm.OnResourceAdded += OnResourceAdded;
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
            OnSaveData -= SaveState;
            OnLoadData -= LoadState;
            var rm = ResourceManager.Instance;
            if (rm != null)
                rm.OnResourceAdded -= OnResourceAdded;
        }

        private void OnResourceAdded(Resource resource, double amount, bool bonus)
        {
            if (!RunInProgress || resource == null) return;
            if (currentRunResourceAmounts.ContainsKey(resource.name))
                currentRunResourceAmounts[resource.name] += amount;
            else
                currentRunResourceAmounts[resource.name] = amount;
        }

        private static void EnsureLookup()
        {
            if (lookup != null) return;
            lookup = new Dictionary<string, Resource>();
            foreach (var res in AssetCache.GetAll<Resource>())
                if (res != null && !lookup.ContainsKey(res.name))
                    lookup[res.name] = res;
        }

        private static void EnsureTaskLookup()
        {
            if (taskLookup != null) return;
            taskLookup = new Dictionary<int, TaskData>();
            foreach (var data in AssetCache.GetAll<TaskData>())
                if (data != null && !taskLookup.ContainsKey(data.taskID))
                    taskLookup[data.taskID] = data;
        }

        private void SaveState()
        {
            if (oracle == null) return;

            // Keep records for task assets that are not present in this build. Known runtime
            // tasks overwrite their own entries without erasing temporarily unavailable content.
            var t = oracle.saveData.TaskRecords != null
                ? new Dictionary<int, GameData.TaskRecord>(oracle.saveData.TaskRecords)
                : new Dictionary<int, GameData.TaskRecord>();
            foreach (var pair in taskRecords)
                if (pair.Key != null)
                    t[pair.Key.taskID] = pair.Value;
            oracle.saveData.TaskRecords = t;

            var g = oracle.saveData.General ?? new GameData.GeneralStats();
            g.DistanceTravelledDouble = DistanceTravelled;
            g.HighestDistance = HighestDistance;
            g.TotalKills = TotalKills;
            g.SlimesKilled = SlimesKilled;
            g.TasksCompleted = TasksCompleted;
            g.Deaths = Deaths;
            g.DamageDealtDouble = DamageDealt;
            g.DamageTakenDouble = DamageTaken;
            g.TimesReaped = TimesReaped;
            g.BuffsCast = BuffsCast;
            g.CriticalHits = CriticalHits;
            g.TotalResourcesGathered = TotalResourcesGathered;
            g.RecentRuns = new List<GameData.RunRecord>(recentRuns);
            g.PreviousRuns = new Dictionary<string, RunHistoryTotals>(previousRuns);
            g.EarlierRunDetailsUnavailable = EarlierRunDetailsUnavailable;
            g.LongestRun = LongestRun;
            g.ShortestRun = ShortestRun;
            g.AverageRun = AverageRun;
            g.MostKillsSingleRun = MostKillsSingleRun;
            // Persist the true backing value to avoid demo-mode getter clamping (300) overwriting higher saves
            g.MaxRunDistance = maxRunDistance;
            g.NextRunNumber = nextRunNumber;
            oracle.saveData.General = g;

            oracle.saveData.MapStats = new Dictionary<string, GameData.MapStatistics>(mapStats);
        }

        private void LoadState()
        {
            if (oracle == null) return;
            EnsureLookup();

            oracle.saveData.TaskRecords ??= new Dictionary<int, GameData.TaskRecord>();
            oracle.saveData.General ??= new GameData.GeneralStats();

            taskRecords.Clear();
            EnsureTaskLookup();
            foreach (var pair in oracle.saveData.TaskRecords)
                if (taskLookup.TryGetValue(pair.Key, out var data))
                    taskRecords[data] = pair.Value;

            var g = oracle.saveData.General;
            // Prefer doubles when available; fall back to legacy floats (seed only)
            DistanceTravelled = g.DistanceTravelledAsDouble;
            HighestDistance = g.HighestDistance;
            TotalKills = g.TotalKills;
            SlimesKilled = g.SlimesKilled;
            TasksCompleted = g.TasksCompleted;
            Deaths = g.Deaths;
            DamageDealt = g.DamageDealtAsDouble;
            DamageTaken = g.DamageTakenAsDouble;
            TimesReaped = g.TimesReaped;
            BuffsCast = g.BuffsCast;
            CriticalHits = g.CriticalHits;
            TotalResourcesGathered = g.TotalResourcesGathered;
            // Compact the source collections too, so a repeated load cannot archive
            // the same overflow again before the next SaveState contribution.
            g.RecentRuns ??= new List<GameData.RunRecord>();
            g.PreviousRuns ??= new Dictionary<string, RunHistoryTotals>();
            MapRunHistory.Compact(g.RecentRuns, g.PreviousRuns);
            recentRuns.Clear();
            if (g.RecentRuns != null)
                recentRuns.AddRange(g.RecentRuns);
            previousRuns.Clear();
            if (g.PreviousRuns != null)
                foreach (var pair in g.PreviousRuns) previousRuns[pair.Key] = pair.Value;
            EarlierRunDetailsUnavailable = g.EarlierRunDetailsUnavailable;
            LongestRun = g.LongestRun;
            ShortestRun = g.ShortestRun;
            AverageRun = g.AverageRun;
            MostKillsSingleRun = g.MostKillsSingleRun;
            // Load the exact saved value into the backing field to preserve values >300 even in demo
            maxRunDistance = g.MaxRunDistance > 0f ? g.MaxRunDistance : 50f;
            if (g.NextRunNumber > 0)
                nextRunNumber = g.NextRunNumber;
            else if (recentRuns.Count > 0)
                nextRunNumber = recentRuns[recentRuns.Count - 1].RunNumber + 1;
            else
                nextRunNumber = 1;

            oracle.saveData.MapStats ??= new Dictionary<string, GameData.MapStatistics>();
            mapStats.Clear();
            foreach (var pair in oracle.saveData.MapStats)
            {
                if (pair.Key == null || pair.Value == null) continue;
                var ms = pair.Value;
                // Backfill doubles from legacy floats if doubles are default zero but floats have values
#pragma warning disable 618
                if (ms.StepsDouble == 0 && ms.Steps != 0) ms.StepsDouble = ms.Steps;
                if (ms.LongestTrekDouble == 0 && ms.LongestTrek != 0) ms.LongestTrekDouble = ms.LongestTrek;
                if (ms.DamageDealtDouble == 0 && ms.DamageDealt != 0) ms.DamageDealtDouble = ms.DamageDealt;
                if (ms.DamageTakenDouble == 0 && ms.DamageTaken != 0) ms.DamageTakenDouble = ms.DamageTaken;
#pragma warning restore 618
                mapStats[pair.Key] = ms;
            }
        }

        public void RegisterTaskComplete(TaskData data, float duration, float xp)
        {
            if (data == null) return;

            if (!taskRecords.TryGetValue(data, out var record))
            {
                record = new GameData.TaskRecord();
                taskRecords[data] = record;
            }

            record.TotalCompleted += 1;
            record.TimeSpent += duration;
            record.XpGained += xp;
            TasksCompleted++;
            currentRunTasks++;
            OnTaskCompletedEvent?.Invoke();
            var map = GetOrCreateCurrentMapStats();
            if (map != null)
                map.TasksCompleted++;
#if !DISABLESTEAMWORKS
            SteamStatsUpdater.Instance?.UpdateStats();
#endif
        }

        public GameData.TaskRecord GetTaskRecord(TaskData data)
        {
            return data != null && taskRecords.TryGetValue(data, out var record) ? record : null;
        }

        public GameData.MapStatistics GetMapStats(MapGenerationConfig config)
        {
            if (config == null) return null;
            mapStats.TryGetValue(config.name, out var stats);
            return stats;
        }

        private GameData.MapStatistics GetOrCreateCurrentMapStats()
        {
            if (string.IsNullOrEmpty(currentMapKey)) return null;
            if (!mapStats.TryGetValue(currentMapKey, out var stats))
            {
                stats = new GameData.MapStatistics();
                mapStats[currentMapKey] = stats;
            }

            return stats;
        }

        public void AddDistance(float dist)
        {
            if (dist > 0f)
            {
                DistanceTravelled += dist;
                if (RunInProgress)
                {
                    OnDistanceAdded?.Invoke(dist);
                    CurrentRunSteps += dist;
                    SessionSteps += dist;
                    var map = GetOrCreateCurrentMapStats();
                    if (map != null)
                        map.StepsDouble += dist;
                }
            }
        }

        public void RecordHeroPosition(Vector3 position)
        {
            if (lastHeroPos == Vector3.zero)
            {
                // First sample of a run: set baseline and ensure current run distance starts here
                lastHeroPos = position;
                if (activeSeconds < 1 && CurrentRunDistance <= 0) runStartingDistance = position.x;
                if (RunInProgress)
                    CurrentRunDistance = Mathf.Max(CurrentRunDistance, position.x);
            }
            else
            {
                var delta = Vector3.Distance(position, lastHeroPos);
                if (delta > 0.0001f)
                    AddDistance(delta);
                lastHeroPos = position;
            }

            if (position.x > HighestDistance)
                HighestDistance = position.x;
            if (RunInProgress && position.x > CurrentRunDistance)
                CurrentRunDistance = position.x;
        }

        public void AddKill(EnemyData enemy)
        {
            TotalKills++;
            if (enemy != null && !string.IsNullOrEmpty(enemy.enemyName) &&
                enemy.enemyName.ToLowerInvariant().Contains("slime"))
                SlimesKilled++;
            if (RunInProgress)
            {
                CurrentRunKills++;
                SessionKills++;
                var map = GetOrCreateCurrentMapStats();
                if (map != null)
                    map.Kills++;
            }
        }

        public void AddDeath()
        {
            Deaths++;
            if (RunInProgress)
            {
                SessionDeaths++;
                var map = GetOrCreateCurrentMapStats();
                if (map != null)
                    map.Deaths++;
            }
        }

        public void AddDamageDealt(float amount)
        {
            if (amount > 0f)
            {
                DamageDealt += amount;
                if (RunInProgress)
                {
                    currentRunDamageDealt += amount;
                    SessionDamageDealt += amount;
                    var map = GetOrCreateCurrentMapStats();
                    if (map != null)
                        map.DamageDealtDouble += amount;
                }
            }
        }

        public void AddDamageTaken(float amount)
        {
            if (amount > 0f)
            {
                DamageTaken += amount;
                if (RunInProgress)
                {
                    currentRunDamageTaken += amount;
                    var map = GetOrCreateCurrentMapStats();
                    if (map != null)
                        map.DamageTakenDouble += amount;
                }
            }
        }

        public void AddTimesReaped()
        {
            TimesReaped++;
            if (RunInProgress)
                SessionReaps++;
        }

        public void AddBuffCast()
        {
            BuffsCast++;
        }

        public void AddCriticalHit()
        {
            CriticalHits++;
        }

        public void AddResources(double amount, bool bonus = false)
        {
            if (amount > 0)
            {
                TotalResourcesGathered += amount;
                if (RunInProgress)
                {
                    currentRunResources += amount;
                    if (bonus)
                        CurrentRunBonusResources += amount;
                    var map = GetOrCreateCurrentMapStats();
                    if (map != null)
                        map.ResourcesGathered += amount;
                }
            }
        }

        public void IncreaseMaxRunDistance(float amount, bool bypassDemoCap = false)
        {
            if (amount <= 0f) return;
            // Compute from backing field to avoid getter clamping in demo and preserve prior >300 values
            var newValue = maxRunDistance + amount;
            if (bypassDemoCap)
                bypassDemoCapOnNextSet = true;
            MaxRunDistance = newValue;
            SaveState();
            OnMaxRunDistanceChanged?.Invoke(MaxRunDistance);
        }

        public void BeginRun(MapGenerationConfig config, TimelessEchoes.GameManager.MapScalingMode scalingMode)
        {
            ResetCurrentRun();
            currentRunScalingMode = scalingMode;
            currentMapKey = config != null ? config.name : null;
            runStartTime = Time.unscaledTime;
            runScaledDuration = 0f;
            lastHeroPos = Vector3.zero;
            RunInProgress = true;
            CurrentRunDistance = 0f;
            CurrentRunSteps = 0f;
            // Notify global listeners that a run has begun
            RunStarted();
        }

        public GameData.RunRecord GetCurrentRunRecord() =>
            RunInProgress ? BuildRunRecord(CurrentRunElapsedSeconds) : null;

        public RunSaveData.Statistics CaptureRunState() => new()
        {
            ActiveSeconds = activeSeconds, StartingDistance = runStartingDistance, EstimatedSeconds = estimatedSeconds,
            EchoTasks = echoTasks, EchoKills = echoKills, TaskRemainder = taskRemainder, KillRemainder = killRemainder,
            Distance = CurrentRunDistance, Steps = CurrentRunSteps,
            Duration = CurrentRunElapsedSeconds, ScaledDuration = runScaledDuration,
            Tasks = currentRunTasks, Kills = CurrentRunKills,
            Resources = currentRunResources, BonusResources = CurrentRunBonusResources,
            DamageDealt = currentRunDamageDealt, DamageTaken = currentRunDamageTaken,
            ResourceAmounts = new Dictionary<string, double>(currentRunResourceAmounts),
            SessionDeaths = SessionDeaths, SessionKills = SessionKills, SessionReaps = SessionReaps,
            SessionDamageDealt = SessionDamageDealt, SessionSteps = SessionSteps, SessionDuration = SessionDuration
        };

        public void RestoreRunState(RunSaveData.Statistics saved, MapGenerationConfig config,
            TimelessEchoes.GameManager.MapScalingMode scalingMode)
        {
            // Assign directly: inventory, XP and lifetime statistics were already loaded.
            ResetCurrentRun();
            currentMapKey = config.name;
            currentRunScalingMode = scalingMode;
            RunInProgress = true;
            activeSeconds = saved.ActiveSeconds; runStartingDistance = saved.StartingDistance; estimatedSeconds = saved.EstimatedSeconds;
            echoTasks = saved.EchoTasks; echoKills = saved.EchoKills; taskRemainder = saved.TaskRemainder; killRemainder = saved.KillRemainder;
            CurrentRunDistance = saved.Distance;
            CurrentRunSteps = saved.Steps;
            runStartTime = Time.unscaledTime - saved.Duration;
            runScaledDuration = saved.ScaledDuration;
            currentRunTasks = saved.Tasks;
            CurrentRunKills = saved.Kills;
            currentRunResources = saved.Resources;
            CurrentRunBonusResources = saved.BonusResources;
            currentRunDamageDealt = saved.DamageDealt;
            currentRunDamageTaken = saved.DamageTaken;
            if (saved.ResourceAmounts != null)
                foreach (var pair in saved.ResourceAmounts) currentRunResourceAmounts[pair.Key] = pair.Value;
            SessionDeaths = saved.SessionDeaths;
            SessionKills = saved.SessionKills;
            SessionReaps = saved.SessionReaps;
            SessionDamageDealt = saved.SessionDamageDealt;
            SessionSteps = saved.SessionSteps;
            SessionDuration = saved.SessionDuration;
            RunStarted();
        }

        private void AddRunRecord(GameData.RunRecord record)
        {
            GameplayAnalytics.Run(record, currentRunScalingMode, estimatedSeconds);
            if (record == null || record.Distance <= 0f) return;
            recentRuns.Add(record);
            MapRunHistory.Compact(recentRuns, previousRuns);
            if (BackgroundRunPrototype.Enabled && oracle?.saveData != null) BackgroundRunSample.Remember(oracle.saveData, record);

            if (record.Distance > LongestRun) LongestRun = record.Distance;
            if (ShortestRun <= 0f || record.Distance < ShortestRun) ShortestRun = record.Distance;

            var sum = 0f;
            foreach (var r in recentRuns) sum += r.Distance;
            AverageRun = recentRuns.Count > 0 ? sum / recentRuns.Count : 0f;
        }

        private void UpdateBestResourcePerMinute(float duration)
        {
            if (duration <= 0f) return;
            oracle.saveData.Resources ??= new Dictionary<string, GameData.ResourceEntry>();
            foreach (var pair in currentRunResourceAmounts)
            {
                var perMinute = pair.Value * 60f / duration;
                if (oracle.saveData.Resources.TryGetValue(pair.Key, out var entry))
                {
                    if (perMinute > entry.BestPerMinute)
                        entry.BestPerMinute = perMinute;
                }
                else
                {
                    oracle.saveData.Resources[pair.Key] = new GameData.ResourceEntry
                    {
                        Earned = true,
                        Amount = 0,
                        BestPerMinute = perMinute
                    };
                }
            }
        }

        public void EndRun(bool died, bool reaped = false, bool estimated = false, float? durationOverride = null)
        {
            if (!RunInProgress)
                return;
            var duration = durationOverride ?? (Time.unscaledTime - runStartTime);
            LastRunDuration = duration;
            SessionDuration += duration;
            var durationForRates = runScaledDuration > 0f ? runScaledDuration : duration;
            UpdateBestResourcePerMinute(durationForRates);
            var record = BuildRunRecord(duration);
            record.Estimated |= estimated;
            record.Died = died;
            record.Reaped = reaped;
            AddRunRecord(record);
            LastRunSteps = CurrentRunSteps;
            var map = GetOrCreateCurrentMapStats();
            if (map != null)
                if (CurrentRunDistance > map.LongestTrekDouble)
                    map.LongestTrekDouble = CurrentRunDistance;
            nextRunNumber++;

            OnRunEnded?.Invoke(died);
            UpdateMostKillsStats();
            ResetCurrentRun();
            // After state resets, broadcast a global run-ended event
            RunEnded();
        }

        private GameData.RunRecord BuildRunRecord(float duration) =>
            new()
            {
                Estimated = estimatedSeconds > 0, ActiveSeconds = activeSeconds, StartingDistance = runStartingDistance,
                EchoTasks = echoTasks, EchoKills = echoKills,
                RunNumber = nextRunNumber,
                MapType = currentMapKey,
                Duration = duration,
                Distance = CurrentRunDistance,
                TasksCompleted = currentRunTasks,
                ResourcesCollected = currentRunResources,
                BonusResourcesCollected = CurrentRunBonusResources,
                EnemiesKilled = CurrentRunKills,
                DamageDealtDouble = currentRunDamageDealt,
                DamageTakenDouble = currentRunDamageTaken,
#pragma warning disable CS0618 // Type or member is obsolete
                DamageDealt = (float)currentRunDamageDealt,
#pragma warning restore CS0618 // Type or member is obsolete
#pragma warning disable CS0618 // Type or member is obsolete
                DamageTaken = (float)currentRunDamageTaken
#pragma warning restore CS0618 // Type or member is obsolete
            };

        public void AbandonRun()
        {
            if (!RunInProgress)
                return;
            var duration = Time.unscaledTime - runStartTime;
            LastRunDuration = duration;
            SessionDuration += duration;
            var durationForRates = runScaledDuration > 0f ? runScaledDuration : duration;
            UpdateBestResourcePerMinute(durationForRates);
            var record = new GameData.RunRecord
            {
                Estimated = estimatedSeconds > 0, ActiveSeconds = activeSeconds, StartingDistance = runStartingDistance,
                EchoTasks = echoTasks, EchoKills = echoKills,
                RunNumber = nextRunNumber,
                MapType = currentMapKey,
                Duration = duration,
                Distance = CurrentRunDistance,
                TasksCompleted = currentRunTasks,
                ResourcesCollected = currentRunResources,
                BonusResourcesCollected = CurrentRunBonusResources,
                EnemiesKilled = CurrentRunKills,
                DamageDealtDouble = currentRunDamageDealt,
                DamageTakenDouble = currentRunDamageTaken,
#pragma warning disable CS0618 // Type or member is obsolete
                DamageDealt = (float)currentRunDamageDealt,
#pragma warning restore CS0618 // Type or member is obsolete
#pragma warning disable CS0618 // Type or member is obsolete
                DamageTaken = (float)currentRunDamageTaken,
#pragma warning restore CS0618 // Type or member is obsolete
                Died = false,
                Reaped = false,
                Abandoned = true
            };

            AddRunRecord(record);
            LastRunSteps = CurrentRunSteps;
            var map = GetOrCreateCurrentMapStats();
            if (map != null)
                if (CurrentRunDistance > map.LongestTrekDouble)
                    map.LongestTrekDouble = CurrentRunDistance;
            nextRunNumber++;
            OnRunEnded?.Invoke(false);
            UpdateMostKillsStats();
            ResetCurrentRun();
            // After state resets, broadcast a global run-ended event
            RunEnded();
        }

        private static bool IsHalloweenMap(string mapKey)
        {
            return !string.IsNullOrEmpty(mapKey) && string.Equals(mapKey, HalloweenMapKey, StringComparison.OrdinalIgnoreCase);
        }

        private void Update()
        {
            if (!RunInProgress) return;

            var delta = Time.unscaledDeltaTime;
            if (delta <= 0f) return;

            runScaledDuration += delta * GetNormalizedTimeScale();
            var gm = TimelessEchoes.GameManager.Instance;
            if (Time.timeScale > 0 && gm && !gm.HeroIsDead && !gm.RunLoadingActive &&
                Blindsided.SaveData.StaticReferences.ActiveNpcMeetings.Count == 0) activeSeconds += delta;
        }

        private static float GetNormalizedTimeScale()
        {
            var manager = BuffManager.Instance;
            var baseScale = manager != null ? Mathf.Max(0.0001f, manager.BaseTimeScale) : 1f;
            var effectiveScale = Mathf.Max(0f, Time.timeScale);
            return baseScale > 0f ? effectiveScale / baseScale : 1f;
        }

        private void UpdateMostKillsStats()
        {
            if (CurrentRunKills <= 0) return;

            var map = GetOrCreateCurrentMapStats();
            var updated = false;
            if (map != null && CurrentRunKills > map.MostKillsSingleRun)
            {
                map.MostKillsSingleRun = CurrentRunKills;
                updated = true;
            }

            if (currentRunScalingMode == TimelessEchoes.GameManager.MapScalingMode.KillBased && IsHalloweenMap(currentMapKey) && CurrentRunKills > MostKillsSingleRun)
            {
                MostKillsSingleRun = CurrentRunKills;
                updated = true;
            }

            if (updated)
                SaveState();
        }

        private void ResetCurrentRun()
        {
            activeSeconds = runStartingDistance = estimatedSeconds = 0; echoTasks = echoKills = 0; taskRemainder = killRemainder = 0;
            CurrentRunDistance = 0f;
            currentRunTasks = 0;
            currentRunResources = 0;
            CurrentRunBonusResources = 0;
            CurrentRunKills = 0;
            currentRunDamageDealt = 0f;
            currentRunDamageTaken = 0f;
            lastHeroPos = Vector3.zero;
            runScaledDuration = 0f;
            runStartTime = Time.unscaledTime;
            RunInProgress = false;
            currentMapKey = null;
            currentRunScalingMode = TimelessEchoes.GameManager.MapScalingMode.DistanceBased;
            currentRunResourceAmounts.Clear();
            CurrentRunSteps = 0f;
#if !DISABLESTEAMWORKS
            SteamStatsUpdater.Instance?.UpdateStats();
#endif
        }

        /// <summary>
        ///     Resets session aggregates that span multiple runs until returning to town.
        ///     Call this before the first run of a session begins.
        /// </summary>
        public void BeginSession()
        {
            SessionDeaths = 0;
            SessionKills = 0;
            SessionDamageDealt = 0;
            SessionReaps = 0;
            SessionSteps = 0f;
            SessionDuration = 0f;
        }
    }
}
