#if !(UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX || STEAMWORKS_WIN || STEAMWORKS_LIN_OSX)
#define DISABLESTEAMWORKS
#endif

using TimelessEchoes.UI.Toolkit;

using System;
using System.Collections;
using System.Collections.Generic;
using Blindsided.SaveData;
using Blindsided.Utilities;
using Pathfinding;
using References.UI;
using Sirenix.OdinInspector;
using TimelessEchoes.Audio;
using TimelessEchoes.Buffs;
using TimelessEchoes.Enemies;
using TimelessEchoes.Hero;
using TimelessEchoes.MapGeneration;
using TimelessEchoes.NPC;
using TimelessEchoes.Stats;
using TimelessEchoes.Tasks;
using TimelessEchoes.UI;
using TimelessEchoes.Upgrades;
using TimelessEchoes.Utilities;
using TMPro;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Blindsided.Utilities.Pooling;
using static TimelessEchoes.Quests.QuestUtils;
using static TimelessEchoes.TELogger;
using EventHandler = Blindsided.EventHandler;

namespace TimelessEchoes
{
    /// <summary>
    ///     Controls map generation, camera switching and UI visibility.
    /// </summary>
    public partial class GameManager : Singleton<GameManager>
    {
        public static MapGenerationConfig CurrentGenerationConfig { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => CurrentGenerationConfig = null;

        [TitleGroup("Prefabs")] [SerializeField]
        private GameObject mapPrefab;

        [TitleGroup("Prefabs")] [SerializeField]
        private GameObject gravestonePrefab;

        [TitleGroup("Prefabs")] [SerializeField]
        private GameObject reaperPrefab;

        [TitleGroup("Prefabs")] [SerializeField]
        private GameObject echoPrefab;

        [TitleGroup("Prefabs")] [SerializeField]
        private Vector3 reaperSpawnOffset = Vector3.zero;

        [TitleGroup("UI")] [TitleGroup("UI/General")] [SerializeField]
        private Button returnToTavernButton;

        [TitleGroup("UI/General")] [SerializeField]
        private TMP_Text returnToTavernText;

        [TitleGroup("UI/General")] [SerializeField]
        private TMP_Text retreatBonusText;

        [TitleGroup("UI/General")] [TitleGroup("UI/General")] [SerializeField] [Min(0f)]
        private float bonusPercentPerKill = 2f;

        [TitleGroup("UI/General")] [SerializeField]
        private GameObject tavernUI;

        [TitleGroup("UI/General")] [SerializeField]
        private GameObject mapUI;
        public bool IsInTown { get; private set; } = true;
        public bool IsMapUIVisible => !IsInTown;

        [TitleGroup("UI/General")] public MapUI mapUIInstance;

        [TitleGroup("UI/General")] [SerializeField]
        private RunResourceTrackerUI runResourceTracker;

        [TitleGroup("UI/General")] [SerializeField]
        private RunCalebUIReferences runCalebUI;

        [TitleGroup("UI/General")] [SerializeField]
        private Transform meetingParent;

        [TitleGroup("UI/General")] [SerializeField]
        private GameObject savesObject;

        [TitleGroup("UI/General")] [SerializeField]
        private GameObject savesHiddenObject;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private GameObject deathWindow;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private Button deathRunButton;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private Button deathReturnButton;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private SlicedFilledImage deathTimerImage;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private TMP_Text deathText;

        [TitleGroup("UI/Death Window")] [SerializeField]
        private float deathWindowDuration = 20f;

        [TitleGroup("UI/General")] [SerializeField]
        public string mildredQuestId;

        public GameObject ReaperPrefab => reaperPrefab;
        public GameObject EchoPrefab => echoPrefab;
        public GameObject GravestonePrefab => gravestonePrefab;
        public Vector3 ReaperSpawnOffset => reaperSpawnOffset;
        public Transform MeetingParent => meetingParent;
        public GameObject CurrentMap { get; private set; }
        public bool RunLoadingActive => runLoadingActive;

        public float BonusPercentPerKill => bonusPercentPerKill;
        public float ResourceBonusPercent => Mathf.Clamp((statTracker ? statTracker : GameplayStatTracker.Instance)?.SessionKills * bonusPercentPerKill ?? 0f, 0f, 900f);
        public float ResourceMultiplier => 1f + ResourceBonusPercent * .01f;

        public event Action HeroDied;

        [TitleGroup("Map Generation")] [SerializeField] [Min(1)]
        private int killLevelIncreasePerTier = 10;

        [TitleGroup("Map Generation")] [SerializeField]
        private List<MapGenerationButton> generationButtons = new();

        public enum MapScalingMode
        {
            DistanceBased,
            KillBased
        }

        private MapScalingMode currentScalingMode = MapScalingMode.DistanceBased;
        private int currentKillsPerLevel = 25;

        public MapScalingMode CurrentScalingMode => currentScalingMode;
        public bool IsKillScalingMode => currentScalingMode == MapScalingMode.KillBased;
        public int CurrentKillsPerLevel => currentKillsPerLevel;
        public int KillLevelIncreasePerTier => Mathf.Max(1, killLevelIncreasePerTier);


        public bool TryGetKillProgress(out int totalKills, out int killsRequiredForNextLevel, out int currentKillLevel)
        {
            totalKills = 0;
            killsRequiredForNextLevel = 0;
            currentKillLevel = 1;

            if (!IsKillScalingMode || currentKillsPerLevel <= 0)
                return false;

            var trackerInstance = statTracker != null ? statTracker : GameplayStatTracker.Instance;
            if (trackerInstance == null)
                return false;

            totalKills = trackerInstance.CurrentRunKills;
            killsRequiredForNextLevel = Mathf.Max(1, currentKillsPerLevel);
            currentKillLevel = totalKills / killsRequiredForNextLevel + 1;
            return true;
        }

        // Cached UI state to avoid per-frame string/flag updates
        private bool _lastReturnToTavernInteractable;
        private string _lastReturnToTavernText;
        private string _lastRetreatBonusText;

        private void RefreshRunButtonsUI()
        {
            // Compute shared state
            var heroActive = hero != null && hero.gameObject.activeSelf && !heroDead;

            if (returnToTavernButton != null)
            {
                if (_lastReturnToTavernInteractable != heroActive)
                {
                    returnToTavernButton.interactable = heroActive;
                    _lastReturnToTavernInteractable = heroActive;
                }

                if (returnToTavernText != null)
                {
                    string desired;
                    if (retreatQueued)
                        desired = ToolkitLocalization.Text("run.retreating", "Retreating...");
                    else if (hero != null && hero.InCombat)
                        desired = ToolkitLocalization.Text("run.queue-retreat", "Queue Retreat");
                    else
                        desired = ToolkitLocalization.Text("run.return-town", "Return To Town");

                    if (!string.Equals(_lastReturnToTavernText, desired))
                    {
                        returnToTavernText.text = desired;
                        _lastReturnToTavernText = desired;
                    }
                }

                if (retreatBonusText != null)
                {
                    string desired;
                    if (heroActive && hero != null)
                    {
                        var multiplier = ResourceMultiplier;
                        desired = retreatQueued && hero.InCombat
                            ? ToolkitLocalization.Text("run.retreat-queued-multiplier", "Retreat queued · ×{0:0.##}", multiplier)
                            : ToolkitLocalization.Text("run.resource-multiplier", "Resources ×{0:0.##}", multiplier);
                    }
                    else
                    {
                        desired = ToolkitLocalization.Text("run.resource-multiplier", "Resources ×{0:0.##}", ResourceMultiplier);
                    }

                    if (!string.Equals(_lastRetreatBonusText, desired))
                    {
                        retreatBonusText.text = desired;
                        _lastRetreatBonusText = desired;
                    }
                }
            }

        }

        [SerializeField] private float fadeDuration = 1f;

        [Header("Cameras")] [SerializeField] private CinemachineCamera tavernCamera;

        private CloudSpawner cloudSpawner;

        private bool runEndedByDeath;
        private bool runEndedByReaper;
        private bool heroDead;
        private Coroutine deathWindowCoroutine;
        private HeroController hero;
        private CinemachineCamera mapCamera;
        private TaskController taskController;
        private NpcObjectStateController npcObjectStateController;
        private LocationObjectStateController locationObjectStateController;
        private GameplayStatTracker statTracker;
        private Action<bool> runEndedAction;

        // Presentation state is available independently of the legacy Canvas controls.
        public bool RetreatQueued => retreatQueued;
        public bool HeroIsDead => heroDead;
        public bool RunEndedByReaper => runEndedByReaper;
        public bool DeathPromptVisible { get; private set; }
        public static bool SkipRestartCountdown
        {
            get => PlayerPrefs.GetInt("Gameplay.SkipRestartCountdown", 0) == 1;
            set { PlayerPrefs.SetInt("Gameplay.SkipRestartCountdown", value ? 1 : 0); PlayerPrefs.Save(); }
        }
        public float DeathPromptProgress { get; private set; }
        public bool FirstReapReturnPending => heroDead && runEndedByReaper && Blindsided.Oracle.oracle?.saveData?.General.FirstReapTownVisited == false;
        public bool FirstReapDialoguePending => FirstReapReturnPending && !StaticReferences.CompletedNpcTasks.Contains("FirstReapIntroduction");
        public bool IvanReturnPending => StaticReferences.CompletedNpcTasks.Contains("Ivan1") && !TimelessEchoes.Quests.QuestUtils.QuestCompleted("Meeting Ivan");
        public void RequestRetreat() => OnReturnToTavernButton();
        public void RequestRestartAfterDeath() => OnDeathRunButton();
        public void RequestReturnAfterDeath() => OnDeathReturnButton();

        public void WaitForIvanReturn(Transform speaker)
        {
            if (hero && CurrentMap && IvanReturnPending)
                StartCoroutine(AwaitIvanReturn(speaker, hero, CurrentMap));
        }

        private IEnumerator AwaitIvanReturn(Transform speaker, HeroController player, GameObject map)
        {
            // Continue the conversation's standing pose until the player uses
            // Return To Town. The dialogue camera is already free to restore.
            using (player.BeginNpcConversation(speaker))
                while (player && CurrentMap == map && !IsInTown && !heroDead && IvanReturnPending)
                    yield return null;
        }

        private bool retreatQueued;
        private bool returningToTown;

        // Track whether the run resource tracker should reset on the next run
        private bool resetRunResourceTracker = true;
        private readonly Dictionary<Button, UnityAction> _buttonActions = new();

        [SerializeField] private float statsUpdateInterval = 0.1f;
        private float nextStatsUpdateTime;

        [SerializeField] private float startingDistance;
        [SerializeField] private GameObject runLoadingOverlay;
        [SerializeField] private SlicedFilledImage runLoadingProgress;
        [SerializeField] private float warpDuration = 1f;
        private bool runLoadingActive;

        // Auto-restart on stall settings
        [TitleGroup("Run Stall Monitor")] [SerializeField]
        private bool enableStallAutoRestart = true;

        [TitleGroup("Run Stall Monitor")] [SerializeField] [Min(1f)]
        private float stallTimeoutSeconds = 60f;

        [TitleGroup("Run Stall Monitor")] [SerializeField] [Min(0.1f)]
        private float stallCheckIntervalSeconds = 5f;

        [TitleGroup("Run Stall Monitor")] [SerializeField] [Min(0f)]
        private float stallDistanceEpsilon = 0.01f;

        private Coroutine stallMonitorCoroutine;
        private Coroutine runButtonsUICoroutine;
        private float lastObservedRunDistance;
        private float lastRunDistanceChangeTime;

        private bool pendingAutoRestartFromStall;

        // One-shot watchdog to ensure the death UI or auto-return engages after hero death.
        private float deathUiFailsafeCheckAt = -1f;

        private void UpdateGenerationButtonStats()
        {
            if (statTracker == null) return;
            foreach (var entry in generationButtons)
            {
                if (entry?.Config == null) continue;
                var stats = statTracker.GetMapStats(entry.Config) ?? new GameData.MapStatistics();
                if (entry.StatsUI != null && entry.StatsUI.distanceLongestTasksText != null)
                {
                    var dist = CalcUtils.FormatNumber(stats.StepsAsDouble, true);
                    var longest = CalcUtils.FormatNumber(stats.LongestTrekAsDouble, true);
                    var tasks = CalcUtils.FormatNumber(stats.TasksCompleted, true);
                    var resources = CalcUtils.FormatNumber(stats.ResourcesGathered, true);
                    var mostKills = CalcUtils.FormatNumber(stats.MostKillsSingleRun, true);
                    var isKillScaling = entry.ScalingMode == MapScalingMode.KillBased;
                    entry.StatsUI.distanceLongestTasksText.text = isKillScaling
                        ? ToolkitLocalization.Text("map.stats.kills", "Steps Taken: {0}\nMost Kills: {1}\nTasks Completed: {2}\nResources Gathered: {3}", dist, mostKills, tasks, resources)
                        : ToolkitLocalization.Text("map.stats.distance", "Steps Taken: {0}\nLongest Run: {1}\nTasks Completed: {2}\nResources Gathered: {3}", dist, longest, tasks, resources);
                }

                if (entry.StatsUI != null && entry.StatsUI.killsDamageDeathsText != null)
                {
                    var kills = CalcUtils.FormatNumber(stats.Kills, true);
                    var dealt = CalcUtils.FormatNumber(stats.DamageDealtAsDouble, true);
                    var deaths = CalcUtils.FormatNumber(stats.Deaths, true);
                    var taken = CalcUtils.FormatNumber(stats.DamageTakenAsDouble, true);
                    entry.StatsUI.killsDamageDeathsText.text =
                        ToolkitLocalization.Text("map.stats.combat", "Kills: {0}\nDamage Dealt: {1}\nDeaths: {2}\nDamage Taken: {3}", kills, dealt, deaths, taken);
                }
            }
        }

        protected override void Awake()
        {
            base.Awake();
            if (Instance != this) return;
            EventHandler.OnSaveData += SaveActiveRun;
            EventHandler.OnLoadData += LoadActiveRun;
            EventHandler.ApplicationBackgrounded += EnterRunBackground;
            EventHandler.ApplicationForegrounded += ExitRunBackground;
            EventHandler.ApplicationBackgrounded += WatchPhoneBackgrounded;
            EventHandler.ApplicationForegrounded += WatchPhoneForegrounded;
            cloudSpawner = CloudSpawner.Instance;
            foreach (var entry in generationButtons)
            {
                if (entry?.Button == null) continue;
                var cfg = entry.Config;
                UnityAction action = () => BeginAdventure(cfg);
                entry.Button.onClick.AddListener(action);
                _buttonActions.Add(entry.Button, action);
            }

            if (returnToTavernButton != null)
                returnToTavernButton.onClick.AddListener(OnReturnToTavernButton);
            if (deathRunButton != null)
                deathRunButton.onClick.AddListener(OnDeathRunButton);
            if (deathReturnButton != null)
                deathReturnButton.onClick.AddListener(OnDeathReturnButton);
            npcObjectStateController = NpcObjectStateController.Instance;
            if (npcObjectStateController == null)
                Log("NpcObjectStateController missing", TELogCategory.General, this);
            locationObjectStateController = LocationObjectStateController.Instance;
            if (locationObjectStateController == null)
                Log("LocationObjectStateController missing", TELogCategory.General, this);
            statTracker = GameplayStatTracker.Instance;
            if (statTracker == null)
            {
                Log("GameplayStatTracker missing", TELogCategory.General, this);
            }
            else
            {
                runEndedAction = _ => UpdateGenerationButtonStats();
                statTracker.OnRunEnded += runEndedAction;
            }
        }

        protected override void OnDestroy()
        {
            if (hardcorePaused) Time.timeScale = hardcorePreviousTimeScale;
            EventHandler.OnSaveData -= SaveActiveRun;
            EventHandler.OnLoadData -= LoadActiveRun;
            EventHandler.ApplicationBackgrounded -= EnterRunBackground;
            EventHandler.ApplicationForegrounded -= ExitRunBackground;
            EventHandler.ApplicationBackgrounded -= WatchPhoneBackgrounded;
            EventHandler.ApplicationForegrounded -= WatchPhoneForegrounded;
            base.OnDestroy();
            if (returnToTavernButton != null)
                returnToTavernButton.onClick.RemoveListener(OnReturnToTavernButton);
            if (deathRunButton != null)
                deathRunButton.onClick.RemoveListener(OnDeathRunButton);
            if (deathReturnButton != null)
                deathReturnButton.onClick.RemoveListener(OnDeathReturnButton);
            foreach (var pair in _buttonActions)
                if (pair.Key != null)
                    pair.Key.onClick.RemoveListener(pair.Value);
            _buttonActions.Clear();
            if (statTracker != null && runEndedAction != null)
            {
                statTracker.OnRunEnded -= runEndedAction;
                runEndedAction = null;
            }
        }

        private void Start()
        {
            IsInTown = true;
            tavernUI?.SetActive(true);
            mapUI?.SetActive(false);
            savesObject?.SetActive(true);
            savesHiddenObject?.SetActive(false);
#if !DISABLESTEAMWORKS
            RichPresenceManager.Instance?.SetInTown();
#endif
            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);
            if (returnToTavernText != null)
                returnToTavernText.text = ToolkitLocalization.Text("run.return-town", "Return To Town");
            npcObjectStateController?.UpdateObjectStates();
            locationObjectStateController?.UpdateObjectStates();

            UpdateGenerationButtonStats();
            nextStatsUpdateTime = Time.time + statsUpdateInterval;
            ApplyHardcoreState();
            // Initialize cached UI state immediately
            RefreshRunButtonsUI();
        }

        private void OnEnable()
        {
            ToolkitLocalization.Changed += RefreshLocalizedRunLabels;
            // Run controls are refreshed by ToolkitRunScreen; no hidden uGUI polling.
        }

        private void OnDisable()
        {
            ToolkitLocalization.Changed -= RefreshLocalizedRunLabels;
            if (runButtonsUICoroutine != null)
            {
                StopCoroutine(runButtonsUICoroutine);
                runButtonsUICoroutine = null;
            }
        }

        private void RefreshLocalizedRunLabels()
        {
            RefreshRunButtonsUI();
            UpdateGenerationButtonStats();
        }

        private IEnumerator RunButtonsUICoroutine()
        {
            var wait = new WaitForSecondsRealtime(0.1f);
            while (true)
            {
                RefreshRunButtonsUI();
                yield return wait;
            }
        }

        private void Update()
        {
            UpdateBackgroundPrototype();
            UpdateWatchCompanion();
            if (Time.time >= nextStatsUpdateTime)
            {
                UpdateGenerationButtonStats();
                nextStatsUpdateTime = Time.time + statsUpdateInterval;
            }

            // UI refresh handled by RunButtonsUICoroutine

            if (retreatQueued && hero != null && !hero.InCombat)
            {
                retreatQueued = false;
                StartCoroutine(ReturnToTavernRoutine());
            }

            // Death UI failsafe: if the hero is dead but neither the death window nor the
            // tavern UI is visible after a short delay, re-trigger the expected flow.
            if (heroDead && deathUiFailsafeCheckAt > 0f && Time.time >= deathUiFailsafeCheckAt)
            {
                var deathWindowActive = DeathPromptVisible;
                var tavernActive = IsInTown;
                if (!deathWindowActive && !tavernActive)
                {
                    if (retreatQueued)
                    {
                        retreatQueued = false;
                        StartCoroutine(ReturnToTavernRoutine());
                    }
                    else
                    {
                        if (deathWindowCoroutine == null)
                            deathWindowCoroutine = StartCoroutine(DeathWindowRoutine());
                    }

                    // Check again in case the first attempt is interrupted by ordering.
                    deathUiFailsafeCheckAt = Time.time + 2f;
                }
                else
                {
                    // Flow engaged; stop checking.
                    deathUiFailsafeCheckAt = -1f;
                }
            }
        }

        private void HideTooltip()
        {
            var tooltip = FindAnyObjectByType<TooltipUIReferences>();
            if (tooltip != null)
                tooltip.gameObject.SetActive(false);
        }


        private void OnReturnToTavernButton()
        {
            if (hero != null && hero.InCombat)
            {
                retreatQueued = true;
                if (returnToTavernText != null)
                    returnToTavernText.text = ToolkitLocalization.Text("run.retreating", "Retreating...");
                if (retreatBonusText != null)
                {
                    var multiplier = ResourceMultiplier;
                    retreatBonusText.text = ToolkitLocalization.Text("run.retreat-queued-multiplier", "Retreat queued · ×{0:0.##}", multiplier);
                }
            }
            else
            {
                StartCoroutine(ReturnToTavernRoutine());
            }
        }

        public void AbandonRun()
        {
            StartCoroutine(ReturnToTavernRoutine(true));
        }

        /// <summary>Starts an authored map with the same music and scaling used by its original button.</summary>
        public bool BeginAdventure(MapGenerationConfig config) => BeginAdventure(config, null);

        private bool BeginAdventure(MapGenerationConfig config, RunSaveData resume)
        {
            if (HardcoreFallen) return false;
            if (runLoadingActive) return false;
            if (TimelessEchoes.Characters.CharacterCreation.Required) return false;
            if (resume == null && IsInTown && UI.Toolkit.ToolkitOrinIntroduction.EvaTapTarget) return false;
            if (resume == null && (UI.Toolkit.BuffIntroductionGuidance.Active || UI.Toolkit.BuffIntroductionGuidance.Eligible)) return false;
            if (config == null) return false;
            foreach (var entry in generationButtons)
            {
                if (entry?.Config != config) continue;
                currentScalingMode = entry.ScalingMode;
                currentKillsPerLevel = Mathf.Max(1, entry.KillsPerLevel);
                AudioManager.Instance.PlayMusic(entry.MusicTrack, fadeDuration);
                StartRun(config, resume);
                return true;
            }
            return false;
        }

        private void StartRun(MapGenerationConfig config, RunSaveData resume = null)
        {
            CurrentGenerationConfig = config;
            cloudSpawner?.SetAllowClouds(config == null || config.allowClouds);
            TownWindowManager.Instance?.CloseAllWindows();
            StartRun(resume);
        }

        private void StartRun(RunSaveData resume = null)
        {
            if (HardcoreFallen) return;
            if (runLoadingActive) return;
            // Stop old actors before resetting counters. Keep the old navigation graph
            // alive until CleanupMapRoutine has returned its pooled objects.
            if (hero) hero.gameObject.SetActive(false);
            DestroyAllEchoes();
            HideTooltip();
            cloudSpawner?.SetAllowClouds(CurrentGenerationConfig == null || CurrentGenerationConfig.allowClouds);
            // Stop any ongoing taskbar flashing when a new run begins
            FindAnyObjectByType<TaskbarFlasher>()?.StopFlashing();
            heroDead = false;
            retreatQueued = false;
            savesObject?.SetActive(false);
            savesHiddenObject?.SetActive(true);
            if (returnToTavernText != null)
                returnToTavernText.text = ToolkitLocalization.Text("run.return-town", "Return To Town");
#if !DISABLESTEAMWORKS
            RichPresenceManager.Instance?.SetInRun();
#endif
            if (resume == null && runEndedByDeath && statTracker != null)
                statTracker.EndRun(true, runEndedByReaper);
            Log("Run starting", TELogCategory.Run, this);
            runEndedByDeath = false;
            runEndedByReaper = false;
            if (deathWindowCoroutine != null)
            {
                StopCoroutine(deathWindowCoroutine);
                deathWindowCoroutine = null;
            }

            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);
            // Starting a new run: no cooldowns from previous state
            BuffManager.Instance?.ClearActiveBuffs();
            BuffManager.Instance?.UpdateDistance(0f);
            // Delay buff ticking until the map fully initializes
            BuffManager.Instance?.Pause();
            // If this is the first run of a session (tavern was active), reset session aggregates
            if (resume == null && statTracker != null && IsInTown)
                statTracker.BeginSession();
            if (resume != null)
            {
                statTracker?.RestoreRunState(resume.Stats, CurrentGenerationConfig, currentScalingMode);
                runResourceTracker?.RestoreRunState(resume.Loot);
                resetRunResourceTracker = false;
            }
            else
            {
                statTracker?.BeginRun(CurrentGenerationConfig, currentScalingMode);
                if (resetRunResourceTracker)
                {
                    runResourceTracker?.BeginRun();
                    resetRunResourceTracker = false;
                }
            }
            var startX = resume?.Distance ?? GetRunStartingDistance();
            loadingRun = resume ?? CaptureRun(startX, 1f);
            var routine = StartRunRoutine(startX, resume);
            StartCoroutine(resume == null ? routine : RunRestoreRoutine(routine));
        }

        private IEnumerator StartRunRoutine(float startX, RunSaveData resume)
        {
            SetRunLoadingVisible(true);
            UpdateRunLoadingProgress(0f);
            yield return null; // Present the loading overlay before teardown/instantiation.
            yield return CleanupMapRoutine(true);

            if (statTracker == null)
            {
                statTracker = GameplayStatTracker.Instance;
                if (statTracker == null)
                    Log("GameplayStatTracker missing", TELogCategory.General, this);
            }

            CurrentMap = Instantiate(mapPrefab);
            loadedMapConfig = CurrentGenerationConfig;
            taskController = CurrentMap.GetComponentInChildren<TaskController>();
            if (taskController == null)
            {
                SetRunLoadingVisible(false);
                yield break;
            }

            var segmentedGenerator = CurrentMap.GetComponentInChildren<SegmentedMapGenerator>();
            segmentedGenerator?.SetStartingDistance(startX);

            hero = taskController.hero;
            if (hero != null)
            {
                // Ensure the main hero is never misflagged as an echo due to any lingering echo arming
                // Ensure the spawned hero is registered as the main Instance
                // (HeroController now manages the singleton directly)
                // No echo-arming needed with the dedicated Echo prefab approach
                // and the absence of echo flags on HeroController.
                // Force assignment for safety in case multiple loaded.
                if (hero != null)
                {
                    var controller = hero.GetComponent<HeroController>();
                    if (controller != null)
                    {
                        // Reassign singleton if needed
                        var _ = controller;
                    }
                }
                hero.gameObject.SetActive(true);
                hero.SetActiveState(false);
                var startupInput = hero.GetComponent<PlayerInput>();
                if (startupInput != null)
                    startupInput.enabled = false;
                var hp = hero.GetComponent<HeroHealth>();
                if (hp != null)
                {
                    hp.Init((int)hp.MaxHealth);
                    hp.OnDeath += OnHeroDeath;
                    if (runCalebUI == null)
                        runCalebUI = FindAnyObjectByType<RunCalebUIReferences>();
                    if (runCalebUI != null)
                        hp.HealthBar = runCalebUI.healthBar;
                }

                if (CurrentGenerationConfig != null)
                {
                    var heroPos = hero.transform.position;
                    heroPos.y = CurrentGenerationConfig.heroStartY;
                    if (resume != null) heroPos.x = startX;
                    hero.transform.position = heroPos;
                }

                // Force stat refresh at run start
                TimelessEchoes.Hero.HeroStatSystem.ForceRunStartRefresh();
            }

            EnableMildred();

            Physics2D.SyncTransforms();
            yield return null;


            mapCamera = taskController.MapCamera;
            if (mapCamera != null)
            {
                // Snap the camera to the hero's position so there is no
                // visible panning when the run begins.
                if (hero != null)
                {
                    var camPos = hero.transform.position;
                    camPos += mapCamera.transform.rotation * Vector3.forward * -10f;
                    mapCamera.ForceCameraPosition(camPos, mapCamera.transform.rotation);
                }

                mapCamera.Priority = 10;
            }

            if (tavernCamera != null)
                tavernCamera.gameObject.SetActive(false);
            if (mapCamera != null)
            {
                mapCamera.gameObject.SetActive(true);
                cloudSpawner?.ResetClouds(false);
            }

            GameplayAnalytics.StartRun(IsInTown, resume != null, statTracker ? statTracker.MaxRunDistance : 0);
            if (resume == null && CurrentGenerationConfig && CurrentGenerationConfig.name == "Mines")
                GameplayAnalytics.First("mines");
            IsInTown = false;
            tavernUI?.SetActive(false);
            mapUI?.SetActive(true);
            if (runCalebUI == null)
                runCalebUI = FindAnyObjectByType<RunCalebUIReferences>();
            if (runCalebUI != null)
                runCalebUI.gameObject.SetActive(true);
            npcObjectStateController?.UpdateObjectStates();
            locationObjectStateController?.UpdateObjectStates();

            yield return AwaitInitialGeneration(segmentedGenerator);

            if (resume != null)
            {
                // Fresh surroundings need a fresh walkable spawn, not the old map's Y position.
                var nearest = AstarPath.active?.GetNearest(hero.transform.position, NearestNodeConstraint.Walkable);
                if (nearest.HasValue && nearest.Value.node != null)
                    hero.transform.position = nearest.Value.position;
                BuffManager.Instance?.Pause();
                BuffManager.Instance?.RestoreRunState(resume.Buffs);
                HeroStatSystem.ForceRunStartRefresh();
                var health = hero.GetComponent<HeroHealth>();
                if (health)
                {
                    health.ApplyMaxHealthChange(Mathf.RoundToInt(HeroStatSystem.GetSnapshot().maxHealth));
                    health.SetCurrentHealthSilently(health.MaxHealth * resume.HealthFraction);
                }
            }
            yield return FastForwardStart(resume != null ? hero.transform.position.x : startX, resume?.Dead != true);

            // Initialize distance and buff state immediately after restart to avoid 0% stalls
            if (statTracker != null && hero != null)
            {
                statTracker.RecordHeroPosition(hero.transform.position);
                BuffManager.Instance?.UpdateDistance(statTracker.CurrentRunDistance);
#if !DISABLESTEAMWORKS
                RichPresenceManager.Instance?.UpdateDistance(statTracker.CurrentRunDistance);
#endif
            }

            if (resume?.Dead == true)
            {
                hero.gameObject.SetActive(false);
                if (gravestonePrefab && CurrentMap)
                    Instantiate(gravestonePrefab, hero.transform.position, Quaternion.identity, CurrentMap.transform);
                retreatQueued = resume.ReturnQueued;
                PresentDeath(resume.Reaped);
                FinishRunLoading(restored: true);
                yield break;
            }

            retreatQueued = resume?.ReturnQueued == true;
            BuffManager.Instance?.Resume();
            if (resume != null && IvanReturnPending) WaitForIvanReturn(null);
            FinishRunLoading(restored: resume != null);

            var firstEchoLesson = FindAnyObjectByType<UI.Toolkit.ToolkitOrinIntroduction>();
            if (firstEchoLesson && UI.Toolkit.BuffIntroductionGuidance.Stage == 3)
                yield return firstEchoLesson.TeachFirstEchoCast();

            // Start monitoring for stalled distance after run begins
            if (stallMonitorCoroutine != null)
            {
                StopCoroutine(stallMonitorCoroutine);
                stallMonitorCoroutine = null;
            }

            if (enableStallAutoRestart)
                stallMonitorCoroutine = StartCoroutine(MonitorRunStallRoutine());

            if (CurrentGenerationConfig != null && CurrentGenerationConfig.entryIntroduction != null)
            {
                if (CurrentMap == null) yield break;
                yield return CurrentGenerationConfig.entryIntroduction.ShowAndWait(CurrentMap.transform);
                if (CurrentMap == null) yield break;
            }

        }

        private void FinishRunLoading(bool restored)
        {
            if (restored) Blindsided.Oracle.oracle?.CompleteRunRestore();
            loadingRun = null;
            SetRunLoadingVisible(false);
            UpdateRunLoadingProgress(0f);
        }

        private float GetRunStartingDistance()
        {
            var entry = CurrentGenerationConfig ? CurrentGenerationConfig.entryIntroduction : null;
            var distance = entry ? Mathf.Max(startingDistance, entry.StartingInset) : startingDistance;
            return UI.Toolkit.BuffIntroductionGuidance.Stage == 3 ? Mathf.Max(distance, 4) : distance;
        }

        private IEnumerator FastForwardStart(float startX, bool activateHero = true)
        {
            if (hero == null)
                yield break;

            var playerInput = hero.GetComponent<PlayerInput>();
            if (playerInput != null)
                playerInput.enabled = false;
            hero.SetActiveState(false);

            var startPos = hero.transform.position;
            if (warpDuration > 0f)
            {
                var speed = Mathf.Abs(startX - startPos.x) / warpDuration;
                var elapsed = 0f;
                while (elapsed < warpDuration && !Mathf.Approximately(hero.transform.position.x, startX))
                {
                    var pos = hero.transform.position;
                    pos.x = Mathf.MoveTowards(pos.x, startX, speed * Time.deltaTime);
                    hero.transform.position = pos;
                    elapsed += Time.deltaTime;
                    yield return null;
                }
            }

            var finalPos = hero.transform.position;
            finalPos.x = startX;
            hero.transform.position = finalPos;

            yield return null;

            taskController?.RemoveTasksLeftOf(hero.transform.position.x);

            var enemies = EnemyActivator.ActiveEnemies;
            if (enemies != null)
                for (var i = enemies.Count - 1; i >= 0; i--)
                {
                    var enemy = enemies[i];
                    if (enemy != null && enemy.transform.position.x < hero.transform.position.x)
                        Blindsided.Utilities.Pooling.PoolManager.Release(enemy.gameObject);
                }

            hero.SetActiveState(activateHero);
            if (playerInput != null)
                playerInput.enabled = activateHero;
        }

        private IEnumerator AwaitInitialGeneration(SegmentedMapGenerator generator)
        {
            if (generator == null)
            {
                UpdateRunLoadingProgress(1f);
                yield break;
            }

            void OnProgress(float value) => UpdateRunLoadingProgress(value);

            UpdateRunLoadingProgress(generator.InitialGenerationProgress);
            generator.InitialGenerationProgressed += OnProgress;
            try
            {
                yield return generator.WaitForInitialGeneration();
            }
            finally
            {
                generator.InitialGenerationProgressed -= OnProgress;
                UpdateRunLoadingProgress(1f);
            }
        }

        private void SetRunLoadingVisible(bool visible)
        {
            runLoadingActive = visible;
            if (runLoadingOverlay != null)
                runLoadingOverlay.SetActive(visible);
        }

        public float RunLoadingFraction { get; private set; }

        private void UpdateRunLoadingProgress(float normalized)
        {
            RunLoadingFraction = Mathf.Clamp01(normalized);
            if (runLoadingProgress != null)
                runLoadingProgress.fillAmount = Mathf.Clamp01(normalized);
        }

        private void OnHeroDeath()
        {
            if (HardcoreFallen) return;
            DestroyAllEchoes();
            heroDead = true;
            HeroDied?.Invoke();
            // Flash taskbar to get player's attention on death
            FindAnyObjectByType<TaskbarFlasher>()?.FlashNow();
            if (returnToTavernButton != null)
                returnToTavernButton.interactable = false;
            var distanceReaper = false;
            if (hero != null)
            {
                var hp = hero.GetComponent<HeroHealth>();
                distanceReaper = hp && hp.ReapedAtDistanceLimit;
                if (hp != null)
                    hp.OnDeath -= OnHeroDeath;

                var ai = hero.GetComponent<AIPath>();
                if (ai != null)
                    ai.enabled = false;

                if (!distanceReaper)
                {
                    hero.gameObject.SetActive(false);
                    if (gravestonePrefab != null && CurrentMap != null)
                        Instantiate(gravestonePrefab, hero.transform.position, Quaternion.identity,
                            CurrentMap.transform);
                }
            }

            AudioManager.Instance?.PlayHeroDeathClip();

            Log("Hero death", TELogCategory.Hero, this);

            if (statTracker == null)
            {
                statTracker = GameplayStatTracker.Instance;
                if (statTracker == null)
                    Log("GameplayStatTracker missing", TELogCategory.General, this);
            }

            // Only count a death if it was not caused by the distance reaper
            if (statTracker != null && !distanceReaper)
                statTracker.AddDeath();

            // On hero death: clear buffs without starting cooldowns, and clear any existing cooldowns
            BuffManager.Instance?.ClearActiveBuffs();
            BuffManager.Instance?.ResetCooldowns();
            // Prevent auto-buffing (and echo respawns) during the death window
            BuffManager.Instance?.Pause();

            if (!distanceReaper && FinishHardcoreDeath()) return;
            PresentDeath(distanceReaper);
        }

        private void PresentDeath(bool distanceReaper)
        {
            if (HardcoreFallen) { ApplyHardcoreState(); return; }
            heroDead = true;
            runEndedByDeath = true;
            runEndedByReaper = distanceReaper;
            if (deathText != null)
                deathText.text = distanceReaper ? ToolkitLocalization.Text("run.reaped", "You were reaped...") : ToolkitLocalization.Text("run.died", "You have Died...");

            if (retreatQueued)
            {
                retreatQueued = false;
                StartCoroutine(ReturnToTavernRoutine());
            }
            else
            {
                deathWindowCoroutine = StartCoroutine(DeathWindowRoutine());
            }

            // Engage failsafe in case UI does not appear due to timing/ordering on some setups.
            deathUiFailsafeCheckAt = Time.time + 1f;
        }

        private void OnDeathRunButton()
        {
            if (HardcoreFallen) return;
            if (FirstReapReturnPending || IvanReturnPending) return;
            if (deathWindowCoroutine != null)
                StopCoroutine(deathWindowCoroutine);
            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);
            if (deathText != null)
                deathText.text = string.Empty;
            StartRun();
            deathUiFailsafeCheckAt = -1f;
        }

        private void OnDeathReturnButton()
        {
            if (HardcoreFallen) return;
            if (FirstReapDialoguePending) return;
            if (deathWindowCoroutine != null)
                StopCoroutine(deathWindowCoroutine);
            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);
            if (deathText != null)
                deathText.text = string.Empty;
            StartCoroutine(ReturnToTavernRoutine());
            deathUiFailsafeCheckAt = -1f;
        }

        /// <summary>
        ///     Fallback invoked when the hero is reaped. If a retreat was queued,
        ///     force an immediate return to the tavern and mark the run as ended by
        ///     a reaper death. This guards against any edge cases where the death event flow is
        ///     interrupted (e.g., due to timing) and ensures the expected UX.
        /// </summary>
        public void EnsureAutoReturnOnReapIfQueued()
        {
            if (!retreatQueued)
                return;

            // Ensure state reflects a death by reaper
            heroDead = true;
            runEndedByDeath = true;
            runEndedByReaper = true;

            // Close any pending death window flow if it exists
            if (deathWindowCoroutine != null)
            {
                StopCoroutine(deathWindowCoroutine);
                deathWindowCoroutine = null;
            }

            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);

            // Start returning to tavern now
            StartCoroutine(ReturnToTavernRoutine());
        }

        /// <summary>
        ///     If, for any reason, the standard OnDeath event chain did not invoke
        ///     <see cref="OnHeroDeath" />, this method triggers it exactly once.
        /// </summary>
        public void ForceHandleHeroDeath()
        {
            if (heroDead)
                return;
            OnHeroDeath();
        }

        private IEnumerator DeathWindowRoutine()
        {
            if (deathWindow != null) deathWindow.SetActive(false);
            DeathPromptVisible = false;
            DeathPromptProgress = 0;
            // The first reaping is explained before offering the end-of-run actions.
            while (FirstReapDialoguePending && !IsInTown) yield return null;
            if (!heroDead || IsInTown) yield break;
            DeathPromptVisible = true;
            var t = 0f;
            if (deathTimerImage != null)
                deathTimerImage.fillAmount = 0f;

            while (t < deathWindowDuration || StaticReferences.ActiveNpcMeetings.Count > 0 || IvanReturnPending || FirstReapReturnPending || retreatQueued)
            {
                if (StaticReferences.ActiveNpcMeetings.Count > 0)
                {
                    yield return null;
                    continue;
                }
                if (retreatQueued)
                {
                    StartCoroutine(ReturnToTavernRoutine());
                    yield break;
                }
                if (IvanReturnPending || FirstReapReturnPending)
                {
                    t = 0; DeathPromptProgress = 0;
                    if (deathTimerImage != null) deathTimerImage.fillAmount = 0;
                    yield return null;
                    continue;
                }
                if (SkipRestartCountdown) break;
                DeathPromptProgress = Mathf.Clamp01(t / deathWindowDuration);
                if (deathTimerImage != null)
                    deathTimerImage.fillAmount = Mathf.Clamp01(t / deathWindowDuration);
                t += Time.unscaledDeltaTime;
                yield return null;
            }

            DeathPromptVisible = false;
            if (deathWindow != null)
                deathWindow.SetActive(false);
            // If we've already returned to the tavern or death state was cleared,
            // do not auto-start a new run from the death timer.
            if (!heroDead || IsInTown)
                yield break;
            StartRun();
        }

        private void ReturnToTavern()
        {
            StartCoroutine(ReturnToTavernRoutine());
        }

        private IEnumerator ReturnToTavernRoutine(bool abandon = false)
        {
            if (HardcoreFallen) yield break;
            if (returningToTown || IsInTown) yield break;
            returningToTown = true;
            try
            {
                // Queued returns must also let the first reaping explanation finish.
                while (FirstReapDialoguePending) yield return null;
                HideTooltip();
                // Ensure any death window countdown is cancelled to avoid unintended auto-run
                if (deathWindowCoroutine != null)
                {
                    StopCoroutine(deathWindowCoroutine);
                    deathWindowCoroutine = null;
                }

                DeathPromptVisible = false;
                if (deathWindow != null)
                    deathWindow.SetActive(false);
                deathUiFailsafeCheckAt = -1f;
                // Reset state after death.
                heroDead = false;
                retreatQueued = false;
                if (returnToTavernText != null)
                    returnToTavernText.text = ToolkitLocalization.Text("run.return-town", "Return To Town");
                if (deathText != null)
                    deathText.text = string.Empty;
                if (statTracker == null)
                {
                    statTracker = GameplayStatTracker.Instance;
                    if (statTracker == null)
                        Log("GameplayStatTracker missing", TELogCategory.General, this);
                }

                if (!abandon)
                {
                    var manager = ResourceManager.Instance;
                    if (manager == null)
                        Log("ResourceManager missing", TELogCategory.Resource, this);
                    else
                    {
                        var bonus = ResourceBonusPercent * .01d;
                        if (bonus > 0d)
                            foreach (var pair in CollectBaseRunDrops())
                                if (pair.Key && pair.Value > 0d)
                                    manager.Add(pair.Key, pair.Value * bonus, bonus: true, eligibleForTierRoll: false, applyTierBonus: false);
                    }
                }

                if (statTracker != null)
                {
                    if (abandon)
                        statTracker.AbandonRun();
                    else if (runEndedByDeath)
                        statTracker.EndRun(true, runEndedByReaper);
                    else
                        statTracker.EndRun(false);
                }

                // Returning to town cooldown policy:
                // - If run ended by death/reap: clear buffs without cooldowns and clear existing cooldowns.
                // - If retreat/abandon: start cooldowns for active buffs unless the run lasted at least the buff's cooldown.
                if (runEndedByDeath)
                {
                    BuffManager.Instance?.ClearActiveBuffs();
                    BuffManager.Instance?.ResetCooldowns();
                }
                else
                {
                    var duration = statTracker != null ? statTracker.LastRunDuration : 0f;
                    // Use special retreat clearing that compares run duration to each buff's cooldown
                    BuffManager.Instance?.ClearActiveBuffsForRetreat(duration);
                    // Also clear any existing cooldowns that would have fully elapsed during this run
                    BuffManager.Instance?.ClearCooldownsIfRunLongerThan(duration);
                }

                yield return StartCoroutine(CleanupMapRoutine());
                if (tavernCamera != null)
                {
                    tavernCamera.gameObject.SetActive(true);
                    cloudSpawner?.SetAllowClouds(true);
                    cloudSpawner?.ResetClouds(true);
                }

                IsInTown = true;
                GameplayAnalytics.First("return");
                Quests.QuestManager.Instance?.ObserveTownHandIns();
                if (Blindsided.Oracle.oracle?.saveData != null && runEndedByReaper) Blindsided.Oracle.oracle.saveData.General.FirstReapTownVisited = true;
                tavernUI?.SetActive(true);
                mapUI?.SetActive(false);
                savesObject?.SetActive(true);
                savesHiddenObject?.SetActive(false);
                if (runCalebUI != null)
                    runCalebUI.gameObject.SetActive(false);
                if (CurrentGenerationConfig && CurrentGenerationConfig.name == "River" && Blindsided.Oracle.oracle?.saveData != null)
                    Blindsided.Oracle.oracle.saveData.General.ReturnedFromRiver = true;
                if (CurrentGenerationConfig && CurrentGenerationConfig.name == "Farmlands" && Blindsided.Oracle.oracle?.saveData != null)
                    Blindsided.Oracle.oracle.saveData.General.ReturnedFromFarmlands = true;
                runResourceTracker?.ShowWindow();
                resetRunResourceTracker = true;
                npcObjectStateController?.UpdateObjectStates();
                locationObjectStateController?.UpdateObjectStates();
                var audioManager = AudioManager.Instance;
                if (audioManager != null)
                    audioManager.PlayMusic(AudioManager.MusicTrack.Main, fadeDuration);
    #if !DISABLESTEAMWORKS
                RichPresenceManager.Instance?.SetInTown();
    #endif
                Log("Returned to tavern", TELogCategory.Run, this);

                // If we abandoned due to stall, auto-start a fresh run with the same config
                if (pendingAutoRestartFromStall && CurrentGenerationConfig != null)
                {
                    pendingAutoRestartFromStall = false;
                    StartRun();
                }

                // Ensure resource/inventory state is immediately reflected in save data after a run ends.
                // This synchronizes the in-memory save snapshot (oracle.saveData) with the live
                // ResourceManager amounts so switching slots or inspecting the save right now shows
                // the correct values instead of interim zeros.
                try
                {
                    EventHandler.SaveData();
                    Blindsided.Oracle.oracle?.RequestCheckpointSave();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Immediate save after return failed: {ex}");
                }
            }
            finally { returningToTown = false; }
        }

        private List<KeyValuePair<Resource, double>> CollectBaseRunDrops()
        {
            if (runResourceTracker != null)
            {
                var totals = runResourceTracker.GetBaseResourceTotals();
                if (totals != null && totals.Count > 0)
                    return totals;
            }
            return new List<KeyValuePair<Resource, double>>();
        }
        private void CleanupMap()
        {
            StartCoroutine(CleanupMapRoutine());
        }

        private MapGenerationConfig loadedMapConfig;

        private IEnumerator CleanupMapRoutine(bool preparingRun = false)
        {
            if (stallMonitorCoroutine != null)
            {
                StopCoroutine(stallMonitorCoroutine);
                stallMonitorCoroutine = null;
            }

            if (mapCamera != null)
                mapCamera.gameObject.SetActive(false);

            if (runCalebUI != null)
                runCalebUI.gameObject.SetActive(false);

            if (hero != null)
            {
                var ai = hero.GetComponent<AIPath>();
                if (ai != null)
                    ai.enabled = false;
                hero.gameObject.SetActive(false);
            }

            yield return null; // let AIBase.OnDisable remove the agent

            if (CurrentMap != null)
            {
                // Release all pooled objects under the map hierarchy back to pools before destroying the map
                var pooled = CurrentMap.GetComponentsInChildren<Blindsided.Utilities.Pooling.PooledObject>(true);
                for (int i = 0; i < pooled.Length; i++)
                {
                    var po = pooled[i];
                    if (po != null && po.gameObject != null)
                        Blindsided.Utilities.Pooling.PoolManager.Release(po.gameObject);
                }

                yield return null; // allow release reparenting to settle

                // Stop the old pathfinder before a replacement map can install
                // its singleton or allocate a new graph in the same frame.
                CurrentMap.SetActive(false);
                Destroy(CurrentMap);
                CurrentMap = null;
                yield return null;
            }

            // Reuse instances while travelling within a run, but do not retain
            // the high-water population of every previously visited map.
            // Reuse a small population only for an immediate restart of the same
            // map. Switching maps or returning to town still discards idle pools.
            var sameMapRestart = preparingRun && loadedMapConfig == CurrentGenerationConfig;
            Blindsided.Utilities.Pooling.PoolManager.TrimInactive(
                sameMapRestart ? 2 : 0, sameMapRestart ? 16 : 0);
        }

        /// <summary>
        ///     Periodically checks the hero's current run distance and, if it hasn't
        ///     increased for more than <see cref="stallTimeoutSeconds" />, abandons
        ///     the run and starts a fresh one.
        /// </summary>
        private IEnumerator MonitorRunStallRoutine()
        {
            // Small delay to allow the run to fully initialize
            yield return new WaitForSeconds(2f);

            if (statTracker == null)
                statTracker = GameplayStatTracker.Instance;

            lastObservedRunDistance = statTracker != null ? statTracker.CurrentRunDistance : 0f;
            lastRunDistanceChangeTime = Time.time;

            while (true)
            {
                // If the run ends or hero/map is gone, stop monitoring
                if (statTracker == null || !statTracker.RunInProgress || hero == null || CurrentMap == null)
                    yield break;

                // Skip while the hero is dead
                if (heroDead || (hero != null && hero.IsInNpcConversation) || StaticReferences.ActiveNpcMeetings.Count > 0)
                {
                    lastRunDistanceChangeTime = Time.time;
                    yield return new WaitForSeconds(stallCheckIntervalSeconds);
                    continue;
                }

                var currentDistance = statTracker.CurrentRunDistance;
                if (Mathf.Abs(currentDistance - lastObservedRunDistance) > stallDistanceEpsilon)
                {
                    lastObservedRunDistance = currentDistance;
                    lastRunDistanceChangeTime = Time.time;
                }
                else if (Time.time - lastRunDistanceChangeTime >= stallTimeoutSeconds)
                {
                    Log("Run stalled; abandoning and restarting.", TELogCategory.Run, this);
                    pendingAutoRestartFromStall = true;
                    AbandonRun();
                    yield break;
                }

                yield return new WaitForSeconds(stallCheckIntervalSeconds);
            }
        }

        private static void DestroyAllEchoes()
        {
#if UNITY_6000_0_OR_NEWER
            var echoes = FindObjectsByType<EchoController>(FindObjectsInactive.Include);
#else
            var echoes = Object.FindObjectsOfType<EchoController>(true);
#endif
            foreach (var echo in echoes)
                if (echo != null)
                    PoolManager.Release(echo.gameObject);
        }


        private void EnableMildred()
        {
            if (CurrentMap == null)
                return;
            var unlocked = QuestCompleted(mildredQuestId);
            foreach (var t in CurrentMap.GetComponentsInChildren<Transform>(true))
                if (t.gameObject.name == "Mildred")
                {
                    t.gameObject.SetActive(unlocked);
                    break;
                }
        }
    }
}

