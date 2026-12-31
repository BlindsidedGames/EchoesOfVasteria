#if !(UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX || STEAMWORKS_WIN || STEAMWORKS_LIN_OSX)
#define DISABLESTEAMWORKS
#endif
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Blindsided.SaveData;
using TimelessEchoes.Buffs;
using TimelessEchoes.Enemies;
using TimelessEchoes.Farming;
using TimelessEchoes.Stats;
using TimelessEchoes.Skills;
using TimelessEchoes.Upgrades;
using UnityEngine;
using static Blindsided.Oracle;
using static Blindsided.EventHandler;
using static Blindsided.SaveData.StaticReferences;
using static TimelessEchoes.TELogger;
using Resources = UnityEngine.Resources;
using TimelessEchoes.Utilities;

namespace TimelessEchoes.Quests
{
    /// <summary>
    ///     Handles quest logic and progress tracking.
    /// </summary>
    public class QuestManager : Singleton<QuestManager>
    {
        private ResourceManager resourceManager;
        private EnemyKillTracker killTracker;
        private QuestUIManager uiManager;
        private GameplayStatTracker statTracker;
        private TimelessEchoes.Upgrades.CauldronManager cauldronManager;

        [SerializeField] private string questResourcePath = "Quests";
        private List<QuestData> quests = new();

        private readonly Dictionary<string, QuestInstance> active = new();
        private bool statEventsSubscribed;
        // Prevent re-entrant noticeboard rebuilds which can duplicate entries
        private bool _isRefreshingNoticeboard;
        private bool _pendingRefresh;
        private int cachedTotalQuestCount;
        private int cachedCompletedQuestCount;
        private bool cachedAllQuestsComplete;
        private double cachedCompletionSeconds;
        private long cachedCompletionTicks;

        public event Action NoticeboardChanged;
        public event Action<QuestData, float> QuestProgressChanged;

        private class QuestInstance
        {
            public QuestData data;
            public QuestEntryUI ui;
            public readonly Dictionary<EnemyData, double> killCounts = new();
            public readonly Dictionary<BuffRecipe, int> buffCastCounts = new();
            public double anyKillCount;
            public bool ReadyForTurnIn;
            public float Progress;
        }

        protected override void Awake()
        {
            base.Awake();
            if (Instance != this) return;
            quests = new List<QuestData>(Blindsided.Utilities.AssetCache.GetAll<QuestData>(questResourcePath));
            resourceManager = ResourceManager.Instance;
            if (resourceManager == null)
                Log("ResourceManager missing", TELogCategory.Resource, this);
            killTracker = EnemyKillTracker.Instance;
            if (killTracker == null)
                Log("EnemyKillTracker missing", TELogCategory.Combat, this);
            uiManager = QuestUIManager.Instance;

            statTracker = GameplayStatTracker.Instance;
            if (statTracker == null)
                Log("GameplayStatTracker missing", TELogCategory.General, this);

            if (resourceManager != null)
                resourceManager.OnInventoryChanged += OnInventoryChangedDebounced;
            if (killTracker != null)
                killTracker.OnKillRegistered += OnKill;
            EnsureStatTrackerSubscriptions();
            var bm = BuffManager.Instance;
            if (bm != null)
                bm.OnBuffCast += OnBuffCast;
            var rm = ResourceManager.Instance;
            if (rm != null)
                rm.OnResourceAdded += OnResourceAdded;
            cauldronManager = TimelessEchoes.Upgrades.CauldronManager.Instance;
            if (cauldronManager != null)
                cauldronManager.OnResourcesMixed += OnResourcesMixed;

            LoadState();
            StartCoroutine(DelayedProgressUpdate());
            StartCoroutine(SubscribeStatTrackerWhenReady());
            OnLoadData += OnLoadDataHandler;
            AuditQuestCompletionState();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (resourceManager != null)
                resourceManager.OnInventoryChanged -= OnInventoryChangedDebounced;
            if (killTracker != null)
                killTracker.OnKillRegistered -= OnKill;
            if (statTracker != null && statEventsSubscribed)
            {
                statTracker.OnDistanceAdded -= OnDistanceAdded;
                statTracker.OnRunEnded -= OnRunEnded;
                statTracker.OnTaskCompletedEvent -= OnTaskCompleted;
                statTracker.OnMaxRunDistanceChanged -= OnMaxRunDistanceChanged;
                statEventsSubscribed = false;
            }
            var bm = BuffManager.Instance;
            if (bm != null)
                bm.OnBuffCast -= OnBuffCast;
            var rm = ResourceManager.Instance;
            if (rm != null)
                rm.OnResourceAdded -= OnResourceAdded;
            if (cauldronManager != null)
                cauldronManager.OnResourcesMixed -= OnResourcesMixed;

            OnLoadData -= OnLoadDataHandler;
        }

        private void LoadState()
        {
            if (oracle == null) return;
            oracle.saveData.Quests ??= new Dictionary<string, GameData.QuestRecord>();
            TimelessEchoes.Gear.ForgeFirstLesson.ReconcileExistingWeapon();
            // Keep the retired quest record for previously earned buff access, but stop tracking it.
            oracle.saveData.PinnedQuests?.RemoveAll(id => id == "Into The Multiverse");
            active.Clear();
            StartAvailableQuests();
            RefreshNoticeboard();
            UpdateCompletionPercentage();
        }

        private void OnKill(EnemyData stats)
        {
            if (stats == null) return;
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;

                var updated = false;

                // Any-kill requirements (no enemies listed)
                var hasAnyKillReq = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req != null && req.type == QuestData.RequirementType.Kill && (req.enemies == null || req.enemies.Count == 0))
                    {
                        hasAnyKillReq = true;
                        break;
                    }
                }
                if (hasAnyKillReq)
                {
                    inst.anyKillCount += 1;
                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var recAny))
                    {
                        recAny.KillProgress ??= new Dictionary<string, double>();
                        recAny.KillProgress["ANY"] = inst.anyKillCount;
                    }
                    updated = true;
                }

                // Specific-enemy kill requirements
                if (ContainsEnemy(inst.data, stats))
                {
                    if (!inst.killCounts.ContainsKey(stats))
                        inst.killCounts[stats] = 0;
                    inst.killCounts[stats] += 1;

                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec))
                    {
                        rec.KillProgress ??= new Dictionary<string, double>();
                        rec.KillProgress[stats.name] = inst.killCounts[stats];
                    }
                    updated = true;
                }

                if (updated)
                    UpdateProgress(inst);
            }
        }

        private void OnDistanceAdded(float dist)
        {
            if (dist <= 0f) return;
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;
                var needsUpdate = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req == null) continue;
                    if (req.type == QuestData.RequirementType.DistanceTravel)
                    {
                        // Accumulate exact travel delta at quest granularity to avoid float cancellation
                        if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec))
                            rec.DistanceTravelProgress += dist;
                        needsUpdate = true;
                    }
                }
                if (needsUpdate)
                    UpdateProgress(inst);
            }
        }

        private void OnRunEnded(bool died)
        {
            foreach (var inst in active.Values)
                UpdateProgress(inst);
        }

        private void OnTaskCompleted()
        {
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;
                var has = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req != null && req.type == QuestData.RequirementType.TasksCompleted)
                    {
                        has = true;
                        break;
                    }
                }
                if (has)
                    UpdateProgress(inst);
            }
        }

        public List<string> GetActiveCauldronQuestIds() => active.Values
            .Where(inst => inst?.data?.requirements != null && inst.data.requirements.Any(
                req => req != null && req.type == QuestData.RequirementType.CauldronMix))
            .Select(inst => inst.data.questId).Distinct().ToList();

        private void OnResourcesMixed(double amount)
        {
            if (amount <= 0) return;
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;
                var has = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req != null && req.type == QuestData.RequirementType.CauldronMix)
                    {
                        has = true;
                        break;
                    }
                }
                if (!has) continue;

                // The conversion command already committed this progress with food/stew.
                UpdateProgress(inst);
            }
        }

        private void OnResourceAdded(Resource resource, double amount, bool bonus)
        {
            if (amount <= 0) return;
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;
                var hasGatherReq = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req != null && req.type == QuestData.RequirementType.ResourcesGathered)
                    {
                        hasGatherReq = true;
                        break;
                    }
                }
                if (hasGatherReq)
                    UpdateProgress(inst);
            }
        }

        private static bool ContainsEnemy(QuestData data, EnemyData stats)
        {
            foreach (var req in data.requirements)
                if (req.type == QuestData.RequirementType.Kill && req.enemies.Contains(stats))
                    return true;
            return false;
        }

        private void UpdateAllProgress()
        {
            foreach (var inst in active.Values)
                UpdateProgress(inst);
        }

        private void OnBuffCast(BuffRecipe recipe, bool isAuto)
        {
            if (recipe == null) return;
            foreach (var inst in active.Values)
            {
                if (inst?.data?.requirements == null) continue;
                var dirty = false;
                foreach (var req in inst.data.requirements)
                {
                    if (req == null || req.type != QuestData.RequirementType.BuffCast) continue;
                    // If specific buffs configured, only track those; else rely on baseline via UpdateProgress
                    if (req.buffs != null && req.buffs.Count > 0)
                    {
                        if (!req.buffs.Contains(recipe)) continue;
                        if (!req.includeAutoCasts && isAuto) continue;
                        if (!inst.buffCastCounts.ContainsKey(recipe))
                            inst.buffCastCounts[recipe] = 0;
                        inst.buffCastCounts[recipe] += 1;
                        if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec))
                        {
                            rec.BuffCastProgress ??= new System.Collections.Generic.Dictionary<string, int>();
                            var key = recipe.name;
                            rec.BuffCastProgress[key] = inst.buffCastCounts[recipe];
                        }
                        dirty = true;
                    }
                }
                if (dirty)
                    UpdateProgress(inst);
            }
        }

        // Debounced variant to avoid recomputing quest progress many times in the same frame
        private int _lastProgressUpdateFrame = -1;
        private void OnInventoryChangedDebounced()
        {
            var frame = Time.frameCount;
            if (frame == _lastProgressUpdateFrame)
                return;
            _lastProgressUpdateFrame = frame;
            UpdateAllProgress();
        }

        private bool AreRequirementsMet(QuestData quest)
        {
            if (quest == null)
                return false;
            // Cold Ron moved behind the pantry. Keep an already-started legacy
            // quest available with its original gathering baseline.
            if (quest.questId == "Unlock Cauldron" && oracle.saveData.Quests.TryGetValue(quest.questId, out var existing) &&
                existing.ResourcesBaselineSet) return true;
            if (quest.minimumMaxRunDistanceExclusive > 0 &&
                oracle.saveData.General.MaxRunDistance <= quest.minimumMaxRunDistanceExclusive)
                return false;
            foreach (var req in quest.requiredQuests)
            {
                if (req == null) continue;
                if (!oracle.saveData.Quests.TryGetValue(req.questId, out var rec) || !rec.Completed)
                    return false;
            }

            if (quest.questId == TimelessEchoes.Farming.FarmContent.IntroductionId)
                return oracle.saveData.CompletedNpcTasks.Contains("Farmers1");
            var fields = TimelessEchoes.Farming.FarmContent.Load();
            var construction = fields ? fields.Build(quest.questId) : null;
            if (quest.questId.StartsWith("Farm.Garden.Build", StringComparison.Ordinal) || quest.questId.StartsWith("Farm.Orchard.Build", StringComparison.Ordinal) || TimelessEchoes.Farming.FarmProjects.Kind(quest.questId) != TimelessEchoes.Farming.FarmProject.None)
                return fields && construction != null && fields.BuildGate(oracle.saveData, construction) == null;
            return true;
        }

        private static bool IsInstantQuest(QuestData quest)
        {
            if (quest == null || quest.requirements == null)
                return false;
            foreach (var req in quest.requirements)
                if (req != null && req.type == QuestData.RequirementType.Instant)
                    return true;
            return false;
        }

        private void StartAvailableQuests()
        {
            foreach (var q in quests)
            {
                if (q == null) continue;
                if (!string.IsNullOrEmpty(q.npcId) && !CompletedNpcTasks.Contains(q.npcId))
                    continue;
                TryStartQuest(q);
            }
        }

        private void UpdateProgress(QuestInstance inst)
        {
            var progress = 0f;
            var count = 0;
            foreach (var req in inst.data.requirements)
            {
                count++;
                var pct = 0f;
                if (req.type == QuestData.RequirementType.Resource)
                {
                    var have = resourceManager ? resourceManager.GetAmount(req.resource) : 0;
                    if (req.amount > 0)
                        pct = (float)(have / req.amount);
                }
                else if (req.type == QuestData.RequirementType.Kill)
                {
                    double total = 0;
                    if (req.enemies != null && req.enemies.Count > 0)
                    {
                        foreach (var enemy in req.enemies)
                            if (inst.killCounts.TryGetValue(enemy, out var c))
                                total += c;
                    }
                    else
                    {
                        total = inst.anyKillCount;
                    }

                    if (req.amount > 0)
                        pct = (float)(total / req.amount);
                }
                else if (req.type == QuestData.RequirementType.DistanceRun)
                {
                    var tracker = GameplayStatTracker.Instance;
                    var best = tracker ? tracker.LongestRun : 0f;
                    if (req.amount > 0)
                        pct = best / req.amount;
                }
                else if (req.type == QuestData.RequirementType.DistanceTravel)
                {
                    double travelled = 0;
                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec))
                        travelled = rec.DistanceTravelProgress;
                    if (req.amount > 0)
                        pct = (float)(travelled / req.amount);
                }
                else if (req.type == QuestData.RequirementType.BuffCast)
                {
                    if (req.buffs == null || req.buffs.Count == 0)
                    {
                        // Generic any-buff requirement uses baseline
                        var tracker = GameplayStatTracker.Instance;
                        var casts = tracker ? tracker.BuffsCast : 0;
                        if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec) && rec.BuffCastBaselineSet)
                            casts -= rec.BuffCastBaseline;
                        if (req.amount > 0)
                            pct = (float)casts / req.amount;
                    }
                    else
                    {
                        // Specific buff(s) requirement uses per-quest counts
                        double total = 0;
                        foreach (var b in req.buffs)
                        {
                            if (b == null) continue;
                            if (inst.buffCastCounts.TryGetValue(b, out var c))
                                total += c;
                        }
                        if (req.amount > 0)
                            pct = (float)(total / req.amount);
                    }
                }
                else if (req.type == QuestData.RequirementType.CriticalStrike)
                {
                    var tracker = GameplayStatTracker.Instance;
                    var crits = tracker ? tracker.CriticalHits : 0;
                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec) && rec.CriticalBaselineSet)
                        crits -= rec.CriticalBaseline;
                    if (req.amount > 0)
                        pct = (float)crits / req.amount;
                }
                else if (req.type == QuestData.RequirementType.ResourcesGathered)
                {
                    var tracker = GameplayStatTracker.Instance;
                    var total = tracker ? tracker.TotalResourcesGathered : 0;
                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec) && rec.ResourcesBaselineSet)
                        total -= rec.ResourcesBaseline;
                    if (req.amount > 0)
                        pct = (float)(total / req.amount);
                }
                else if (req.type == QuestData.RequirementType.TasksCompleted)
                {
                    var tracker = GameplayStatTracker.Instance;
                    var tasks = tracker ? tracker.TasksCompleted : 0;
                    if (req.amount > 0)
                        pct = (float)tasks / req.amount;
                }
                else if (req.type == QuestData.RequirementType.CauldronMix)
                {
                    double mixed = 0;
                    if (oracle.saveData.Quests.TryGetValue(inst.data.questId, out var rec))
                        mixed = rec.CauldronMixProgress;
                    if (req.amount > 0)
                        pct = (float)(mixed / req.amount);
                }
                else if (req.type == QuestData.RequirementType.ForgeLesson)
                {
                    pct = (Blindsided.Oracle.oracle?.saveData?.General.ForgeFirstLessonStage ?? 0) >= 5 ? 1f : 0f;
                }
                else if (req.type == QuestData.RequirementType.Instant)
                {
                    pct = 1f;
                }
                else if (req.type == QuestData.RequirementType.Meet)
                {
                    if (!string.IsNullOrEmpty(req.meetNpcId) &&
                        CompletedNpcTasks.Contains(req.meetNpcId))
                        pct = 1f;
                }

                progress += Mathf.Clamp01(pct);
            }

            if (count > 0)
                progress /= count;

            inst.ui?.SetProgress(progress);
            inst.ui?.UpdateRequirementIcons();
            inst.ui?.UpdateGoalText(inst.data);

            inst.Progress = progress;
            QuestProgressChanged?.Invoke(inst.data, progress);
            var wasReady = inst.ReadyForTurnIn;
            inst.ReadyForTurnIn = progress >= 1f;
            if (!wasReady && inst.ReadyForTurnIn && !NeedsAcceptance(inst.data))
                GameplayAnalytics.QuestReady(inst.data.questId, CanTurnInAtCurrentLocation(inst.data));
            if (wasReady != inst.ReadyForTurnIn)
            {
                // Rebuild and re-sort the noticeboard when readiness changes so ready quests float to the top.
                // If already rebuilding, defer a single refresh to avoid re-entrancy and duplicates.
                if (_isRefreshingNoticeboard)
                    _pendingRefresh = true;
                else
                    RefreshNoticeboard();
            }

            PinnedQuestUIManager.Instance?.UpdateProgress();
        }

        private bool CompleteQuest(QuestInstance inst)
        {
            if (inst == null) return false;
            if (TownQuestReveal.IsPlaying) return false;
            if (!CanTurnInAtCurrentLocation(inst.data)) return false;
            if (inst.ReadyForTurnIn && !NeedsAcceptance(inst.data)) GameplayAnalytics.QuestReady(inst.data.questId, true);
            // Validate every equipment reward before consuming quest resources or completing it.
            foreach (var reward in inst.data.rewards)
                if (reward.type == QuestData.RewardType.Equipment &&
                    (!reward.equipment || !reward.equipment.IsValid ||
                     TimelessEchoes.Gear.EquipmentController.Instance == null ||
                     !TimelessEchoes.Gear.EquipmentController.Instance.Slots.Contains(reward.equipment.slot)))
                    return false;
            foreach (var reward in inst.data.rewards)
                if (reward.type == QuestData.RewardType.Equipment &&
                    !TimelessEchoes.Gear.EquipmentController.Instance.Equip(reward.equipment.CreateItem()))
                    return false;
            using var reveal = TownQuestReveal.Begin();
            var fieldQuest = inst.data.questId.StartsWith("Farm.Garden.", StringComparison.Ordinal) || inst.data.questId.StartsWith("Farm.Orchard.", StringComparison.Ordinal) || TimelessEchoes.Farming.FarmProjects.Kind(inst.data.questId) != TimelessEchoes.Farming.FarmProject.None;
            if (fieldQuest && (TimelessEchoes.Farming.FarmService.Instance == null || !TimelessEchoes.Farming.FarmService.Instance.BuildQuest(inst.data.questId))) return false;
            var id = inst.data.questId;
            if (!oracle.saveData.Quests.TryGetValue(id, out var record))
            {
                record = new GameData.QuestRecord();
                oracle.saveData.Quests[id] = record;
            }

            if (!fieldQuest && resourceManager != null)
                foreach (var req in inst.data.requirements)
                    if (req.type == QuestData.RequirementType.Resource)
                        resourceManager.Spend(req.resource, req.amount);

            foreach (var reward in inst.data.rewards)
            {
                switch (reward.type)
                {
                    case QuestData.RewardType.Resource:
                        if (reward.resource != null)
                            ResourceManager.Instance.Add(reward.resource, reward.amount, trackStats: false);
                        break;
                    case QuestData.RewardType.SkillExperience:
                        if (reward.skill != null)
                            SkillController.Instance?.GrantQuestExperience(reward.skill, reward.experience);
                        break;
                }
            }

            record.Completed = true;
            record.CompletedTimestamp = DateTime.UtcNow.Ticks;
            if (!fieldQuest) FarmStory.QueueCompletion(oracle.saveData, id);
            var pendingDialogue = oracle.saveData.Farm?.PendingQuestDialogues?.Contains(id) == true;
            if (TownPathProgression.IsPathQuest(id))
                Hero.HeroStatSystem.MarkDirty(Hero.DirtyMask.Move, Hero.DirtyReason.PerksChanged);
            // Trim transient quest progress to reduce save size
            if (record.KillProgress != null)
            {
                record.KillProgress.Clear();
                record.KillProgress = null;
            }
            if (record.BuffCastProgress != null)
            {
                record.BuffCastProgress.Clear();
                record.BuffCastProgress = null;
            }
            record.DistanceTravelProgress = 0;
            record.CauldronMixProgress = 0;
            record.BuffCastBaseline = 0;
            record.BuffCastBaselineSet = false;
            record.CriticalBaseline = 0;
            record.CriticalBaselineSet = false;
            record.ResourcesBaseline = 0;
            record.ResourcesBaselineSet = false;
            record.TasksBaseline = 0;
            record.TasksBaselineSet = false;
            if (inst.data.unlockBuffSlots > 0)
                BuffManager.Instance?.UnlockSlots(inst.data.unlockBuffSlots);
            if (inst.data.unlockAutoBuffSlots > 0)
                BuffManager.Instance?.UnlockAutoSlots(inst.data.unlockAutoBuffSlots);
            if (inst.data.maxDistanceIncrease > 0f)
                // Quest rewards should bypass the demo cap and apply to the true backing value
                // so players don't miss progression when moving to the main version.
                GameplayStatTracker.Instance?.IncreaseMaxRunDistance(inst.data.maxDistanceIncrease, oracle != null && oracle.demo);
            if (!string.IsNullOrEmpty(inst.data.npcId))
                CompletedNpcTasks.Add(inst.data.npcId);
            if (inst.ui != null)
                uiManager?.RemoveEntry(inst.ui);
            active.Remove(id);
            StartAvailableQuests();

            var pins = oracle.saveData.PinnedQuests;
            if (AutoPinActiveQuests && pins.Count < PinnedQuestUIManager.MaxPins)
            {
                var next = active.Values
                    .Select(q => q.data)
                    .FirstOrDefault(q => !pins.Contains(q.questId) && !IsInstantQuest(q));
                if (next != null)
                {
                    // Fill open pin slots with the next active quest when auto-pinning is enabled.
                    pins.Insert(0, next.questId);
                    PinnedQuestUIManager.Instance?.RefreshPins();
                }
            }

            RefreshNoticeboard();
            Log($"Quest {id} completed", TELogCategory.Quest, this);
            QuestHandin(id);
            UpdateCompletionPercentage();
            AuditQuestCompletionState();
            if (oracle.saveData.PinnedQuests.Remove(id))
                PinnedQuestUIManager.Instance?.RefreshPins();
            else
                PinnedQuestUIManager.Instance?.UpdateProgress();

            try
            {
                // The pending scene shares a checkpoint with the completed hand-in.
                if (pendingDialogue) oracle.RequestCheckpointSave();
                else if (!fieldQuest) SaveData();
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"Immediate save after quest completion failed: {ex}");
            }
            GameplayAnalytics.Quest(id, "completed");
            reveal?.Play(id);
            return true;
        }

        /// <summary>
        ///     Called when an NPC with the given id is met. Starts any pending quests tied to that NPC.
        /// </summary>
        public void OnNpcMet(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            StartAvailableQuests();
            var achievementManager = AchievementManager.Instance;
            achievementManager?.NotifyNpcMet(id);
            // Update progress first so a single noticeboard refresh reflects final readiness states.
            UpdateAllProgress();
            RefreshNoticeboard();
        }

        /// <summary>
        ///     Returns true if any active quest can be turned in.
        /// </summary>
        public bool HasQuestsReadyForTurnIn()
        {
            foreach (var inst in active.Values)
                if (inst != null && inst.ReadyForTurnIn)
                    return true;
            return false;
        }

        /// <summary>
        ///     Returns true if the quest with the given id is currently active.
        /// </summary>
        public bool IsQuestInProgress(string questId)
        {
            if (string.IsNullOrEmpty(questId))
                return false;
            return active.ContainsKey(questId);
        }

        public bool IsQuestCompleted(QuestData quest)
        {
            if (quest == null || oracle == null) return false;
            return oracle.saveData.Quests.TryGetValue(quest.questId, out var rec) && rec.Completed;
        }

        /// <summary>
        ///     Returns quest data for the given id or null if not found.
        /// </summary>
        public QuestData GetQuestData(string questId)
        {
            if (string.IsNullOrEmpty(questId))
                return null;
            foreach (var q in quests)
                if (q != null && q.questId == questId)
                    return q;
            return null;
        }

        /// <summary>
        ///     Toggle the pinned state of the quest with the given id.
        /// </summary>
        public void TogglePinned(string questId)
        {
            if (oracle == null || string.IsNullOrEmpty(questId))
                return;
            var data = GetQuestData(questId);
            if (IsInstantQuest(data))
                return;
            var pins = oracle.saveData.PinnedQuests;
            if (pins.Contains(questId))
            {
                pins.Remove(questId);
            }
            else
            {
                pins.Insert(0, questId);
                if (pins.Count > PinnedQuestUIManager.MaxPins)
                    pins.RemoveAt(pins.Count - 1);
            }
            PinnedQuestUIManager.Instance?.RefreshPins();
            RefreshNoticeboard();
        }

        private void TryStartQuest(QuestData quest)
        {
            if (oracle?.saveData?.HardcoreFallen == true) return;
            if (quest == null) return;
            if (quest.questId == TimelessEchoes.Gear.ForgeFirstLesson.QuestId &&
                TimelessEchoes.Gear.ForgeFirstLesson.ReconcileExistingWeapon())
                active.Remove(quest.questId);
            if (!string.IsNullOrEmpty(quest.npcId) && !CompletedNpcTasks.Contains(quest.npcId))
                return;
            if (!AreRequirementsMet(quest))
                return;
            if (active.ContainsKey(quest.questId))
                return;
            if (oracle.saveData.Quests.TryGetValue(quest.questId, out var rec) && rec.Completed)
                return;

            var inst = new QuestInstance { data = quest };
            var isNewQuest = false;
            if (!oracle.saveData.Quests.TryGetValue(quest.questId, out rec))
            {
                rec = new GameData.QuestRecord();
                oracle.saveData.Quests[quest.questId] = rec;
                isNewQuest = true;
            }

            // Initialize per-quest distance accumulator only for newly created quest records
            if (isNewQuest)
            {
                foreach (var req in quest.requirements)
                    if (req.type == QuestData.RequirementType.DistanceTravel)
                    {
                        rec.DistanceTravelProgress = 0;
                        break;
                    }
            }
            if (!rec.BuffCastBaselineSet)
                foreach (var req in quest.requirements)
                    if (req.type == QuestData.RequirementType.BuffCast)
                    {
                        rec.BuffCastBaseline = statTracker ? statTracker.BuffsCast : 0;
                        rec.BuffCastBaselineSet = true;
                        break;
                    }
            if (!rec.CriticalBaselineSet)
                foreach (var req in quest.requirements)
                    if (req.type == QuestData.RequirementType.CriticalStrike)
                    {
                        rec.CriticalBaseline = statTracker ? statTracker.CriticalHits : 0;
                        rec.CriticalBaselineSet = true;
                        break;
                    }
            if (!rec.ResourcesBaselineSet)
                foreach (var req in quest.requirements)
                    if (req.type == QuestData.RequirementType.ResourcesGathered)
                    {
                        rec.ResourcesBaseline = statTracker ? statTracker.TotalResourcesGathered : 0;
                        rec.ResourcesBaselineSet = true;
                        break;
                    }
            if (!rec.TasksBaselineSet)
                foreach (var req in quest.requirements)
                    if (req.type == QuestData.RequirementType.TasksCompleted)
                    {
                        rec.TasksBaseline = statTracker ? statTracker.TasksCompleted : 0;
                        rec.TasksBaselineSet = true;
                        break;
                    }

            foreach (var req in quest.requirements)
            {
                if (req.type != QuestData.RequirementType.Kill) continue;
                if (req.enemies != null && req.enemies.Count > 0)
                {
                    foreach (var enemy in req.enemies)
                    {
                        var count = 0d;
                        if (rec.KillProgress != null)
                            rec.KillProgress.TryGetValue(enemy.name, out count);
                        inst.killCounts[enemy] = count;
                    }
                }
                else
                {
                    if (rec.KillProgress != null && rec.KillProgress.TryGetValue("ANY", out var anyCount))
                        inst.anyKillCount = anyCount;
                    else
                        inst.anyKillCount = 0;
                }
            }

            // Preload per-buff counts for specific-buff requirements
            foreach (var req in quest.requirements)
            {
                if (req.type != QuestData.RequirementType.BuffCast) continue;
                if (req.buffs == null || req.buffs.Count == 0) continue;
                foreach (var b in req.buffs)
                {
                    if (b == null) continue;
                    var key = b.name;
                    var count = 0;
                    if (rec.BuffCastProgress != null)
                        rec.BuffCastProgress.TryGetValue(key, out count);
                    inst.buffCastCounts[b] = count;
                }
            }

            inst.ui = null;

            active[quest.questId] = inst;
            if (isNewQuest) GameplayAnalytics.Quest(quest.questId, "available");
            if (((isNewQuest && AutoPinActiveQuests) || quest.autoPin) && !IsInstantQuest(quest))
            {
                var pins = oracle.saveData.PinnedQuests;
                if (quest.autoPin) pins.Remove(quest.questId);
                if (!pins.Contains(quest.questId) && (quest.autoPin || pins.Count < PinnedQuestUIManager.MaxPins))
                {
                    // Authored priority quests take precedence over general automatic tracking.
                    if (quest.autoPin && pins.Count >= PinnedQuestUIManager.MaxPins)
                        pins.RemoveAt(pins.Count - 1);
                    var index = quest.autoPin ? 0 : pins.FindIndex(id => GetQuestData(id)?.autoPin != true);
                    pins.Insert(index < 0 ? pins.Count : index, quest.questId);
                    PinnedQuestUIManager.Instance?.RefreshPins();
                }
            }

            UpdateProgress(inst);

            PinnedQuestUIManager.Instance?.UpdateProgress();
        }

        /// <summary>Ordered view-independent snapshot of the current quest board.</summary>
        public IReadOnlyList<QuestNoticeboardEntry> GetNoticeboardEntries()
        {
            var entries = new List<QuestNoticeboardEntry>();
            var pins = oracle != null ? oracle.saveData?.PinnedQuests : null;
            if (pins != null)
                foreach (var id in pins)
                    if (!string.IsNullOrEmpty(id) && active.TryGetValue(id, out var inst) && inst != null && inst.ReadyForTurnIn)
                        entries.Add(new QuestNoticeboardEntry(inst.data, QuestNoticeboardCategory.Ready, inst.Progress));
            foreach (var inst in active.Values.Where(i => i != null && i.ReadyForTurnIn && !(pins?.Contains(i.data.questId) ?? false))
                         .OrderBy(i => i.data.questName != null ? i.data.questName.GetLocalizedString() : string.Empty))
                entries.Add(new QuestNoticeboardEntry(inst.data, QuestNoticeboardCategory.Ready, inst.Progress));
            if (pins != null)
                foreach (var id in pins)
                    if (!string.IsNullOrEmpty(id) && active.TryGetValue(id, out var inst) && inst != null && !inst.ReadyForTurnIn)
                        entries.Add(new QuestNoticeboardEntry(inst.data, QuestResourceAccess.IsLocked(inst.data, oracle.saveData) ? QuestNoticeboardCategory.Locked : QuestNoticeboardCategory.Pinned, inst.Progress));
            foreach (var inst in active.Values.Where(i => i != null && !i.ReadyForTurnIn && !(pins?.Contains(i.data.questId) ?? false))
                         .OrderBy(i => i.data.questName != null ? i.data.questName.GetLocalizedString() : string.Empty))
                entries.Add(new QuestNoticeboardEntry(inst.data, QuestResourceAccess.IsLocked(inst.data, oracle.saveData) ? QuestNoticeboardCategory.Locked : QuestNoticeboardCategory.Active, inst.Progress));
            if (oracle?.saveData?.Quests != null)
                foreach (var quest in quests.Where(q => q != null && !active.ContainsKey(q.questId))
                             .Select(q => new { data = q, record = oracle.saveData.Quests.TryGetValue(q.questId, out var r) ? r : null })
                             .Where(q => q.record != null && q.record.Completed).OrderByDescending(q => q.record.CompletedTimestamp))
                    entries.Add(new QuestNoticeboardEntry(quest.data, QuestNoticeboardCategory.Completed, 1));
            return entries;
        }

        public void RefreshFieldsProgression()
        {
            if (oracle?.saveData == null) return;
            foreach (var quest in quests)
                if (quest && (quest.questId == TimelessEchoes.Farming.FarmContent.IntroductionId ||
                    quest.questId.StartsWith("Farm.Garden.Build", StringComparison.Ordinal) ||
                    quest.questId.StartsWith("Farm.Orchard.Build", StringComparison.Ordinal) || TimelessEchoes.Farming.FarmProjects.Kind(quest.questId) != TimelessEchoes.Farming.FarmProject.None)) TryStartQuest(quest);
            UpdateAllProgress();
            RefreshNoticeboard();
        }

        internal void ObserveTownHandIns()
        {
            foreach (var inst in active.Values)
                if (inst.ReadyForTurnIn && !NeedsAcceptance(inst.data) && CanTurnInAtCurrentLocation(inst.data))
                    GameplayAnalytics.QuestReady(inst.data.questId, true);
        }

        public bool CanTurnInAtCurrentLocation(QuestData quest) => quest != null &&
            GameManager.Instance != null && GameManager.Instance.IsInTown && !GameManager.Instance.RunLoadingActive;

        public bool NeedsAcceptance(QuestData quest) => quest != null && quest.acceptanceQuest &&
            active.ContainsKey(quest.questId) &&
            (!Blindsided.Oracle.oracle.saveData.Quests.TryGetValue(quest.questId, out var record) || (!record.Accepted && !record.Completed));

        public bool TryTurnInQuest(string questId)
        {
            if (oracle?.saveData?.HardcoreFallen == true) return false;
            if (string.IsNullOrEmpty(questId) || !active.TryGetValue(questId, out var inst)) return false;
            if (NeedsAcceptance(inst.data))
            {
                if (!CanTurnInAtCurrentLocation(inst.data) || ResourceManager.Instance == null) return false;
                if (!Blindsided.Oracle.oracle.saveData.Quests.TryGetValue(questId, out var record))
                    Blindsided.Oracle.oracle.saveData.Quests[questId] = record = new GameData.QuestRecord();
                record.Accepted = true;
                GameplayAnalytics.Quest(questId, "accepted");
                if (inst.ReadyForTurnIn) GameplayAnalytics.QuestReady(questId, true);
                foreach (var grant in inst.data.acceptanceResources)
                    if (grant.resource != null && grant.amount > 0)
                        ResourceManager.Instance.Add(grant.resource, grant.amount, trackStats: false);
                SaveData();
                RefreshNoticeboard();
                return true;
            }
            UpdateProgress(inst);
            if (!inst.ReadyForTurnIn) return false;
            return CompleteQuest(inst);
        }

        public void RefreshNoticeboard()
        {
            if (_isRefreshingNoticeboard) { _pendingRefresh = true; return; }
            _isRefreshingNoticeboard = true;
            try
            {
                if (uiManager != null && uiManager.enabled) uiManager.Clear();
                foreach (var inst in active.Values) UpdateProgress(inst);
                var entries = GetNoticeboardEntries();
                if (uiManager != null && uiManager.enabled)
                {
                    var counts = new int[Enum.GetValues(typeof(QuestNoticeboardCategory)).Length];
                    foreach (var entry in entries)
                    {
                        counts[(int)entry.Category]++;
                        if (entry.Completed) { uiManager.CreateEntry(entry.Quest, null, false, true); continue; }
                        var inst = active[entry.Quest.questId];
                        var category = entry.Category switch
                        {
                            QuestNoticeboardCategory.Ready => QuestUIManager.QuestCategory.Ready,
                            QuestNoticeboardCategory.Pinned => QuestUIManager.QuestCategory.Pinned,
                            _ => QuestUIManager.QuestCategory.Active
                        };
                        inst.ui = uiManager.CreateEntry(inst.data, () => CompleteQuest(inst), true, false, category);
                        UpdateProgress(inst);
                    }
                    uiManager.UpdateCategoryVisibility(counts[(int)QuestNoticeboardCategory.Ready], counts[(int)QuestNoticeboardCategory.Pinned],
                        counts[(int)QuestNoticeboardCategory.Active] + counts[(int)QuestNoticeboardCategory.Locked], counts[(int)QuestNoticeboardCategory.Completed]);
                }
                NoticeboardChanged?.Invoke();
            }
            finally { _isRefreshingNoticeboard = false; }
            if (_pendingRefresh) { _pendingRefresh = false; RefreshNoticeboard(); }
        }

        private void OnLoadDataHandler()
        {
            LoadState();
            StartCoroutine(DelayedProgressUpdate());
            EnsureStatTrackerSubscriptions();
            AuditQuestCompletionState();
        }

        private IEnumerator DelayedProgressUpdate()
        {
            yield return null;
            UpdateAllProgress();
        }

        private void AuditQuestCompletionState()
        {
            if (oracle == null || quests == null)
                return;

            var cohort = new HashSet<string>(StringComparer.Ordinal);
            foreach (var quest in quests)
                if (quest != null && !string.IsNullOrWhiteSpace(quest.questId)) cohort.Add(quest.questId);
            var total = cohort.Count;
            cachedTotalQuestCount = total;

            var completed = 0;
            long latestTicks = 0;
            if (oracle.saveData.Quests != null)
            {
                foreach (var pair in oracle.saveData.Quests)
                {
                    var record = pair.Value;
                    if (cohort.Contains(pair.Key) && record != null && record.Completed)
                    {
                        completed++;
                        if (record.CompletedTimestamp > latestTicks)
                            latestTicks = record.CompletedTimestamp;
                    }
                }
            }

            cachedCompletedQuestCount = completed;
            var g = oracle.saveData.General ??= new GameData.GeneralStats();
            g.LastQuestTotal = total;

            var allComplete = total > 0 && completed >= total;

            if (!allComplete)
            {
                cachedAllQuestsComplete = false;
                cachedCompletionSeconds = 0;
                cachedCompletionTicks = 0;
                g.FinalQuestCompletionTicks = 0;
                g.FinalQuestCompletionSeconds = 0;
                g.LastUploadedCompletionSeconds = 0;
                g.LastUploadedCompletionCheaterSeconds = 0;
                oracle.saveData.General = g;
                return;
            }

            if (latestTicks <= 0)
            {
                latestTicks = g.FinalQuestCompletionTicks > 0 ? g.FinalQuestCompletionTicks : DateTime.UtcNow.Ticks;
            }

            // Persist the first completion moment unless a new quest invalidated it (g field reset above).
            if (g.FinalQuestCompletionTicks <= 0)
                g.FinalQuestCompletionTicks = latestTicks;
            else
                g.FinalQuestCompletionTicks = Math.Max(g.FinalQuestCompletionTicks, latestTicks);

            cachedCompletionTicks = g.FinalQuestCompletionTicks;
            cachedCompletionSeconds = ResolveCompletionSeconds(cachedCompletionTicks);
            g.FinalQuestCompletionSeconds = cachedCompletionSeconds;

            cachedAllQuestsComplete = true;
            oracle.saveData.General = g;
        }

        private double ResolveCompletionSeconds(long completionTicks)
        {
            if (completionTicks <= 0 || oracle?.saveData == null)
                return Math.Max(0d, oracle?.saveData?.PlayTime ?? 0d);

            DateTime startTime;
            if (!DateTime.TryParse(oracle.saveData.DateStarted, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out startTime))
            {
                startTime = DateTime.UtcNow;
            }

            var completionTime = new DateTime(completionTicks, DateTimeKind.Utc);
            var spanSeconds = Math.Max(0d, (completionTime - startTime).TotalSeconds);
            var playtime = Math.Max(0d, oracle.saveData.PlayTime);

            if (spanSeconds <= 0d && playtime > 0d)
                return playtime;

            if (playtime > 0d)
                return Math.Max(spanSeconds, playtime);

            return spanSeconds;
        }

        public bool AllQuestsComplete => cachedAllQuestsComplete;

        public double FinalQuestCompletionSeconds => cachedCompletionSeconds;

        public int TotalQuestCount => cachedTotalQuestCount;
        public int CompletedQuestCount => cachedCompletedQuestCount;

        private void EnsureStatTrackerSubscriptions()
        {
            if (statEventsSubscribed)
                return;
            var st = statTracker ?? GameplayStatTracker.Instance;
            if (st == null)
                return;
            statTracker = st;
            statTracker.OnDistanceAdded += OnDistanceAdded;
            statTracker.OnRunEnded += OnRunEnded;
            statTracker.OnTaskCompletedEvent += OnTaskCompleted;
            statTracker.OnMaxRunDistanceChanged += OnMaxRunDistanceChanged;
            statEventsSubscribed = true;
        }

        private void OnMaxRunDistanceChanged(float _)
        {
            StartAvailableQuests();
            UpdateAllProgress();
            RefreshNoticeboard();
        }

        private IEnumerator SubscribeStatTrackerWhenReady()
        {
            // Try for a short period in case initialization order delays stat tracker creation
            for (var i = 0; i < 240 && !statEventsSubscribed; i++)
            {
                EnsureStatTrackerSubscriptions();
                if (statEventsSubscribed)
                    yield break;
                yield return null;
            }
        }
    }
}
