#if UNITY_INCLUDE_TESTS && UNITY_EDITOR
using System.Collections;
using Blindsided.SaveData;
using NUnit.Framework;
using TimelessEchoes;
using TimelessEchoes.UI;
using TimelessEchoes.UI.Toolkit;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace Tests.PlayMode
{
    public sealed partial class FieldsProductionPlayModeTests
    {
        [Test]
        public void GameplaySharingDistinguishesReaperAndPermanentDeath()
        {
            var run = new GameData.RunRecord();
            Assert.AreEqual("return", GameplayAnalytics.Outcome(run, false));
            run.Died = true;
            Assert.AreEqual("death", GameplayAnalytics.Outcome(run, false));
            Assert.AreEqual("hardcore_death", GameplayAnalytics.Outcome(run, true));
            run.Reaped = true;
            Assert.AreEqual("reap", GameplayAnalytics.Outcome(run, true));
            Assert.AreEqual("abandon", GameplayAnalytics.Outcome(new GameData.RunRecord { Abandoned = true }, false));
        }

        [System.Serializable]
        private class CapturedBatch
        {
            public string install = "";
            public CapturedPoint[] events = null;
        }

        [System.Serializable]
        private class CapturedPoint
        {
            public string kind = "";
            public double[] values = null;
        }

        [Test]
        public void GameplaySharingReportsOnceAndDiscardsQueuedEventsOnOptOut()
        {
            var original = PlayerPrefs.GetInt(GameplayAnalytics.Preference, -1);
            var batches = new System.Collections.Generic.List<string>();
            void Report(string method, params object[] args) => typeof(GameplayAnalytics)
                .GetMethod(method, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Invoke(null, args);
            try
            {
                GameplayAnalytics.Enabled = false;
                PlayerPrefs.DeleteKey(GameplayAnalytics.Preference);
                Report("Reset");
                Assert.True(GameplayAnalytics.Enabled, "Default on for a new installation");
                GameplayAnalytics.CaptureForTests = batches.Add;
                oracle.saveData.DateStarted = "never-upload-save-metadata";
                Report("FreshSave");
                Report("First", "character");
                Report("First", "character");
                Report("Quest", "not-an-authored-key", "available");
                Report("Quest", "Meeting Ivan", "completed");
                Report("Quest", "Rock and Stone", "available");
                Report("Quest", "Rock and Stone", "accepted");
                Report("StartRun", true, false, 100f);
                oracle.saveData.PlayTime += 25;
                Report("QuestReady", "Rock and Stone", false);
                Report("QuestReady", "Rock and Stone", true);
                Report("QuestReady", "Rock and Stone", true);
                Report("Run", new GameData.RunRecord {
                    MapType = "Mines", Reaped = true, Died = true, ActiveSeconds = 23,
                    ResourcesCollected = 28, BonusResourcesCollected = 8
                }, GameManager.MapScalingMode.DistanceBased, 3f);
                Report("Background", "Woods", new double[] { 70, 0, 2, 40, 15, 1, 0, 2, 1, 8 });
                Report("Tick", true);
                Report("Tick", true);
                Assert.AreEqual(1, batches.Count);
                var json = batches[0];
                var sent = JsonUtility.FromJson<CapturedBatch>(json);
                Assert.AreEqual(12, sent.events.Length);
                var run = System.Array.Find(sent.events, e => e.kind == "run");
                Assert.AreEqual(20, run.values[5], "Foreground excludes estimated time");
                Assert.AreEqual(20, run.values[9], "Base excludes the town bonus");
                Assert.AreEqual(8, System.Array.Find(sent.events, e => e.kind == "outing").values[0]);
                StringAssert.DoesNotContain("never-upload", json);
                StringAssert.DoesNotContain("not-an-authored", json);
                StringAssert.DoesNotContain("meet_ivan", json);
                Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(json, "character").Count);
                Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(json, "eligible").Count);
                var capture = System.Environment.GetEnvironmentVariable("ECHOES_ANALYTICS_CAPTURE");
                if (!string.IsNullOrEmpty(capture))
                    System.IO.File.WriteAllText(System.IO.Path.Combine(capture, "wire.json"), json);
                Report("First", "equip");
                GameplayAnalytics.Enabled = false;
                Report("Tick", true);
                Assert.AreEqual(1, batches.Count);
                GameplayAnalytics.Enabled = true;
                Report("Tick", true);
                Assert.AreEqual(2, batches.Count);
                StringAssert.DoesNotContain("equip", batches[1]);
                Assert.AreNotEqual(sent.install, JsonUtility.FromJson<CapturedBatch>(batches[1]).install,
                    "Opting back in rotates the installation ID");
            }
            finally
            {
                GameplayAnalytics.CaptureForTests = null;
                GameplayAnalytics.Enabled = false;
                GameplayAnalytics.Enabled = original != 0;
                if (original < 0) PlayerPrefs.DeleteKey(GameplayAnalytics.Preference);
            }
        }

        [UnityTest]
        public IEnumerator GameplaySharingCanBeDisabledAcrossLayouts()
        {
            var key = GameplayAnalytics.Preference;
            var original = PlayerPrefs.GetInt(key, -1);
            var instance = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/UI/Toolkit/Options.prefab"));
            var options = instance.GetComponent<ToolkitOptionsScreen>();
            // Opening through the real window manager suspends portrait focus mode.
            var windows = oracleObject.AddComponent<TownWindowManager>();
            windows.enabled = false;
            typeof(TownWindowManager).GetField("toolkitOptions", Private).SetValue(windows, options);
            var mouse = UnityEngine.InputSystem.InputSystem.AddDevice<UnityEngine.InputSystem.Mouse>();
            instance.AddComponent<UnityEngine.EventSystems.EventSystem>();
            instance.AddComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            IEnumerator Click(Button element)
            {
                var scale = RuntimePanelUtils.ScreenToPanel(element.panel, Vector2.one);
                var center = element.worldBound.center;
                var state = new UnityEngine.InputSystem.LowLevel.MouseState {
                    position = new Vector2(center.x / scale.x, Screen.height - center.y / scale.y) };
                foreach (var pressed in new[] { false, true, false })
                {
                    UnityEngine.InputSystem.InputSystem.QueueStateEvent(mouse,
                        state.WithButton(UnityEngine.InputSystem.LowLevel.MouseButton.Left, pressed));
                    yield return null; yield return null;
                }
            }
            try
            {
                GameplayAnalytics.Enabled = true;
                windows.OpenWindow(TownWindowManager.Window.Options);
                Assert.True(options.IsOpen);
                yield return null; yield return null;
                var ui = instance.GetComponent<UIDocument>().rootVisualElement;
                yield return Click(ui.Q<Button>("gameplay-tab"));
                foreach (var size in new[] { new Vector2Int(1920, 1080), new Vector2Int(960, 2078), new Vector2Int(1920, 1080) })
                {
                    PlayModeWindow.SetCustomRenderingResolution((uint)size.x, (uint)size.y, "Gameplay sharing");
                    yield return new WaitForSecondsRealtime(.2f);
                    Assert.AreEqual(size.x, Screen.width);
                    var button = ui.Q<Button>("gameplay-stats");
                    Assert.GreaterOrEqual(button.worldBound.height, 23);
                    var target = button.panel.Pick(button.worldBound.center);
                    Assert.True(target == button || button.Contains(target), "Toggle must receive pointer input");
                    Assert.LessOrEqual(button.Q<Label>().worldBound.xMax, button.worldBound.xMax + 1);
                    Assert.True(button.enabledInHierarchy);
                    var before = GameplayAnalytics.Enabled;
                    yield return Click(button);
                    yield return null;
                    var capture = System.Environment.GetEnvironmentVariable("ECHOES_ANALYTICS_CAPTURE");
                    if (!string.IsNullOrEmpty(capture))
                        ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(capture, "sharing-" + size.x + ".png"));
                    yield return null; yield return null;
                    Assert.AreEqual(!before, GameplayAnalytics.Enabled, $"Toggle at {size}");
                    Assert.AreEqual(before ? 0 : 1, PlayerPrefs.GetInt(key, -1));
                }
                options.Hide();
                Assert.True(options.Show());
                Assert.False(GameplayAnalytics.Enabled);
            }
            finally
            {
                GameplayAnalytics.Enabled = original != 0;
                if (original < 0) PlayerPrefs.DeleteKey(key);
                UnityEngine.InputSystem.InputSystem.RemoveDevice(mouse);
                options.Hide();
                Object.Destroy(instance);
            }
        }
    }
}
#endif
