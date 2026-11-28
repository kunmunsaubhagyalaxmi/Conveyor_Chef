#if UNITY_EDITOR
// Trailer footage bot (editor only, never in a build). Started by Tools > Trailer > Record
// Gameplay Clips (TrailerCapture.cs): it plays the chosen levels like a player would while
// the editor records one continuous video, and writes markers.json so the trailer can be cut
// from it (where each level starts and ends, and where every tap landed).
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Watermelon;
using Watermelon.BusStop;

namespace ConveyorChef.Trailer
{
    public class TrailerAutoPlayer : MonoBehaviour
    {
        public const string ActiveKey = "Trailer.Active";
        public const string LevelsKey = "Trailer.Levels";
        public const string OutKey = "Trailer.Out";
        public const string ShowcaseKey = "Trailer.Showcase";
        // A story run: steps separated by ';' (see RunScript). Empty = the plain level list.
        public const string ScriptKey = "Trailer.Script";

        // Set by the editor side (recording lives in an editor-only assembly).
        public static Action StartRecording;
        public static Action StopRecording;
        public static Action Finished;

        private const float MaxLevelSeconds = 75f;
        private const float RecordFps = 30f;

        private class Tap { public float t, x, y; }
        private class Segment
        {
            public string name; public int level; public float start, playStart, end; public string result;
            public List<Tap> taps = new List<Tap>();
            public List<Power> powers = new List<Power>();
        }
        private class Power { public float t; public string kind; }

        private readonly List<Segment> segments = new List<Segment>();
        private int recordStartFrame;
        private string outDir;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Boot()
        {
            if (!SessionState.GetBool(ActiveKey, false)) return;
            GameObject go = new GameObject("[TrailerAutoPlayer]");
            DontDestroyOnLoad(go);
            go.AddComponent<TrailerAutoPlayer>();
        }

        // Video time of the current frame (the recorder runs the game at a fixed 30 fps).
        private float Now => (Time.frameCount - recordStartFrame) / RecordFps;

        // Cloud sync must stay out of a trailer run: it would upload the bot's progress, or pull
        // the cloud copy over the local save and stop Play mode.
        private static void StopCloudSync()
        {
            CloudSaveSync sync = FindAnyObjectByType<CloudSaveSync>();
            if (sync != null) Destroy(sync.gameObject);
        }

        private void Update()
        {
            StopCloudSync();
            HideLevelLabels();
        }

        // The trailer tells a story, not level numbers: every "LEVEL n" text (the HUD pill, the
        // win screen) is hidden while recording, with the pill it sits on.
        private static void HideLevelLabels()
        {
            if (SceneManager.GetActiveScene().name != "Game") return;
            foreach (TMPro.TMP_Text t in FindObjectsByType<TMPro.TMP_Text>(FindObjectsSortMode.None))
            {
                if (!t.enabled || string.IsNullOrEmpty(t.text)) continue;
                string txt = t.text.Trim();
                if (!txt.StartsWith("LEVEL", StringComparison.OrdinalIgnoreCase) || txt.Length > 12) continue;
                t.enabled = false;
                Transform parent = t.transform.parent;
                if (parent != null && parent.childCount <= 2)
                {
                    UnityEngine.UI.Image pill = parent.GetComponent<UnityEngine.UI.Image>();
                    if (pill != null) pill.enabled = false;
                }
            }
        }

        private IEnumerator Start()
        {
            StopCloudSync();
            outDir = SessionState.GetString(OutKey, "Trailer/raw");
            List<int> levels = new List<int>();
            foreach (string s in SessionState.GetString(LevelsKey, "1,4,9").Split(','))
                if (int.TryParse(s.Trim(), out int n)) levels.Add(n - 1);   // 1-based in, 0-based index

            // let the game boot past Init / loading
            float wait = 0;
            while (wait < 60f && IsBootScene(SceneManager.GetActiveScene().name)) { wait += Time.unscaledDeltaTime; yield return null; }
            yield return new WaitForSecondsRealtime(1.5f);

            LivesManager.RefillLives();

            recordStartFrame = Time.frameCount;
            StartRecording?.Invoke();
            yield return null;

            string script = SessionState.GetString(ScriptKey, "");
            if (!string.IsNullOrEmpty(script))
            {
                yield return RunScript(script);
                StopRecording?.Invoke();
                WriteMarkers();
                Debug.Log("[Trailer] Done: " + segments.Count + " segments.");
                Finished?.Invoke();
                yield break;
            }

            // B-roll: the world map
            Segment map = new Segment { name = "worldmap", level = -1, start = Now };
            segments.Add(map);
            EnhancedLoadingScreen.LoadViaLoadingScreen("WorldMap");
            yield return WaitForScene("WorldMap", 30f);
            map.playStart = Now;
            yield return new WaitForSeconds(6f);
            map.end = Now; map.result = "broll";

            int total = TotalLevels();
            foreach (int index in levels)
            {
                int i = total > 0 ? Mathf.Clamp(index, 0, total - 1) : index;
                // a lost try stays on tape as level_N_fail<k> (handy for a close call); retry up to 3 times
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    yield return PlayLevel(i);
                    Segment last = segments[segments.Count - 1];
                    if (last.result == "win" || last.result == "not_started" || attempt == 3) break;
                    last.name += "_fail" + (attempt + 1);
                }
            }

            StopRecording?.Invoke();
            WriteMarkers();
            Debug.Log("[Trailer] Done: " + segments.Count + " segments.");
            Finished?.Invoke();
        }

        private static bool IsBootScene(string name) => name == "Init" || name == "loading" || string.IsNullOrEmpty(name);

        private IEnumerator WaitForScene(string scene, float timeout)
        {
            float w = 0;
            while (w < timeout && SceneManager.GetActiveScene().name != scene) { w += Time.unscaledDeltaTime; yield return null; }
            yield return new WaitForSeconds(0.5f);
        }

        private static int TotalLevels()
        {
            LevelController lc = FindAnyObjectByType<LevelController>();
            return lc != null ? lc.GetTotalLevels() : 0;
        }

        // ---------------------------------------------------------------- story script

        private const string ContinentPref = "CC_WorldMap_SelectedContinent";
        private const string CountryPref = "CC_CountryMap_SelectedCountry";
        private const string FromWorldMapPref = "CC_CountryMap_LaunchedFromWorldMap";

        /// <summary>
        /// Steps (1-based levels, 0-based countries / continents):
        ///   worldmap:C        the world map on continent C, 6 s
        ///   countrymap:C      the country map of continent C, 6 s
        ///   unlock:K          completes every level before country K (no footage)
        ///   level:N[:power]   plays level N to the end (one retry); power = hint/shuffle/undo/extra
        ///   peek:N[:power]    plays level N for 11 s only (a busy board, for montages)
        ///   complete:K        the "Country Completed!" panel of country K, 6 s
        /// </summary>
        private IEnumerator RunScript(string script)
        {
            int index = 0;
            foreach (string raw in script.Split(';'))
            {
                string[] a = raw.Trim().Split(':');
                if (a.Length < 2 || !int.TryParse(a[1], out int n)) continue;
                string power = a.Length > 2 ? a[2] : null;
                index++;
                switch (a[0])
                {
                    case "worldmap":
                        PlayerPrefs.SetInt(ContinentPref, n);
                        yield return Broll("WorldMap", "worldmap_" + n + "_" + index);
                        break;
                    case "countrymap":
                        PlayerPrefs.SetInt(ContinentPref, n);
                        PlayerPrefs.SetInt(CountryPref, WorldCatalog.GlobalCountry(n, 0));
                        PlayerPrefs.SetInt(FromWorldMapPref, 1);
                        yield return Broll("CountryMap", "countrymap_" + n + "_" + index);
                        break;
                    case "unlock":
                        int until = WorldCatalog.FirstLevelOfCountry(n);
                        for (int i = 0; i < until; i++)
                            if (!LevelController.IsLevelCompleted(i)) LevelController.MarkLevelCompleted(i, 3);
                        SaveController.MarkAsSaveIsRequired();
                        SaveController.Save(true);
                        Debug.Log("[Trailer] Unlocked up to country " + n);
                        break;
                    case "level":
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            yield return PlayLevel(n - 1, power, MaxLevelSeconds);
                            Segment last = segments[segments.Count - 1];
                            if (last.result == "win" || last.result == "not_started" || attempt == 1) break;
                            last.name += "_fail" + (attempt + 1);
                        }
                        break;
                    case "peek":
                        yield return PlayLevel(n - 1, power, 11f);
                        break;
                    case "complete":
                        Segment c = new Segment { name = "complete_" + n, level = -1, start = Now, playStart = Now };
                        segments.Add(c);
                        CountryCompletePanel.Show(n, CountryCompletePanel.Hide, CountryCompletePanel.Hide);
                        yield return new WaitForSeconds(6f);
                        CountryCompletePanel.Hide();
                        c.end = Now; c.result = "broll";
                        break;
                }
            }
        }

        private IEnumerator Broll(string scene, string name)
        {
            Segment seg = new Segment { name = name, level = -1, start = Now };
            segments.Add(seg);
            EnhancedLoadingScreen.LoadViaLoadingScreen(scene);
            yield return WaitForScene(scene, 30f);
            yield return new WaitForSeconds(0.5f);
            seg.playStart = Now;
            yield return new WaitForSeconds(6f);
            seg.end = Now; seg.result = "broll";
        }

        private IEnumerator PlayLevel(int levelIndex) => PlayLevel(levelIndex, null, MaxLevelSeconds);

        private IEnumerator PlayLevel(int levelIndex, string showcaseOverride, float maxSeconds)
        {
            Segment seg = new Segment { name = "level_" + (levelIndex + 1), level = levelIndex + 1, start = Now };
            segments.Add(seg);

            LivesManager.RefillLives();
            LevelSave save = SaveController.GetSaveObject<LevelSave>("level");
            save.selectedLevelIndex = levelIndex;
            save.isPlayingFromLevelSelection = true;
            save.ReplayingLevelAgain = true;
            SaveController.MarkAsSaveIsRequired();
            SaveController.Save(true);

            EnhancedLoadingScreen.LoadViaLoadingScreen("Game");

            float w = 0;
            while (w < 40f && !LevelReady()) { w += Time.unscaledDeltaTime; yield return null; }
            if (!LevelReady())
            {
                Debug.LogWarning("[Trailer] Level " + (levelIndex + 1) + " did not start.");
                seg.end = Now; seg.result = "not_started";
                yield break;
            }

            // a level loaded after the first may still be the previous board in the scene: one beat,
            // and close the "new power-up" / chef-level popups a player would tap away
            yield return new WaitForSeconds(0.6f);
            for (int k = 0; k < 10 && AnyPopupOpen(); k++)
            {
                ClosePopups();
                yield return new WaitForSeconds(0.4f);
            }
            yield return new WaitForSeconds(0.4f);
            seg.playStart = Now;
            StockPowerUps();
            string showcase = showcaseOverride ?? ShowcaseFor(levelIndex + 1);
            bool showcaseDone = string.IsNullOrEmpty(showcase);
            HashSet<string> usedThisLevel = new HashSet<string>();

            float startTime = Time.time;
            while (GameController.IsGameActive && Time.time - startTime < maxSeconds)
            {
                if (AnyPopupOpen()) { ClosePopups(); yield return new WaitForSeconds(0.3f); continue; }

                // the power-up this level shows off, a few taps in (undo right after a tap)
                if (!showcaseDone && seg.taps.Count >= (maxSeconds < 20f ? 4 : 7) && PowerReady(showcase))
                {
                    showcaseDone = true;
                    usedThisLevel.Add(showcase);
                    yield return PressPower(showcase, seg);
                    continue;
                }

                BaseCharacterBehavior pick = ChooseMove();

                // tray nearly full and nothing an order needs: a player reaches for a power-up
                int freeNow = LevelController.Dock.Capacity - LevelController.Dock.OccupiedCount;
                if ((pick == null || !lastPickWanted) && freeNow <= 2 && LevelController.SubmitIsAllowed())
                {
                    string rescue = null;
                    foreach (string k in new[] { "extra", "hint", "shuffle" })
                        if (!usedThisLevel.Contains(k) && PowerReady(k)) { rescue = k; break; }
                    if (rescue != null)
                    {
                        usedThisLevel.Add(rescue);
                        yield return PressPower(rescue, seg);
                        continue;
                    }
                }

                if (pick != null)
                {
                    Vector3 v = Camera.main != null ? Camera.main.WorldToViewportPoint(pick.transform.position) : new Vector3(0.5f, 0.5f, 0);
                    seg.taps.Add(new Tap { t = Now, x = v.x, y = 1f - v.y });
                    pick.OnObjectClicked();

                    // a player's rhythm: quick taps, now and then a short look at the board
                    float gap = UnityEngine.Random.Range(0.38f, 0.62f);
                    if (UnityEngine.Random.value < 0.12f) gap += UnityEngine.Random.Range(0.3f, 0.6f);
                    yield return new WaitForSeconds(gap);
                }
                else
                {
                    yield return new WaitForSeconds(0.15f);
                }
            }

            seg.result = GameController.IsGameActive ? "timeout" : (LevelController.Dock != null && LevelController.Dock.IsFilled ? "lose" : "win");
            seg.end = Now;
            // keep the win (or lose) screen on tape (a peek just moves on)
            yield return new WaitForSeconds(seg.result == "timeout" ? 0.2f : 4.5f);
            seg.end = Now;
            Debug.Log("[Trailer] Level " + (levelIndex + 1) + ": " + seg.result + " in " + (seg.end - seg.playStart).ToString("0.0") + "s, " + seg.taps.Count + " taps.");
        }

        // ---------------------------------------------------------------- power-ups

        private bool lastPickWanted;

        private static string ShowcaseFor(int level)
        {
            foreach (string pair in SessionState.GetString(ShowcaseKey, "").Split(','))
            {
                string[] kv = pair.Split(':');
                if (kv.Length == 2 && int.TryParse(kv[0].Trim(), out int l) && l == level) return kv[1].Trim();
            }
            return null;
        }

        private static string KindOf(PUSettings settings)
        {
            if (settings is PUHintSettings) return "hint";
            if (settings is PUShuffleSettings) return "shuffle";
            if (settings is PUUndoSettings) return "undo";
            if (settings is PUExtraSlotSettings) return "extra";
            return null;
        }

        private static PUUIBehavior PowerButton(string kind)
        {
            PUUIController ui = PUController.PowerUpsUIController;
            if (ui == null || ui.UIBehaviors == null) return null;
            foreach (PUUIBehavior b in ui.UIBehaviors)
                if (b != null && b.Settings != null && KindOf(b.Settings) == kind) return b;
            return null;
        }

        /// <summary>Three of each, so the buttons show stock (the save is put back afterwards).</summary>
        private static void StockPowerUps()
        {
            PUUIController ui = PUController.PowerUpsUIController;
            if (ui == null || ui.UIBehaviors == null) return;
            foreach (PUUIBehavior b in ui.UIBehaviors)
            {
                if (b == null || b.Settings == null) continue;
                PUController.SetPowerUpAmount(b.Settings.Type, 3);
                b.Redraw();
            }
        }

        private static bool PowerReady(string kind)
        {
            PUUIBehavior b = PowerButton(kind);
            if (b == null || !b.gameObject.activeInHierarchy || b.Behavior == null || b.Behavior.IsBusy) return false;
            if (kind == "undo") return DockBehavior.LastPickedObject != null && !DockBehavior.LastPickedObject.IsMovementActive;
            if (kind == "extra") return !DockBehavior.HasExtraSlot;
            return true;
        }

        /// <summary>The hand goes to the power-up button and taps it; the use is logged for a caption.</summary>
        private IEnumerator PressPower(string kind, Segment seg)
        {
            yield return new WaitForSeconds(0.35f);
            PUUIBehavior b = PowerButton(kind);
            if (b == null) yield break;

            Vector2 pos = new Vector2(0.5f, 0.9f);
            RectTransform rt = b.transform as RectTransform;
            Canvas canvas = b.GetComponentInParent<Canvas>();
            if (rt != null && canvas != null)
            {
                Camera cam = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                Vector2 sp = RectTransformUtility.WorldToScreenPoint(cam, rt.position);
                pos = new Vector2(sp.x / Screen.width, 1f - sp.y / Screen.height);
            }
            seg.taps.Add(new Tap { t = Now, x = pos.x, y = pos.y });
            seg.powers.Add(new Power { t = Now, kind = kind });
            b.OnButtonClicked();
            Debug.Log("[Trailer] Power-up " + kind + " at " + Now.ToString("0.0") + "s");
            // let the effect play before the next tap
            yield return new WaitForSeconds(kind == "undo" ? 1.0f : 1.4f);
        }

        private static readonly FieldInfo PopupInstance = typeof(ProgressPopup).GetField("instance", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly MethodInfo PopupFinish = typeof(ProgressPopup).GetMethod("Finish", BindingFlags.NonPublic | BindingFlags.Instance);

        private static bool AnyPopupOpen() => ProgressPopup.IsOpen || PowerUpOfferPopup.IsOpen;

        private static void ClosePopups()
        {
            if (PowerUpOfferPopup.IsOpen) PowerUpOfferPopup.Hide();
            if (ProgressPopup.IsOpen && PopupInstance != null && PopupFinish != null)
            {
                object popup = PopupInstance.GetValue(null);
                if (popup != null) PopupFinish.Invoke(popup, new object[] { true });
            }
        }

        private static bool LevelReady()
        {
            return SceneManager.GetActiveScene().name == "Game" && GameController.IsGameActive &&
                   LevelController.Elements != null && LevelController.Elements.Count > 0;
        }

        // ---------------------------------------------------------------- move choice

        private static readonly FieldInfo FlyingField = typeof(LevelController).GetField("flyingToDock", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly FieldInfo QueueField = typeof(EnvironmentBehavior).GetField("busTypeQueue", BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>Orders in the order they will be served: the customer at the counter first.</summary>
        private static List<KeyValuePair<LevelElement.Type, int>> Orders()
        {
            var orders = new List<KeyValuePair<LevelElement.Type, int>>();
            BusBehavior collecting = EnvironmentBehavior.CollectingBus;
            if (collecting != null) orders.Add(new KeyValuePair<LevelElement.Type, int>(collecting.Type, Mathf.Max(0, 3 - collecting.PassengersCount)));
            BusBehavior waiting = EnvironmentBehavior.WaitingBus;
            if (waiting != null && waiting != collecting) orders.Add(new KeyValuePair<LevelElement.Type, int>(waiting.Type, 3));
            if (QueueField != null && QueueField.GetValue(null) is List<LevelElement.Type> queue)
                foreach (LevelElement.Type t in queue) orders.Add(new KeyValuePair<LevelElement.Type, int>(t, 3));
            return orders;
        }

        private BaseCharacterBehavior ChooseMove()
        {
            if (!LevelController.SubmitIsAllowed()) return null;
            IReadOnlyList<LevelElementBehavior> elements = LevelController.Elements;
            if (elements == null) return null;

            List<BaseCharacterBehavior> candidates = new List<BaseCharacterBehavior>();
            for (int i = 0; i < elements.Count; i++)
            {
                LevelElementBehavior e = elements[i];
                if (e == null || !e.gameObject.activeInHierarchy || e.IsSubmitted || !e.IsHighlighted) continue;
                if (!(e is BaseCharacterBehavior b) || b.IsMovementActive) continue;
                if (!LevelElement.IsCharacterElement(e.LevelElement.ElementType)) continue;
                if (!MapUtils.ValidatePos(e.ElementPosition)) continue;
                candidates.Add(b);
            }
            if (candidates.Count == 0) return null;

            // what is still needed per order, after the dishes on the tray and in the air
            HashSet<BaseCharacterBehavior> flying = FlyingField?.GetValue(null) as HashSet<BaseCharacterBehavior>;
            int flyingCount = 0;
            Dictionary<LevelElement.Type, int> supply = new Dictionary<LevelElement.Type, int>();
            foreach (SlotBehavior slot in DockBehavior.Slots)
                if (slot.IsOccupied && slot.SlotCase.Behavior != null) Add(supply, slot.SlotCase.Behavior.LevelElement.ElementType, 1);
            if (flying != null)
                foreach (BaseCharacterBehavior f in flying)
                    if (f != null && f.gameObject.activeInHierarchy) { Add(supply, f.LevelElement.ElementType, 1); flyingCount++; }

            List<KeyValuePair<LevelElement.Type, int>> orders = Orders();
            int freeSlots = LevelController.Dock.Capacity - LevelController.Dock.OccupiedCount;
            Dictionary<LevelElement.Type, float> want = new Dictionary<LevelElement.Type, float>();
            for (int k = 0; k < orders.Count; k++)
            {
                LevelElement.Type t = orders[k].Key;
                int need = orders[k].Value;
                int have = supply.TryGetValue(t, out int h) ? h : 0;
                int used = Mathf.Min(have, need);
                supply[t] = have - used;
                // only the next three customers matter; later ones would just clog the tray
                // the next customer only while the tray has room, the one after only when it is roomy
                bool roomFor = k == 0 || (k == 1 && freeSlots - flyingCount >= 3) || (k == 2 && freeSlots - flyingCount >= 5);
                if (need - used > 0 && !want.ContainsKey(t) && roomFor) want[t] = 100f - k * 30f;
            }

            int free = LevelController.Dock.Capacity - LevelController.Dock.OccupiedCount - flyingCount;

            ElementTypeMap map = LevelController.LevelMap;
            HashSet<ElementPosition> before = new HashSet<ElementPosition>(MapUtils.GetAvailableElementsNew(map));

            lastPickWanted = false;
            BaseCharacterBehavior best = null;
            float bestScore = float.MinValue;
            foreach (BaseCharacterBehavior c in candidates)
            {
                LevelElement.Type type = c.LevelElement.ElementType;
                float score = want.TryGetValue(type, out float w) ? w : -30f;
                // a dish whose kind already waits on the tray groups up instead of opening a new kind
                if (!want.ContainsKey(type) && supply.TryGetValue(type, out int left) && left > 0) score += 18f;

                // what taking this dish opens up
                ElementTypeMap copy = Copy(map);
                copy[c.ElementPosition] = LevelElement.Type.Empty;
                foreach (ElementPosition p in MapUtils.GetAvailableElementsNew(copy))
                {
                    if (before.Contains(p)) continue;
                    if (want.TryGetValue(copy[p], out float wv)) score += wv * 0.25f;
                    else score += 2f;
                }

                // with the tray almost full only an order dish is safe
                if (!want.ContainsKey(type) && free <= 3) score -= 60f;

                score += UnityEngine.Random.Range(0f, 4f);
                if (score > bestScore) { bestScore = score; best = c; lastPickWanted = want.ContainsKey(type); }
            }
            return best;
        }

        private static void Add(Dictionary<LevelElement.Type, int> d, LevelElement.Type t, int n) => d[t] = (d.TryGetValue(t, out int v) ? v : 0) + n;

        private static ElementTypeMap Copy(ElementTypeMap src)
        {
            ElementTypeMap m = new ElementTypeMap(src.Width, src.Height);
            for (int x = 0; x < src.Width; x++)
                for (int y = 0; y < src.Height; y++)
                    m[x, y] = src[x, y];
            return m;
        }

        // ---------------------------------------------------------------- markers

        private void WriteMarkers()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\n  \"fps\": ").Append(RecordFps).Append(",\n  \"segments\": [\n");
            for (int i = 0; i < segments.Count; i++)
            {
                Segment s = segments[i];
                sb.Append("    {\"name\": \"").Append(s.name).Append("\", \"level\": ").Append(s.level)
                  .Append(", \"start\": ").Append(F(s.start)).Append(", \"playStart\": ").Append(F(s.playStart))
                  .Append(", \"end\": ").Append(F(s.end)).Append(", \"result\": \"").Append(s.result).Append("\", \"taps\": [");
                for (int j = 0; j < s.taps.Count; j++)
                {
                    Tap t = s.taps[j];
                    if (j > 0) sb.Append(", ");
                    sb.Append("[").Append(F(t.t)).Append(", ").Append(F(t.x)).Append(", ").Append(F(t.y)).Append("]");
                }
                sb.Append("], \"powers\": [");
                for (int j = 0; j < s.powers.Count; j++)
                {
                    if (j > 0) sb.Append(", ");
                    sb.Append("[").Append(F(s.powers[j].t)).Append(", \"").Append(s.powers[j].kind).Append("\"]");
                }
                sb.Append("]}").Append(i < segments.Count - 1 ? ",\n" : "\n");
            }
            sb.Append("  ]\n}\n");
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "markers.json"), sb.ToString());
        }

        private static string F(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }
}
#endif
