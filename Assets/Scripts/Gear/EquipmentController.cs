using System;
using System.Collections.Generic;
using System.Linq;
using Blindsided.Utilities;
using static Blindsided.EventHandler;
using static Blindsided.Oracle;
using UnityEngine;

namespace TimelessEchoes.Gear
{
    [DefaultExecutionOrder(-1)]
    public class EquipmentController : MonoBehaviour
    {
        public static EquipmentController Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Instance = null;


        [SerializeField] private List<string> slots = new() { "Weapon", "Helmet", "Chest", "Boots" };

        private readonly Dictionary<string, GearItem> equippedBySlot = new();
        private readonly HashSet<string> explicitlyReplacedSlots = new(StringComparer.Ordinal);
        private bool equipmentLoaded;

        public event Action OnEquipmentChanged;

        public IReadOnlyList<string> Slots => slots;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            OnSaveData += SaveState;
            OnLoadData += LoadState;
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
            OnSaveData -= SaveState;
            OnLoadData -= LoadState;
        }

        public GearItem GetEquipped(string slot)
        {
            return slot != null && equippedBySlot.TryGetValue(slot, out var item) ? item : null;
        }

        public bool Equip(GearItem item)
        {
            if (oracle?.saveData?.HardcoreFallen == true) return false;
            if (item == null || string.IsNullOrWhiteSpace(item.slot))
                return false;

            var slot = item.slot;
            var hadPrevious = equippedBySlot.TryGetValue(slot, out var previous);
            equippedBySlot[slot] = item;
            if (equipmentLoaded)
                explicitlyReplacedSlots.Add(slot);

            try
            {
                // Stage the complete raw record before notifying listeners. If serialization fails,
                // both the runtime item and the previously loaded record remain authoritative.
                if (equipmentLoaded)
                    SaveState();
            }
            catch (Exception ex)
            {
                if (hadPrevious)
                    equippedBySlot[slot] = previous;
                else
                    equippedBySlot.Remove(slot);
                explicitlyReplacedSlots.Remove(slot);
                var rarity = item.rarity != null ? item.rarity.name : "null";
                Debug.LogError($"EquipmentController: Equip failed (slot='{slot}', rarity='{rarity}'). {ex}");
                return false;
            }

            try
            {
                OnEquipmentChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.LogError($"EquipmentController: Equipment-change notification failed for slot '{slot}'. {ex}");
            }
            if (equipmentLoaded) GameplayAnalytics.First("equip");

            return true;
        }

        public float GetTotalForStat(StatDefSO stat)
        {
            if (stat == null) return 0f;
            float sum = 0f;
            foreach (var kv in equippedBySlot)
            {
                var gi = kv.Value;
                if (gi == null) continue;
                foreach (var a in gi.affixes)
                    if (a != null && a.stat == stat)
                        sum += a.value;
            }
            return sum;
        }

        public float GetCritChance(StatDefSO critStat)
        {
            return GetTotalForStat(critStat);
        }

        public float GetTotalForMapping(HeroStatMapping mapping)
        {
            float sum = 0f;
            foreach (var kv in equippedBySlot)
            {
                var gi = kv.Value;
                if (gi == null) continue;
                foreach (var a in gi.affixes)
                {
                    if (a == null || a.stat == null) continue;
                    if (a.stat.heroMapping == mapping)
                        sum += a.value;
                }
            }
            return sum;
        }

        #region Save/Load
        private void SaveState()
        {
            if (oracle == null) return;
            try
            {
                // Never overwrite existing saved gear with an empty/partial snapshot before we've loaded at least once
                if (!equipmentLoaded)
                {
                    var unloadedRecords = oracle.saveData?.EquipmentBySlot;
                    if (unloadedRecords != null && unloadedRecords.Count > 0)
                        return;
                }
                var existingRecords = oracle.saveData?.EquipmentBySlot ??
                                      new Dictionary<string, Blindsided.SaveData.GearItemRecord>();
                // Unknown slots remain untouched. For known slots, resolved runtime values replace
                // their matching fields below while unavailable rarity/affix records are merged back.
                var dict = new Dictionary<string, Blindsided.SaveData.GearItemRecord>(existingRecords);
                var committedReplacements = new List<string>();
                foreach (var kv in equippedBySlot)
                {
                    try
                    {
                        var slot = kv.Key;
                        var item = kv.Value;
                        if (item == null) continue;
                        var matchingPairs = existingRecords
                            .Where(pair => string.Equals(
                                ResolveSlotName(pair.Value?.slot, pair.Key),
                                slot,
                                StringComparison.Ordinal))
                            .ToList();
                        var existingPair = matchingPairs.FirstOrDefault(pair =>
                            string.Equals(pair.Key, slot, StringComparison.Ordinal));
                        if (string.IsNullOrEmpty(existingPair.Key))
                            existingPair = matchingPairs.FirstOrDefault();
                        var explicitlyReplaced = explicitlyReplacedSlots.Contains(slot);
                        var oldRecord = explicitlyReplaced ? null : existingPair.Value;
                        var rec = new Blindsided.SaveData.GearItemRecord
                        {
                            slot = slot,
                            rarity = item.rarity != null ? item.rarity.name : oldRecord?.rarity,
                            affixes = new List<Blindsided.SaveData.GearAffixRecord>()
                        };
                        foreach (var a in item.affixes)
                        {
                            if (a == null)
                                continue;
                            if (a.stat == null)
                            {
                                if (explicitlyReplaced)
                                    throw new InvalidOperationException(
                                        $"New equipment for slot '{slot}' contains an unresolved stat.");
                                continue;
                            }
                            // Compute quality (pre-floor normalized quantile t) from current saved value using linear normalization
                            double q = TimelessEchoes.Gear.StatRollMath.ToNormalizedQuantileLinear(a.stat, a.value, item.rarity);
                            rec.affixes.Add(new Blindsided.SaveData.GearAffixRecord
                            {
                                statId = a.stat.id ?? a.stat.name,
                                quality = q
                                // Intentionally omit legacy 'value' to stop writing it from 1.2.18+
                            });
                        }

                        if (oldRecord?.affixes != null && item.rarity == null &&
                            !string.IsNullOrWhiteSpace(oldRecord.rarity))
                        {
                            // Without the saved rarity definition, reconstructed values cannot apply
                            // its floor correctly. Preserve the exact raw affix records until that
                            // content is available again.
                            rec.affixes = new List<Blindsided.SaveData.GearAffixRecord>(oldRecord.affixes);
                        }
                        else if (oldRecord?.affixes != null)
                        {
                            var resolvedIds = new HashSet<string>(
                                item.affixes
                                    .Where(affix => affix?.stat != null)
                                    .Select(affix => GetCanonicalStatId(affix.stat))
                                    .Where(statId => !string.IsNullOrWhiteSpace(statId)),
                                StringComparer.OrdinalIgnoreCase);
                            var allStats = AssetCache.GetAll<StatDefSO>(string.Empty);
                            foreach (var oldAffix in oldRecord.affixes)
                            {
                                if (oldAffix == null)
                                    continue;

                                var oldStat = ResolveStat(allStats, oldAffix.statId);
                                var canonicalOldId = GetCanonicalStatId(oldStat);
                                if (!string.IsNullOrWhiteSpace(canonicalOldId) &&
                                    resolvedIds.Contains(canonicalOldId))
                                    continue;

                                rec.affixes.Add(oldAffix);
                            }
                        }

                        foreach (var matchingPair in matchingPairs)
                            dict.Remove(matchingPair.Key);
                        dict[slot] = rec;
                        if (explicitlyReplaced)
                            committedReplacements.Add(slot);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"EquipmentController could not serialize slot '{kv.Key}'.",
                            ex);
                    }
                }
                oracle.saveData.EquipmentBySlot = dict;
                explicitlyReplacedSlots.ExceptWith(committedReplacements);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("EquipmentController could not build a complete snapshot.", ex);
            }
        }

        private void LoadState()
        {
            if (oracle == null) return;
            try
            {
                equipmentLoaded = false;
                var nextEquippedBySlot = new Dictionary<string, GearItem>();
                var data = oracle.saveData.EquipmentBySlot;
                if (data == null)
                {
                    equippedBySlot.Clear();
                    explicitlyReplacedSlots.Clear();
                    OnEquipmentChanged?.Invoke();
                    equipmentLoaded = true;
                    return;
                }

                var allRarities = AssetCache.GetAll<RaritySO>("");
                var allStats = AssetCache.GetAll<StatDefSO>("");
                if (allRarities == null || allRarities.Length == 0)
                    Debug.LogWarning("EquipmentController: No RaritySO assets found in Resources – cannot fully reconstruct gear visuals.");
                if (allStats == null || allStats.Length == 0)
                    Debug.LogWarning("EquipmentController: No StatDefSO assets found in Resources – cannot reconstruct gear affixes.");
                foreach (var kv in data)
                {
                    try
                    {
                        var rec = kv.Value;
                        if (rec == null) continue;
                        // Resolve the canonical slot name. Prefer the record's slot, but
                        // fall back to the dictionary key for compatibility with older saves
                        // where the record.slot field may be null/empty or differently cased.
                        var resolvedSlot = ResolveSlotName(rec.slot, kv.Key);
                        if (string.IsNullOrWhiteSpace(resolvedSlot))
                            continue; // cannot determine a valid slot; skip

                        var item = new GearItem { slot = resolvedSlot, rarity = null };
                        if (!string.IsNullOrWhiteSpace(rec.rarity))
                        {
                            item.rarity = allRarities.FirstOrDefault(r => r != null && r.name == rec.rarity);
                            if (item.rarity == null)
                                Debug.LogWarning($"EquipmentController: Rarity '{rec.rarity}' not found in Resources – item sprite may be missing for slot '{resolvedSlot}'.");
                        }

                        if (rec.affixes != null)
                        {
                            foreach (var ar in rec.affixes)
                            {
                                if (ar == null) continue;
                                var stat = ResolveStat(allStats, ar.statId);
                                if (stat == null)
                                {
                                    Debug.LogWarning($"EquipmentController: Stat '{ar.statId}' not found in Resources — affix skipped for slot '{resolvedSlot}'.");
                                    continue;
                                }
                                // Prefer quality when present; fall back to legacy value
                                float valueFromQuality;
                                // Only use quality when present; treat default zero as missing if legacy value is meaningful
                                if (ar.quality >= 0.0 && ar.quality <= 1.0 && !(ar.quality <= 1e-12 && ar.value > 0f))
                                {
                                    // Remap using current stat def and apply current rarity floor, ignore band clamps
                                    var q = Mathf.Clamp01((float)ar.quality);
                                    var raw = stat.RemapRoll(q);
                                    float floorQ = item.rarity != null ? Mathf.Clamp01(item.rarity.floorPercent / 100f) : 0f;
                                    float floorVal = Mathf.Lerp(stat.minRoll, stat.maxRoll, floorQ);
                                    valueFromQuality = Mathf.Max(raw, floorVal);
                                }
                                else
                                {
                                    // Legacy fallback: use old absolute value
                                    valueFromQuality = ar.value;
                                }
                                item.affixes.Add(new GearAffix { stat = stat, value = valueFromQuality });
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(item.slot) && slots.Contains(item.slot))
                            nextEquippedBySlot[item.slot] = item;
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"EquipmentController could not reconstruct slot key '{kv.Key}'.",
                            ex);
                    }
                }

                equippedBySlot.Clear();
                foreach (var pair in nextEquippedBySlot)
                    equippedBySlot[pair.Key] = pair.Value;
                explicitlyReplacedSlots.Clear();
                OnEquipmentChanged?.Invoke();
                equipmentLoaded = true;
            }
            catch (Exception ex)
            {
                equipmentLoaded = false;
                throw new InvalidOperationException("EquipmentController could not load a complete runtime state.", ex);
            }
        }
        #endregion

        private string NormalizeSlotName(string slot)
        {
            if (string.IsNullOrWhiteSpace(slot)) return slot;
            if (slot == "Helm") return "Helmet";
            return slot;
        }

        private static StatDefSO ResolveStat(IEnumerable<StatDefSO> allStats, string idOrName)
        {
            if (allStats == null || string.IsNullOrWhiteSpace(idOrName))
                return null;

            return allStats.FirstOrDefault(stat =>
                stat != null && (stat.id == idOrName || stat.name == idOrName));
        }

        private static string GetCanonicalStatId(StatDefSO stat)
        {
            if (stat == null)
                return null;

            return string.IsNullOrWhiteSpace(stat.id) ? stat.name : stat.id;
        }

        private string ResolveSlotName(string recordSlot, string dictKeySlot)
        {
            // Try preferred: recordSlot, then fallback: dictKeySlot
            foreach (var candidate in new[] { recordSlot, dictKeySlot })
            {
                var s = candidate;
                if (string.IsNullOrWhiteSpace(s)) continue;
                s = s.Trim();
                // Map common alias
                if (s.Equals("Helm", System.StringComparison.OrdinalIgnoreCase))
                    s = "Helmet";
                // If candidate already exactly matches a configured slot, accept
                var exact = slots.FirstOrDefault(x => x != null && x.Equals(s, System.StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(exact)) return exact;
                // Case-insensitive match to configured slots
                var ci = slots.FirstOrDefault(x => x != null && x.Equals(s, System.StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(ci)) return ci;
            }
            return null;
        }
    }
}
