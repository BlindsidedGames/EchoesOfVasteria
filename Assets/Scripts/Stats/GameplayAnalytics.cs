using System;
using System.Collections.Generic;
using System.Text;
using Blindsided;
using Blindsided.SaveData;
using UnityEngine;
using UnityEngine.Networking;

namespace TimelessEchoes
{
    // Deliberately independent of saves, cloud sync, accounts and crash reporting.
    public static class GameplayAnalytics
    {
        private const string Endpoint = "https://www.blindsidedgames.com/api/echoes/analytics";
#if UNITY_EDITOR
        private const string Prefix = "echoes.editor.analytics.";
        public static Action<string> CaptureForTests;
#else
        private const string Prefix = "echoes.analytics.";
#endif
        public const string Preference = Prefix + "enabled";
        private const int BatchSize = 12;
        private static readonly Queue<Point> Pending = new();
        private static UnityWebRequest request;
        private static float nextTick;
        private static bool? enabled;
        private static bool failed;
        private static string install;
        private static int lastDay;
        private static GameData current;
        private static Ledger ledger;
        private static string ledgerKey;
        private static float startCap;
        private enum Start { Departure, Repeat, Resume }
        private static Start? startKind;
        private static int PlayedSeconds => Math.Max(0, (int)current.PlayTime);

        [Serializable]
        private class Batch
        {
            public int schema = 1;
            public string install, version, platform;
            public Point[] events;
        }

        [Serializable]
        private class Point
        {
            public string kind, subject, action, cohort;
            public bool hardcore;
            public int seconds, outings;
            public double[] values;
        }

        // This object stays in local preferences. Never include it in a Batch.
        [Serializable]
        private class Ledger
        {
            public string started;
            public bool fresh;
            public int outings;
            public List<string> seen = new();
            public List<QuestClock> quests = new();
        }

        [Serializable]
        private class QuestClock
        {
            public string key;
            public int seconds, outings, stage;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Stop();
            enabled = null;
#if UNITY_EDITOR
            CaptureForTests = null;
#endif
            failed = false;
            nextTick = 0;
        }

        public static bool Enabled
        {
            get => enabled ??= PlayerPrefs.GetInt(Preference, 1) != 0;
            set
            {
                enabled = value;
                if (!value) Stop();
                PlayerPrefs.SetInt(Preference, value ? 1 : 0);
                if (!value)
                {
                    PlayerPrefs.DeleteKey(Prefix + "id");
                    PlayerPrefs.DeleteKey(Prefix + "day");
                    PlayerPrefs.DeleteKey(Prefix + "first");
                    for (var i = 0; i < 3; i++) PlayerPrefs.DeleteKey(Prefix + "slot" + i);
                }
                PlayerPrefs.Save();
            }
        }

        private static void Stop()
        {
            Pending.Clear();
            install = null;
            current = null;
            ledger = null;
            startKind = null;
            lastDay = 0;
            request?.Abort();
            request?.Dispose();
            request = null;
        }

        // Never run telemetry in editor tests or development builds. A malformed
        // preference or transport failure must not interrupt a gameplay callback.
        private static bool Ready(bool settlement = false)
        {
#if UNITY_EDITOR
            if (CaptureForTests == null) return false;
#else
            if (Debug.isDebugBuild) return false;
#endif
            if (failed || !Enabled) return false;
            var owner = Oracle.oracle;
            if (!owner || !owner.HasLoadedCurrentSlotData ||
                (!settlement && GameManager.Instance && GameManager.Instance.SettlingBackground)) return false;
            if (current == owner.saveData && ledger != null) return true;
            try
            {
                current = owner.saveData;
                startKind = null;
                ledgerKey = Prefix + "slot" + owner.CurrentSlot;
                var json = PlayerPrefs.GetString(ledgerKey);
                ledger = string.IsNullOrEmpty(json) ? null : JsonUtility.FromJson<Ledger>(json);
                if (ledger?.seen == null || ledger.quests == null || ledger.started != current.DateStarted)
                    ledger = new Ledger { started = current.DateStarted };
                return true;
            }
            catch (Exception) { failed = true; return false; }
        }

        private static void Persist()
        {
            try { PlayerPrefs.SetString(ledgerKey, JsonUtility.ToJson(ledger)); }
            catch (Exception) { failed = true; }
        }

        private static void Record(string kind, string subject, string action, params double[] values)
        {
            if (Pending.Count >= 4 * BatchSize) return;
            foreach (var number in values)
                if (double.IsNaN(number) || double.IsInfinity(number)) return;
            Pending.Enqueue(new Point
            {
                kind = kind, subject = subject, action = action, values = values,
                hardcore = current.Hardcore, cohort = ledger.fresh ? "fresh" : "existing",
                seconds = PlayedSeconds, outings = ledger.outings
            });
        }

        internal static void FreshSave()
        {
            if (!Ready()) return;
            ledger = new Ledger { started = current.DateStarted, fresh = true };
            First("fresh");
        }

        internal static void First(string name)
        {
            if (!Ready() || !ledger.fresh || ledger.seen.Contains(name)) return;
            ledger.seen.Add(name);
            Persist();
            Record("first", name, Screen.width > Screen.height ? "landscape" : "portrait");
        }

        internal static void StartRun(bool fromTown, bool resumed, float cap)
        {
            if (!Ready()) return;
            startKind = resumed ? Start.Resume : fromTown ? Start.Departure : Start.Repeat;
            startCap = resumed ? 0 : cap;
            if (resumed || !fromTown) return;
            ledger.outings++;
            Persist();
            if (ledger.outings == 1) First("departure");
            if (ledger.outings == 2) First("second");
            if (ledger.seen.Contains("equip")) First("after_equip");
        }

        public static string Outcome(GameData.RunRecord run, bool hardcore) =>
            run.Abandoned ? "abandon" : run.Reaped ? "reap" :
            run.Died ? (hardcore ? "hardcore_death" : "death") : "return";

        private static string Map(string map) => map switch
        {
            "Woods" or "River" or "Mines" or "Farmlands" or "Beach" or "Haloween" => map,
            _ => "other"
        };

        internal static void Run(GameData.RunRecord run, GameManager.MapScalingMode scaling, float estimated)
        {
            if (run == null || !Ready() || startKind == null) return;
            if (run.Reaped) First("reap");
            Record("run", Map(run.MapType), Outcome(run, current.Hardcore),
                run.StartingDistance, run.Distance, startCap, run.EnemiesKilled, run.TasksCompleted,
                Math.Max(0, run.ActiveSeconds - estimated), estimated, run.EchoKills, run.EchoTasks,
                Math.Max(0, run.ResourcesCollected - run.BonusResourcesCollected),
                scaling == GameManager.MapScalingMode.KillBased ? 1 : 0,
                (int)startKind.Value, run.Duration);
            if (run.BonusResourcesCollected > 0)
                Record("outing", "town", "bonus", run.BonusResourcesCollected);
            startKind = null;
        }

        internal static void Background(string map, params double[] values)
        {
            if (Ready(true)) Record("background", Map(map), "committed", values);
        }

        private static string QuestKey(string id) => id switch
        {
            "An Old Timer" => "old_timer",
            "Rock and Stone" => "rock_stone",
            "Meeting Ivan" => "meet_ivan",
            "Ivan's First Lesson" => "ivan_lesson",
            "The names Gill" => "gill",
            "Farm.Garden.Introduction.v1" => "garden",
            "Farm.Project.MillSails.v1" => "sails",
            _ => null
        };

        internal static void QuestReady(string id, bool inTown)
        {
            Quest(id, "ready");
            if (inTown) Quest(id, "eligible");
        }

        internal static void Quest(string id, string stage)
        {
            var key = QuestKey(id);
            if (key == null || !Ready()) return;
            // Never manufacture a funnel entry for a quest already in an old save.
            var next = stage switch { "available" => 1, "accepted" => 2, "ready" => 3, "eligible" => 4, "completed" => 5, _ => 0 };
            QuestClock clock = null;
            foreach (var entry in ledger.quests)
                if (entry.key == key) { clock = entry; break; }
            if (clock == null)
            {
                if (next != 1) return;
                clock = new QuestClock { key = key, seconds = PlayedSeconds, outings = ledger.outings };
                ledger.quests.Add(clock);
            }
            if (next <= clock.stage) return;
            Record("quest", key, stage, Math.Max(0, PlayedSeconds - clock.seconds),
                Math.Max(0, ledger.outings - clock.outings), clock.stage);
            clock.stage = next;
            clock.seconds = PlayedSeconds;
            clock.outings = ledger.outings;
            Persist();
        }

        internal static void Tick(bool flush = false)
        {
            if (!flush && Time.realtimeSinceStartup < nextTick) return;
            nextTick = Time.realtimeSinceStartup + 5;
            if (!Ready()) return;
            try
            {
                if (install == null)
                {
                    install = PlayerPrefs.GetString(Prefix + "id");
                    if (!Guid.TryParseExact(install, "N", out _))
                    {
                        install = Guid.NewGuid().ToString("N");
                        PlayerPrefs.SetString(Prefix + "id", install);
                    }
                    lastDay = PlayerPrefs.GetInt(Prefix + "day");
                }

                var day = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerDay);
                if (day > lastDay)
                {
                    if (lastDay == 0) PlayerPrefs.SetInt(Prefix + "first", day);
                    Record("daily", "install", "active", Math.Max(0, day - PlayerPrefs.GetInt(Prefix + "first", day)));
                    lastDay = day;
                    PlayerPrefs.SetInt(Prefix + "day", day);
                }

                if (request != null && !request.isDone) return;
                request?.Dispose();
                request = null;
                if (Pending.Count == 0) return;
                var batch = new Batch
                {
                    install = install, version = Application.version,
                    platform = Application.platform == RuntimePlatform.Android ? "android" :
                        Application.platform == RuntimePlatform.IPhonePlayer ? "ios" : "desktop",
                    events = new Point[Math.Min(Pending.Count, BatchSize)]
                };
                for (var i = 0; i < batch.events.Length; i++) batch.events[i] = Pending.Dequeue();
                var body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(batch));
                if (body.Length > 8192) return;
#if UNITY_EDITOR
                CaptureForTests?.Invoke(Encoding.UTF8.GetString(body));
#else
                request = new UnityWebRequest(Endpoint, "POST")
                {
                    uploadHandler = new UploadHandlerRaw(body) { contentType = "application/json" },
                    timeout = 8, redirectLimit = 0
                };
                request.SendWebRequest();
#endif
            }
            catch (Exception) { failed = true; Stop(); }
        }
    }
}
