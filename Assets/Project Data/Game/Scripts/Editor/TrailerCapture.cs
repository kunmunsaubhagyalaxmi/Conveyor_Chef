// Records trailer footage: plays chosen levels with TrailerAutoPlayer while Unity Recorder
// captures the Game view (1080x1920, 30 fps) into Trailer/raw/gameplay.mp4, plus
// Trailer/raw/markers.json. The player's save is backed up first and put back afterwards.
//
// Menu: Tools > Trailer > Record Gameplay Clips
// Command line (Unity opens, records, quits):
//   Unity.exe -projectPath <project> -executeMethod ConveyorChef.Trailer.TrailerCapture.Run
//             [-trailerLevels 2,5,10,18,30,45] [-trailerOut D:/path/raw]
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ConveyorChef.Trailer
{
    [InitializeOnLoad]
    public static class TrailerCapture
    {
        private const string InitScene = "Assets/Project Data/Game/Scenes/Init.unity";
        private const string DefaultLevels = "2,5,10,14,18,24,30";
        // which power-up each level shows off on camera
        private const string DefaultShowcase = "10:hint,14:shuffle,18:undo,24:extra,30:shuffle";

        // The chef's journey (TrailerAutoPlayer.RunScript): China -> Japan -> India -> the rest of
        // Asia -> North America -> Europe -> Africa, on each country's busiest boards (most dishes
        // and kinds), with every power-up used on camera. Countries/continents are 0-based, levels 1-based.
        private const string DefaultStory =
            "worldmap:0;countrymap:0;" +
            "level:3;peek:25:hint;complete:0;" +                 // China: first orders, a full board
            "unlock:1;countrymap:0;level:35;peek:60:shuffle;complete:1;" +   // Japan unlocked
            "unlock:2;peek:80:undo;peek:115:extra;peek:140;complete:4;" +    // India, Korea, Thailand
            "unlock:5;worldmap:1;peek:165;peek:200;" +           // North America: USA, Mexico
            "unlock:15;worldmap:3;peek:475:extra;peek:505;peek:533;" +       // Europe: Italy, France, Spain
            "unlock:20;peek:625";                                // Africa: Morocco
        private const string QuitKey = "Trailer.QuitWhenDone";
        private const string RestoreKey = "Trailer.RestoreSave";

        private static RecorderController controller;

        static TrailerCapture()
        {
            TrailerAutoPlayer.StartRecording = StartRecording;
            TrailerAutoPlayer.StopRecording = StopRecording;
            TrailerAutoPlayer.Finished = OnFinished;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            if (!string.IsNullOrEmpty(SessionState.GetString(PendingKey, "")))
                EditorApplication.update += StartWhenIdle;
        }

        private static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);
        private static string SavePath => Path.Combine(Application.persistentDataPath, "save");
        private static string BackupPath => SavePath + ".trailer-backup";
        // the editor keeps PlayerPrefs in the registry under company / product
        private static string PrefsKey => @"HKCU\Software\Unity\UnityEditor\" + PlayerSettings.companyName + @"\" + PlayerSettings.productName;
        private static string PrefsBackup => Path.Combine(Application.persistentDataPath, "playerprefs.trailer-backup.reg");

        private static void Reg(string args)
        {
            var info = new System.Diagnostics.ProcessStartInfo("reg", args) { CreateNoWindow = true, UseShellExecute = false };
            using (var proc = System.Diagnostics.Process.Start(info)) proc.WaitForExit(15000);
        }

        [MenuItem("Tools/Trailer/Record Gameplay Clips")]
        public static void RecordFromMenu() => BeginWithShowcase(DefaultLevels, Path.Combine(ProjectRoot, "Trailer", "raw"), false);

        private static void BeginWithShowcase(string levels, string output, bool quit)
        {
            SessionState.SetString(TrailerAutoPlayer.ShowcaseKey, DefaultShowcase);
            SessionState.SetString(TrailerAutoPlayer.ScriptKey, DefaultStory);
            Begin(levels, output, quit);
        }

        public static void Run()
        {
            // Unity may reload scripts after opening (which drops delayCall), so the request is
            // kept in SessionState and started once the editor is idle.
            SessionState.SetString(TrailerAutoPlayer.ShowcaseKey, Arg("-trailerShowcase") ?? DefaultShowcase);
            // -trailerScript story|none|"<steps>": the journey by default, "none" = the level list
            string story = Arg("-trailerScript") ?? "story";
            SessionState.SetString(TrailerAutoPlayer.ScriptKey, story == "story" ? DefaultStory : story == "none" ? "" : story);
            SessionState.SetString(PendingKey, (Arg("-trailerLevels") ?? DefaultLevels) + "|" +
                                               (Arg("-trailerOut") ?? Path.Combine(ProjectRoot, "Trailer", "raw")));
            EditorApplication.update -= StartWhenIdle;
            EditorApplication.update += StartWhenIdle;
        }

        private const string PendingKey = "Trailer.Pending";
        private static double idleSince = -1;

        private static void StartWhenIdle()
        {
            string pending = SessionState.GetString(PendingKey, "");
            if (string.IsNullOrEmpty(pending)) { EditorApplication.update -= StartWhenIdle; return; }
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                idleSince = -1;
                return;
            }
            if (idleSince < 0) idleSince = EditorApplication.timeSinceStartup;
            if (EditorApplication.timeSinceStartup - idleSince < 5) return;   // settled for 5 s

            EditorApplication.update -= StartWhenIdle;
            SessionState.EraseString(PendingKey);
            string[] parts = pending.Split('|');
            Begin(parts[0], parts[1], true);
        }

        private static string Arg(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }

        private static void Begin(string levels, string output, bool quitWhenDone)
        {
            if (EditorApplication.isPlaying) { Debug.LogWarning("[Trailer] Stop Play mode first."); return; }

            Directory.CreateDirectory(output);
            if (File.Exists(SavePath)) File.Copy(SavePath, BackupPath, true);
            Reg("export \"" + PrefsKey + "\" \"" + PrefsBackup + "\" /y");
            SessionState.SetBool(RestoreKey, true);

            SessionState.SetBool(TrailerAutoPlayer.ActiveKey, true);
            SessionState.SetString(TrailerAutoPlayer.LevelsKey, levels);
            SessionState.SetString(TrailerAutoPlayer.OutKey, output);
            SessionState.SetBool(QuitKey, quitWhenDone);

            EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(InitScene);
            Debug.Log("[Trailer] Recording levels " + levels + " to " + output);
            EditorApplication.EnterPlaymode();
        }

        private static void StartRecording()
        {
            string output = SessionState.GetString(TrailerAutoPlayer.OutKey, "Trailer/raw");

            RecorderControllerSettings settings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
            MovieRecorderSettings movie = ScriptableObject.CreateInstance<MovieRecorderSettings>();
            movie.name = "Trailer Gameplay";
            movie.Enabled = true;
            movie.EncoderSettings = new CoreEncoderSettings
            {
                Codec = CoreEncoderSettings.OutputCodec.MP4,
                EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.High,
            };
            movie.ImageInputSettings = new GameViewInputSettings { OutputWidth = 1080, OutputHeight = 1920 };
            movie.CaptureAudio = true;
            movie.OutputFile = Path.Combine(output, "gameplay");   // .mp4 is added

            settings.AddRecorderSettings(movie);
            settings.SetRecordModeToManual();
            settings.FrameRate = 30;
            settings.CapFrameRate = true;

            controller = new RecorderController(settings);
            controller.PrepareRecording();
            controller.StartRecording();
            Debug.Log("[Trailer] Recording started.");
        }

        private static void StopRecording()
        {
            if (controller != null && controller.IsRecording()) controller.StopRecording();
            controller = null;
            Debug.Log("[Trailer] Recording stopped.");
        }

        private static void OnFinished()
        {
            SessionState.SetBool(TrailerAutoPlayer.ActiveKey, false);
            EditorApplication.delayCall += EditorApplication.ExitPlaymode;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode)
            {
                StopRecording();
                SessionState.SetBool(TrailerAutoPlayer.ActiveKey, false);
            }

            if (change != PlayModeStateChange.EnteredEditMode || !SessionState.GetBool(RestoreKey, false)) return;

            SessionState.SetBool(RestoreKey, false);
            EditorSceneManager.playModeStartScene = null;
            if (File.Exists(BackupPath))
            {
                File.Copy(BackupPath, SavePath, true);
                File.Delete(BackupPath);
                Debug.Log("[Trailer] Save restored.");
            }
            if (File.Exists(PrefsBackup))
            {
                // the run's PlayerPrefs go, the player's come back
                Reg("delete \"" + PrefsKey + "\" /f");
                Reg("import \"" + PrefsBackup + "\"");
                File.Delete(PrefsBackup);
                Debug.Log("[Trailer] PlayerPrefs restored.");
            }

            if (SessionState.GetBool(QuitKey, false))
            {
                SessionState.SetBool(QuitKey, false);
                EditorApplication.Exit(0);
            }
        }
    }
}
