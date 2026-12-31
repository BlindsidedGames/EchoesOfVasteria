using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TimelessEchoes.Hero;
using TimelessEchoes.Skills;
using TimelessEchoes.Stats;
using TimelessEchoes.Quests;
using UnityEngine;
using static Blindsided.EventHandler;
using static Blindsided.Oracle;
using static TimelessEchoes.TELogger;
using static Blindsided.SaveData.StaticReferences;
using Resources = UnityEngine.Resources;
using Blindsided.Utilities.Pooling;

namespace TimelessEchoes.Buffs
{
    /// <summary>
    ///     Manages active buffs and persists them across scenes.
    /// </summary>
    [DefaultExecutionOrder(-1)]
    public partial class BuffManager : TimelessEchoes.Utilities.Singleton<BuffManager>
    {
        
        public event Action<BuffRecipe, bool> OnBuffCast; // (recipe, isAuto)

        private BuffRecipe[] cachedRecipes;

        private readonly List<ActiveBuff> activeBuffs = new();
        private readonly List<BuffRecipe> slotAssignments = new(new BuffRecipe[5]);
        private readonly List<bool> autoCastSlots = new(new bool[5]);
        private readonly Dictionary<BuffRecipe, float> cooldowns = new();

        private const float MinTimeScale = 0.001f;
        private const float MinFixedDelta = 1e-6f;

        private float baseTimeScale = 1f;
        private float baseFixedDeltaTime = 0.02f;
        private float fixedDeltaPerScale = 0.02f;


        public int UnlockedSlots
        {
            get
            {
                if (oracle != null)
                    return Mathf.Clamp(oracle.saveData.UnlockedBuffSlots, 1, slotAssignments.Count);
                return 1;
            }
        }

        public int UnlockedAutoSlots
        {
            get
            {
                if (oracle != null)
                    return Mathf.Clamp(oracle.saveData.UnlockedAutoBuffSlots, 0, autoCastSlots.Count);
                return 0;
            }
        }

        private bool ticking = true;

        public IReadOnlyList<ActiveBuff> ActiveBuffs => activeBuffs;

        public float BaseTimeScale => baseTimeScale;

        public bool AnySlotAutoBuffing
        {
            get
            {
                foreach (var flag in autoCastSlots)
                    if (flag)
                        return true;
                return false;
            }
        }

        public bool InstantTaskBuffActive
        {
            get
            {
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.InstantTasks && eff.value > 0f)
                            return true;
                return false;
            }
        }

        public float ResourceGainMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                    {
                        if (eff.type == BuffEffectType.ResourceMultiplier && eff.value > 0f)
                        {
                            // Treat legacy value of 1 as 100% (double). Otherwise interpret as +X%.
                            percent += Mathf.Approximately(eff.value, 1f) ? 100f : eff.value;
                        }
                    }
                return 1f + percent / 100f;
            }
        }

        public float ExperienceGainMultiplier
        {
            get
            {
                var additive = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.ExperienceBonusFraction)
                            additive += eff.value;
                var multiplier = 1f + additive;
                return multiplier < 0f ? 0f : multiplier;
            }
        }

        public IEnumerable<BuffRecipe> Recipes
        {
            get
            {
                if (cachedRecipes == null || cachedRecipes.Length == 0)
                    cachedRecipes = BuffRecipe.LoadAvailable("Buffs");
                return cachedRecipes;
            }
        }

        public bool HasUnlockedAbilities => Recipes.Any(recipe => recipe && recipe.IsUnlocked);

        /// <summary>
        /// Recomputes effects for all active buffs (e.g., after Cauldron tiers change).
        /// Durations and expire distances remain unchanged to keep behavior stable.
        /// </summary>
        public void RecomputeActiveBuffEffects()
        {
            for (var i = 0; i < activeBuffs.Count; i++)
            {
                var buff = activeBuffs[i];
                if (buff == null || buff.recipe == null) continue;
                // Refresh effects via recipe to pick up new power and cooldown policies
                buff.effects = buff.recipe.GetAggregatedEffects();
            }

            // Notify hero systems that derived stats need updating
            TimelessEchoes.Hero.HeroStatSystem.MarkDirty(
                TimelessEchoes.Hero.DirtyMask.Damage | TimelessEchoes.Hero.DirtyMask.AttackRate |
                TimelessEchoes.Hero.DirtyMask.CritChance | TimelessEchoes.Hero.DirtyMask.CritDamage | TimelessEchoes.Hero.DirtyMask.Move |
                TimelessEchoes.Hero.DirtyMask.Defense | TimelessEchoes.Hero.DirtyMask.Regen,
                TimelessEchoes.Hero.DirtyReason.BuffsChanged);
            ApplyTimeScaleModifier();
        }

        protected override void Awake()
        {
            base.Awake();
            var currentScale = Mathf.Max(MinTimeScale, Time.timeScale);
            baseTimeScale = currentScale;
            fixedDeltaPerScale = Mathf.Max(MinFixedDelta, Time.fixedDeltaTime / currentScale);
            baseFixedDeltaTime = Mathf.Max(MinFixedDelta, currentScale * fixedDeltaPerScale);
            // Ensure no active buffs linger between sessions
            ClearActiveBuffs(false);
            OnLoadData += LoadSlots;
        }

        private void Start()
        {
            StartCoroutine(DelayedLoad());
        }

        private void Update()
        {
            Tick(Time.deltaTime);
        }

        private IEnumerator DelayedLoad()
        {
            yield return null;
            LoadSlots();
        }

        protected override void OnDestroy()
        {
            RestoreTimeScale();
            base.OnDestroy();
            OnLoadData -= LoadSlots;
        }

        /// <summary>
        ///     Update all buff timers.
        /// </summary>
        /// <param name="delta">Time elapsed since last tick.</param>
        public void Tick(float delta)
        {
            if (ticking)
            {
                TickBuffs(delta);
                TickCooldowns(delta);
                // Only attempt auto-casting while ticking is enabled
                AutoCastBuffs();
            }
        }

        /// <summary>Pauses ticking of buff timers.</summary>
        public void Pause()
        {
            ticking = false;
        }

        /// <summary>Resumes ticking of buff timers.</summary>
        public void Resume()
        {
            ticking = true;
        }

        public void SetBaseTimeScale(float newScale)
        {
            var clampedScale = Mathf.Max(MinTimeScale, newScale);
            baseTimeScale = clampedScale;
            baseFixedDeltaTime = Mathf.Max(MinFixedDelta, clampedScale * fixedDeltaPerScale);
            ApplyTimeScaleModifier();
        }

        private void TickBuffs(float delta)
        {
            if (delta <= 0f) return;
            for (var i = activeBuffs.Count - 1; i >= 0; i--)
            {
                var buff = activeBuffs[i];
                buff.remaining -= delta;
                if (buff.remaining <= 0f)
                {
                    RemoveBuffAt(i);
                    TimelessEchoes.Hero.HeroStatSystem.MarkDirty(
                        TimelessEchoes.Hero.DirtyMask.Damage | TimelessEchoes.Hero.DirtyMask.AttackRate |
                        TimelessEchoes.Hero.DirtyMask.CritChance | TimelessEchoes.Hero.DirtyMask.CritDamage | TimelessEchoes.Hero.DirtyMask.Move |
                        TimelessEchoes.Hero.DirtyMask.Defense | TimelessEchoes.Hero.DirtyMask.Regen,
                        TimelessEchoes.Hero.DirtyReason.BuffsChanged);
                }
            }
        }

        private void TickCooldowns(float delta)
        {
            if (delta <= 0f || cooldowns.Count == 0) return;
            var keys = new List<BuffRecipe>(cooldowns.Keys);
            foreach (var recipe in keys)
            {
                cooldowns[recipe] -= delta;
                if (cooldowns[recipe] <= 0f)
                    cooldowns.Remove(recipe);
            }
        }

        public bool CanActivate(BuffRecipe recipe)
        {
            if (recipe == null || recipe.IsRetired) return false;
            if (GameManager.Instance && GameManager.Instance.HeroIsDead) return false;
            if (GetRemaining(recipe) > 0f) return false;
            if (cooldowns.TryGetValue(recipe, out var cd) && cd > 0f) return false;

            if (!recipe.IsUnlocked) return false;

            var tracker = GameplayStatTracker.Instance ??
                          FindAnyObjectByType<GameplayStatTracker>();
            if (tracker != null)
            {
                if (recipe.durationType == BuffDurationType.DistancePercent)
                {
                    var longest = Mathf.Max(1f, tracker.LongestRun);
                    var expireDist = longest * recipe.GetDuration();
                    if (tracker.CurrentRunDistance >= expireDist)
                        return false;
                }
            }

            return true;
        }

        public bool PurchaseBuff(BuffRecipe recipe)
        {
            return PurchaseBuff(recipe, false);
        }

        public bool PurchaseBuff(BuffRecipe recipe, bool isAuto)
        {
            if (!CanActivate(recipe)) return false;

            var tracker = GameplayStatTracker.Instance ??
                          FindAnyObjectByType<GameplayStatTracker>();
            tracker?.AddBuffCast();
            OnBuffCast?.Invoke(recipe, isAuto);

            if (activeBuffs.Exists(b => b.recipe == recipe))
                return false;

            var expireDist = float.PositiveInfinity;
            if (tracker != null)
            {
                if (recipe.durationType == BuffDurationType.DistancePercent)
                {
                    var longest = Mathf.Max(1f, tracker.LongestRun);
                    expireDist = longest * recipe.GetDuration();
                }
            }

            var buff = new ActiveBuff
            {
                recipe = recipe,
                effects = recipe.GetAggregatedEffects(),
                remaining = (recipe.durationType == BuffDurationType.DistancePercent)
                    ? float.PositiveInfinity
                    : recipe.GetDuration(),
                expireAtDistance = expireDist
            };
            activeBuffs.Add(buff);
            TimelessEchoes.Tasks.TaskWeightService.NotifyWeightsChanged();
            ApplyTimeScaleModifier();

            TimelessEchoes.Hero.HeroStatSystem.MarkDirty(
                TimelessEchoes.Hero.DirtyMask.Damage | TimelessEchoes.Hero.DirtyMask.AttackRate |
                TimelessEchoes.Hero.DirtyMask.CritChance | TimelessEchoes.Hero.DirtyMask.CritDamage | TimelessEchoes.Hero.DirtyMask.Move |
                TimelessEchoes.Hero.DirtyMask.Defense | TimelessEchoes.Hero.DirtyMask.Regen,
                TimelessEchoes.Hero.DirtyReason.BuffsChanged);

            // Start cooldown immediately for recipes that modify max distance so the timer
            // runs concurrently with the buff's active state.
            if (buff.effects.Exists(e =>
                    e.type == BuffEffectType.MaxDistanceIncrease ||
                    e.type == BuffEffectType.MaxDistancePercent))
                cooldowns[recipe] = recipe.GetCooldown();

            NotifyAutoBuffChanged();
            Log($"Buff {recipe.name} added", TELogCategory.Buff, this);

            var echoCount = recipe.GetEchoCount();
            if (recipe.echoConfig != null && echoCount > 0)
            {
                var spawned = EchoManager.SpawnEchoes(recipe.echoConfig, buff.remaining,
                    null, false, echoCount, excludeFromCap: true);
                foreach (var c in spawned)
                    if (c != null)
                        buff.echoes.Add(c);
                if (buff.echoes.Count > 0) GameplayAnalytics.First(isAuto ? "auto_echo" : "manual_echo");
            }

            return true;
        }

        public float GetRemaining(BuffRecipe recipe)
        {
            var buff = activeBuffs.Find(b => b.recipe == recipe);
            return buff != null ? buff.remaining : 0f;
        }

        public float GetCooldownRemaining(BuffRecipe recipe)
        {
            return cooldowns.TryGetValue(recipe, out var cd) ? Mathf.Max(0f, cd) : 0f;
        }

        public float MoveSpeedMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.MoveSpeedPercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float DamageMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.DamagePercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float DefenseMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.DefensePercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float AttackSpeedMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.AttackSpeedPercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float TaskSpeedMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.TaskSpeedPercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float HealthRegenPercent
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.HealthRegenPercent)
                            percent += eff.value;
                return percent;
            }
        }

        public float CritChancePercent
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.CritChancePercent)
                            percent += eff.value;
                return percent;
            }
        }
        public float CritDamagePercent
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.CritDamagePercent)
                            percent += eff.value;
                return percent;
            }
        }


        public float MaxDistanceMultiplier
        {
            get
            {
                var percent = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.MaxDistancePercent)
                            percent += eff.value;
                return 1f + percent / 100f;
            }
        }

        public float MaxDistanceFlatBonus
        {
            get
            {
                var flat = 0f;
                foreach (var b in activeBuffs)
                    foreach (var eff in b.effects)
                        if (eff.type == BuffEffectType.MaxDistanceIncrease)
                            flat += eff.value;
                return flat;
            }
        }

        private void LoadSlots()
        {
            if (oracle == null) return;
            ResetGatheringForProfileLoad();
            oracle.saveData.BuffSlots ??= new List<string>();
            while (oracle.saveData.BuffSlots.Count < slotAssignments.Count)
                oracle.saveData.BuffSlots.Add(null);
            oracle.saveData.AutoBuffSlots ??= new List<bool>();
            while (oracle.saveData.AutoBuffSlots.Count < autoCastSlots.Count)
                oracle.saveData.AutoBuffSlots.Add(false);
            for (var i = 0; i < slotAssignments.Count; i++)
            {
                var name = oracle.saveData.BuffSlots[i];
                slotAssignments[i] = null;
                autoCastSlots[i] = false;
                if (BuffRecipe.IsRetiredName(name))
                {
                    oracle.saveData.BuffSlots[i] = null;
                    oracle.saveData.AutoBuffSlots[i] = false;
                    continue;
                }
                if (string.IsNullOrEmpty(name)) continue;
                foreach (var rec in Recipes)
                    if (rec != null && rec.name == name)
                    {
                        slotAssignments[i] = rec;
                        break;
                    }
                autoCastSlots[i] = oracle.saveData.AutoBuffSlots[i];
            }
        }

        public bool IsSlotUnlocked(int slot)
        {
            return slot >= 0 && slot < UnlockedSlots;
        }

        public void AssignBuff(int slot, BuffRecipe recipe)
        {
            if (!IsSlotUnlocked(slot) || (recipe && recipe.IsRetired)) return;

            if (recipe != null)
                for (var i = 0; i < slotAssignments.Count; i++)
                    if (slotAssignments[i] == recipe)
                    {
                        slotAssignments[i] = null;
                        if (oracle != null && oracle.saveData.BuffSlots != null)
                            oracle.saveData.BuffSlots[i] = null;
                    }

            slotAssignments[slot] = recipe;

            if (oracle != null && oracle.saveData.BuffSlots != null)
                oracle.saveData.BuffSlots[slot] = recipe ? recipe.name : null;
        }

        public bool ActivateSlot(int slot)
        {
            if (!IsSlotUnlocked(slot)) return false;
            var recipe = slotAssignments[slot];
            return recipe != null && CanActivate(recipe) && PurchaseBuff(recipe);
        }

        public void UnlockSlots(int count)
        {
            if (oracle == null || count <= 0) return;
            var newCount = Mathf.Clamp(oracle.saveData.UnlockedBuffSlots + count, 1, slotAssignments.Count);
            oracle.saveData.UnlockedBuffSlots = newCount;
        }

        public void UnlockAutoSlots(int count)
        {
            if (oracle == null || count <= 0) return;

            // Determine previously unlocked count and new unlocked count
            var oldCount = Mathf.Clamp(oracle.saveData.UnlockedAutoBuffSlots, 0, autoCastSlots.Count);
            var newCount = Mathf.Clamp(oldCount + count, 0, autoCastSlots.Count);
            oracle.saveData.UnlockedAutoBuffSlots = newCount;

            // Ensure save list exists and is properly sized
            oracle.saveData.AutoBuffSlots ??= new List<bool>();
            while (oracle.saveData.AutoBuffSlots.Count < autoCastSlots.Count)
                oracle.saveData.AutoBuffSlots.Add(false);

            // Default any newly unlocked auto-cast slots to ON
            for (var i = oldCount; i < newCount; i++)
            {
                autoCastSlots[i] = true;
                SetAutoBuffSlot(i, true);
            }
        }

        public bool IsAutoSlotUnlocked(int slot)
        {
            return slot >= 0 && slot < UnlockedAutoSlots;
        }

        public bool IsSlotAutoCasting(int slot)
        {
            // Only report auto-casting when the corresponding auto slot is unlocked
            // to avoid showing stale UI states after wipes or before unlocks.
            return IsAutoSlotUnlocked(slot) && slot >= 0 && slot < autoCastSlots.Count && autoCastSlots[slot];
        }

        public void ToggleSlotAutoCast(int slot)
        {
            if (!IsAutoSlotUnlocked(slot)) return;
            if (slot < 0 || slot >= autoCastSlots.Count) return;
            autoCastSlots[slot] = !autoCastSlots[slot];
            if (oracle != null && oracle.saveData.AutoBuffSlots != null)
                SetAutoBuffSlot(slot, autoCastSlots[slot]);
        }

        public BuffRecipe GetAssigned(int slot)
        {
            return slot >= 0 && slot < slotAssignments.Count ? slotAssignments[slot] : null;
        }

        public void ClearActiveBuffs(bool startCooldowns = false)
        {
            for (var i = activeBuffs.Count - 1; i >= 0; i--)
                RemoveBuffAt(i, startCooldowns);
        }

        /// <summary>
        ///     Clears all active buffs when retreating/abandoning. Starts cooldowns only
        ///     if the current run has not lasted as long as the buff's cooldown duration.
        ///     This prevents cycling activations, while allowing long runs to return with
        ///     all buffs available again.
        /// </summary>
        /// <param name="runDuration">Duration of the just-ended run, in seconds.</param>
        public void ClearActiveBuffsForRetreat(float runDuration)
        {
            for (var i = activeBuffs.Count - 1; i >= 0; i--)
            {
                var buff = activeBuffs[i];
                var startCooldown = true;
                if (buff != null && buff.recipe != null)
                {
                    var cooldown = buff.recipe.GetCooldown();
                    if (runDuration >= cooldown)
                        startCooldown = false;
                }
                RemoveBuffAt(i, startCooldown);
            }
        }

        /// <summary>
        ///     Clears all cooldowns immediately. Use when a run ends by death/reap so the next
        ///     run starts with all buffs available.
        /// </summary>
        public void ResetCooldowns()
        {
            cooldowns.Clear();
        }

        /// <summary>
        ///     Clears any cooldown entries whose full cooldown duration is less than or equal to
        ///     the provided run duration. Intended for retreat/abandon returns where the run
        ///     lasted long enough that all cooldowns should reasonably be ready again.
        /// </summary>
        /// <param name="runDuration">Duration of the just-ended run, in seconds.</param>
        public void ClearCooldownsIfRunLongerThan(float runDuration)
        {
            if (runDuration <= 0f || cooldowns.Count == 0) return;
            var keys = new List<BuffRecipe>(cooldowns.Keys);
            foreach (var recipe in keys)
            {
                if (recipe == null) continue;
                var cd = recipe.GetCooldown();
                if (runDuration >= cd)
                    cooldowns.Remove(recipe);
            }
        }

        public void UpdateDistance(float heroX)
        {
            for (var i = activeBuffs.Count - 1; i >= 0; i--)
            {
                var buff = activeBuffs[i];
                if (heroX >= buff.expireAtDistance)
                {
                    var startCooldown = buff.recipe == null ||
                                        (buff.recipe.durationType != BuffDurationType.DistancePercent);
                    // Distance-based buffs that expire from distance do not start their cooldown.
                    RemoveBuffAt(i, startCooldown);
                }
            }
        }

        private void RemoveBuffAt(int index, bool startCooldown = true)
        {
            if (index < 0 || index >= activeBuffs.Count) return;
            var buff = activeBuffs[index];
            DestroyEchoes(buff);
            activeBuffs.RemoveAt(index);
            TimelessEchoes.Tasks.TaskWeightService.NotifyWeightsChanged();
            if (buff.recipe != null)
            {
                if (startCooldown)
                {
                    var hasMaxDistEffect = buff.effects != null &&
                                          buff.effects.Exists(e =>
                                              e.type == BuffEffectType.MaxDistanceIncrease ||
                                              e.type == BuffEffectType.MaxDistancePercent);
                    if (!hasMaxDistEffect)
                        cooldowns[buff.recipe] = buff.recipe.GetCooldown();
                }
                Log($"Buff {buff.recipe.name} expired", TELogCategory.Buff, this);
            }
            NotifyAutoBuffChanged();
            TimelessEchoes.Hero.HeroStatSystem.MarkDirty(
                TimelessEchoes.Hero.DirtyMask.Damage | TimelessEchoes.Hero.DirtyMask.AttackRate |
                TimelessEchoes.Hero.DirtyMask.CritChance | TimelessEchoes.Hero.DirtyMask.CritDamage | TimelessEchoes.Hero.DirtyMask.Move |
                TimelessEchoes.Hero.DirtyMask.Defense | TimelessEchoes.Hero.DirtyMask.Regen,
                TimelessEchoes.Hero.DirtyReason.BuffsChanged);
            ApplyTimeScaleModifier();
        }

        private void DestroyEchoes(ActiveBuff buff)
        {
            if (buff == null || buff.echoes == null) return;
            foreach (var c in buff.echoes)
            {
                if (c == null) continue;
                var echo = c;
                if (echo != null && echo.TryDeferExpiration())
                    continue; // let the echo finish current enemy/task
                // Return echoes to the pool to avoid leaving destroyed entries
                // inside the ObjectPool stack.
                PoolManager.Release(c.gameObject);
            }
            buff.echoes.Clear();
        }

        private void AutoCastBuffs()
        {
            // The first lesson must be completed by pressing the ability.
            if (UI.Toolkit.BuffIntroductionGuidance.Stage == 3) return;
            var tracker = GameplayStatTracker.Instance ??
                          FindAnyObjectByType<GameplayStatTracker>();
            if (tracker == null || !tracker.RunInProgress)
                return;

            var manager = TimelessEchoes.GameManager.Instance;
            if (manager != null && manager.RunLoadingActive)
                return;

            for (var i = 0; i < slotAssignments.Count && i < UnlockedSlots && i < autoCastSlots.Count && i < UnlockedAutoSlots; i++)
            {
                if (!autoCastSlots[i]) continue;
                var recipe = slotAssignments[i];
                if (recipe == null) continue;
                if (CanActivate(recipe))
                    PurchaseBuff(recipe, true);
            }
        }


        [Serializable]
        public class ActiveBuff
        {
            public readonly GatheringBuffState gathering = new();
            public BuffRecipe recipe;
            public List<BuffEffect> effects = new();
            public float remaining;
            public float expireAtDistance = float.PositiveInfinity;
            public List<EchoController> echoes = new();
        }

        private void ApplyTimeScaleModifier()
        {
            if (GameManager.HardcoreFallen) { Time.timeScale = 0; return; }
            var additive = 0f;
            foreach (var buff in activeBuffs)
            {
                if (buff?.effects == null) continue;
                foreach (var eff in buff.effects)
                {
                    if (eff.type == BuffEffectType.TimeScalePercent)
                        additive += eff.value;
                }
            }

            var targetScale = Mathf.Max(MinTimeScale, baseTimeScale + additive);
            Time.timeScale = targetScale;

            if (baseTimeScale > 0f)
                Time.fixedDeltaTime = baseFixedDeltaTime * (targetScale / baseTimeScale);
        }

        private void RestoreTimeScale()
        {
            Time.timeScale = baseTimeScale;
            Time.fixedDeltaTime = baseFixedDeltaTime;
        }
    }
}

