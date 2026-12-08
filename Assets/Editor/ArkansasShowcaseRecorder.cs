using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MoSim.Showcase;
using UnityEditor;
using UnityEditor.Recorder;
using UnityEditor.Recorder.Encoder;
using UnityEditor.Recorder.Input;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoSim.EditorTools
{
    [InitializeOnLoad]
    public static class ArkansasShowcaseRecorder
    {
        private const string PendingKey = "MoSim.ArkansasShowcase.Pending";
        private const string RebuiltScenePath = "Assets/Scenes/Rebuilt/Rebuilt.unity";
        private const string ModDir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/";
        private const string ObsidianPrefabPath = ModDir + "Obsidian/Obsidian.prefab";
        private const string BombSquadPrefabPath = ModDir + "BombSquad/BombSquad.prefab";
        private const string BreakawayPrefabPath = ModDir + "Breakaway/Breakaway.prefab";
        private const string FuelPrefabPath = "Assets/Prefabs/Games/Rebuilt/Fuel.prefab";
        private const string FontPath = "Assets/Imports/UI/Fonts/Kardust TS Condensed Bold Italic SDF.asset";
        private const string LogoPath = "Assets/Imports/UI/Images/MoSimulatorLogo.png";
        private const string BeamShaderPath = "Assets/Scripts/Showcase/ShowcaseLightBeam.shader";
        private const string OverlayUIShaderPath = "Assets/Scripts/Showcase/ShowcaseOverlayUI.shader";
        private const string UnpremultiplyShaderPath = "Assets/Scripts/Showcase/ShowcaseUnpremultiply.shader";
        // The overlay (title, name cards, letterbox bars, fades, flash, end card) is recorded to a file of its own,
        // <name>_Overlay.mov (ProRes 4444 with transparency), and the video is the picture without it; the Resolve
        // timeline stacks the two. Set to false to bake the overlay into the video as before.
        private const bool SeparateOverlays = true;
        // The edit is cut to this track's beat grid (90 BPM, drop at 10.07s). Set to false to record without music.
        private const bool IncludeMusic = true;
        private const string MusicPath = "Assets/Universe Sounds Free Pack/Music/Battle Music.mp3";
        // Drop a song (mp3/wav/ogg) into this folder and it is used instead of Battle Music.
        private const string CustomMusicFolder = "Assets/Showcase/Music";
        // The second edit, cut to Vivaldi's "Winter" (guitar version): its track lives in its own folder.
        private const string VivaldiMusicFolder = "Assets/Showcase/MusicVivaldi";
        private const string TrackKey = "MoSim.ArkansasShowcase.Track";
        private const string ModeKey = "MoSim.ArkansasShowcase.Mode";
        private const string SegmentKey = "MoSim.ArkansasShowcase.Segment";
        private const string TakeTeamKey = "MoSim.ArkansasShowcase.TakeTeam";
        private const string FieldCentricKey = "MoSim.ArkansasShowcase.FieldCentric";
        private const string TakeCamKey = "MoSim.ArkansasShowcase.TakeCam";
        private const string OnlyMineKey = "MoSim.ArkansasShowcase.OnlyMine";
        // Driven takes, one folder per cut: <segment>_<team>.json (the take before it is kept as .prev.json).
        public const string TakesRoot = "Assets/Showcase/Takes";

        private static AudioClip LoadMusic(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
            {
                foreach (string guid in AssetDatabase.FindAssets("t:AudioClip", new[] { folder }))
                {
                    var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(AssetDatabase.GUIDToAssetPath(guid));
                    if (clip != null)
                    {
                        Debug.Log($"[ArkansasShowcase] Music: {AssetDatabase.GetAssetPath(clip)}");
                        return clip;
                    }
                }
            }
            return AssetDatabase.LoadAssetAtPath<AudioClip>(MusicPath);
        }

        private static bool _active;
        private static bool _recordingStarted;
        private static ArkansasShowcaseDirector.Mode _mode;
        public static string LastTakeMessage { get; private set; }
        private static ArkansasShowcaseDirector _director;
        private static RecorderController _recorder;
        private static MovieRecorderSettings _movieSettings, _overlaySettings;
        private static string _outputFileBase;
        private static int _startRenderedFrame;
        private const int RecordFps = 60;

        static ArkansasShowcaseRecorder()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.update += OnUpdate;
        }

        [MenuItem("Tools/Modding/Arkansas/Record Showcase Clip")]
        public static void RunMenu() => Run();

        [MenuItem("Tools/Modding/Arkansas/Record Showcase Clip (Vivaldi Winter)")]
        public static void RunVivaldiMenu() => Run(ArkansasShowcaseDirector.Soundtrack.VivaldiWinter);

        public static string Run() => Run(ArkansasShowcaseDirector.Soundtrack.ThisIsNew);

        public static string Run(ArkansasShowcaseDirector.Soundtrack track) => Launch(track, ArkansasShowcaseDirector.Mode.Record);

        /// <summary>Runs one segment of the cut and records <paramref name="team"/>'s robot driven from your controller.</summary>
        public static string DriveTake(ArkansasShowcaseDirector.Soundtrack track, string segment, int team, bool fieldCentric,
            ArkansasShowcaseDirector.TakeCam camera, bool onlyMine = true)
        {
            SessionState.SetBool(OnlyMineKey, onlyMine);
            SessionState.SetString(SegmentKey, segment);
            SessionState.SetInt(TakeTeamKey, team);
            SessionState.SetBool(FieldCentricKey, fieldCentric);
            SessionState.SetInt(TakeCamKey, (int)camera);
            return Launch(track, ArkansasShowcaseDirector.Mode.DriveTake);
        }

        /// <summary>Runs one segment of the cut with its takes, no recording.</summary>
        public static string PreviewTake(ArkansasShowcaseDirector.Soundtrack track, string segment, ArkansasShowcaseDirector.TakeCam camera)
        {
            SessionState.SetString(SegmentKey, segment);
            SessionState.SetInt(TakeCamKey, (int)camera);
            return Launch(track, ArkansasShowcaseDirector.Mode.PreviewTake);
        }

        private static string Launch(ArkansasShowcaseDirector.Soundtrack track, ArkansasShowcaseDirector.Mode mode)
        {
            if (EditorApplication.isPlaying)
                return "Already in Play Mode; stop Play Mode first.";

            var activeScene = SceneManager.GetActiveScene();
            if (activeScene.path != RebuiltScenePath)
            {
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                    return "Cancelled by user.";
                EditorSceneManager.OpenScene(RebuiltScenePath);
            }

            if (mode == ArkansasShowcaseDirector.Mode.Record)
            {
                // The recorder can't overwrite a video another program has open (Resolve, a player), and only says
                // so in the Console once it's running: check first.
                string dir = Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), "Recordings");
                string name = track == ArkansasShowcaseDirector.Soundtrack.VivaldiWinter ? "ArkansasReveal_Vivaldi" : "ArkansasReveal";
                foreach (string ext in new[] { ".mp4", "_Overlay.mov" })
                {
                    string file = Path.Combine(dir, name + ext);
                    if (!File.Exists(file)) continue;
                    try { using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
                    catch (IOException)
                    {
                        string msg = $"{Path.GetFileName(file)} is open in another program (Resolve or a video player). Close it, then record again.";
                        EditorUtility.DisplayDialog("Can't record the reveal", msg, "OK");
                        return msg;
                    }
                }
                SetPlayMaximized();
            }
            SessionState.SetBool(PendingKey, true);
            SessionState.SetInt(TrackKey, (int)track);
            SessionState.SetInt(ModeKey, (int)mode);
            EditorApplication.delayCall += () => { EditorApplication.isPlaying = true; };
            return mode == ArkansasShowcaseDirector.Mode.Record ? "Starting Rebuilt showcase & recording..." : "Starting the segment...";
        }

        // ---------------------------------------------------------------- takes on disk

        public static string TakesFolder(ArkansasShowcaseDirector.Soundtrack track) => $"{TakesRoot}/{track}";

        public static string TakePath(ArkansasShowcaseDirector.Soundtrack track, string segment, int team) =>
            $"{TakesFolder(track)}/{ShowcaseTake.FileName(segment, team)}";

        public static string PrevTakePath(ArkansasShowcaseDirector.Soundtrack track, string segment, int team) =>
            Path.ChangeExtension(TakePath(track, segment, team), ".prev.json");

        public static ShowcaseTake ReadTake(string assetPath)
        {
            string file = Path.Combine(ProjectRoot, assetPath);
            if (!File.Exists(file)) return null;
            try { return JsonUtility.FromJson<ShowcaseTake>(File.ReadAllText(file)); }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArkansasShowcase] Could not read take {assetPath}: {e.Message}");
                return null;
            }
        }

        /// <summary>The takes a run of this cut uses: its own, and the other cut's where it has none.</summary>
        public static Dictionary<string, ShowcaseTake> LoadTakes(ArkansasShowcaseDirector.Soundtrack track)
        {
            var takes = new Dictionary<string, ShowcaseTake>();
            var other = track == ArkansasShowcaseDirector.Soundtrack.VivaldiWinter
                ? ArkansasShowcaseDirector.Soundtrack.ThisIsNew : ArkansasShowcaseDirector.Soundtrack.VivaldiWinter;
            foreach (var t in new[] { track, other })
            {
                foreach (var seg in ArkansasShowcaseDirector.Segments)
                {
                    foreach (int team in seg.teams)
                    {
                        string key = ShowcaseTake.Key(seg.shot.ToString(), team);
                        if (takes.ContainsKey(key)) continue;
                        var take = ReadTake(TakePath(t, seg.shot.ToString(), team));
                        if (take != null && take.Samples != null && take.Samples.Count > 1) takes[key] = take;
                    }
                }
            }
            return takes;
        }

        private static void SaveTake(ShowcaseTake take)
        {
            if (take == null)
            {
                LastTakeMessage = "Nothing was recorded.";
                return;
            }
            var track = (ArkansasShowcaseDirector.Soundtrack)SessionState.GetInt(TrackKey, 0);
            string path = TakePath(track, take.Segment, take.Team);
            string file = Path.Combine(ProjectRoot, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            if (File.Exists(file)) File.Copy(file, Path.Combine(ProjectRoot, PrevTakePath(track, take.Segment, take.Team)), true);
            File.WriteAllText(file, JsonUtility.ToJson(take));
            LastTakeMessage = $"Saved {take.Team} {take.Segment} ({take.Duration:F1}s, {take.Samples.Count} frames) to {path}";
            Debug.Log($"[ArkansasShowcase] {LastTakeMessage}");
            EditorApplication.delayCall += AssetDatabase.Refresh;
        }

        private static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        public static string Status()
        {
            if (!EditorApplication.isPlaying)
                return $"Not playing. Last output: {_outputFileBase}.mp4";
            if (!_active || _director == null)
                return "Playing, showcase not active.";
            if (_mode != ArkansasShowcaseDirector.Mode.Record)
                return $"{_mode} {_director.TakeTeam} {_director.TakeSegment}: {_director.Elapsed:F1}s";
            return $"Playing: ready={_director.IsReady} recording={_recordingStarted} elapsed={_director.Elapsed:F1}s/{_director.DurationSeconds:F1}s finished={_director.IsFinished}";
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetBool(PendingKey, false))
            {
                SessionState.SetBool(PendingKey, false);
                MaximizeNowIfNeeded();
                BeginShowcase();
            }
            else if (state == PlayModeStateChange.EnteredEditMode)
            {
                RestorePlayMaximized();
            }
            else if (state == PlayModeStateChange.ExitingPlayMode)
            {
                if (_active && _mode == ArkansasShowcaseDirector.Mode.DriveTake)
                    LastTakeMessage = "Stopped before the segment ended: that take was thrown away.";
                CleanupRecorder();
                _active = false;
                _recordingStarted = false;
                _director = null;
            }
        }

        private static void BeginShowcase()
        {
            var go = new GameObject("ArkansasShowcaseDirector");
            _director = go.AddComponent<ArkansasShowcaseDirector>();
            _director.ObsidianPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(ObsidianPrefabPath);
            _director.BombSquadPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadPrefabPath);
            _director.BreakawayPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BreakawayPrefabPath);
            _director.FuelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(FuelPrefabPath);
            _director.Font = AssetDatabase.LoadAssetAtPath<TMPro.TMP_FontAsset>(FontPath);
            _director.LogoSprite = AssetDatabase.LoadAssetAtPath<Sprite>(LogoPath);
            _director.BeamShader = AssetDatabase.LoadAssetAtPath<Shader>(BeamShaderPath);
            _director.OverlayUIShader = AssetDatabase.LoadAssetAtPath<Shader>(OverlayUIShaderPath);
            _director.UnpremultiplyShader = AssetDatabase.LoadAssetAtPath<Shader>(UnpremultiplyShaderPath);
            _director.Track = (ArkansasShowcaseDirector.Soundtrack)SessionState.GetInt(TrackKey, 0);
            bool vivaldi = _director.Track == ArkansasShowcaseDirector.Soundtrack.VivaldiWinter;
            if (IncludeMusic) _director.Music = LoadMusic(vivaldi ? VivaldiMusicFolder : CustomMusicFolder);
            _mode = (ArkansasShowcaseDirector.Mode)SessionState.GetInt(ModeKey, 0);
            _director.RunMode = _mode;
            _director.WaitForRecorder = _mode == ArkansasShowcaseDirector.Mode.Record;
            _director.SeparateOverlay = SeparateOverlays && _mode == ArkansasShowcaseDirector.Mode.Record;
            _director.TakeSegment = SessionState.GetString(SegmentKey, "");
            _director.TakeTeam = SessionState.GetInt(TakeTeamKey, 0);
            _director.TakeFieldCentric = SessionState.GetBool(FieldCentricKey, true);
            _director.TakeCamera = (ArkansasShowcaseDirector.TakeCam)SessionState.GetInt(TakeCamKey, 0);
            _director.TakeOnlyMine = SessionState.GetBool(OnlyMineKey, true);
            _director.Takes = LoadTakes(_director.Track);
            if (_director.Takes.Count > 0)
                Debug.Log($"[ArkansasShowcase] Driven takes: {string.Join(", ", _director.Takes.Keys)}");
            _active = true;
            _recordingStarted = false;
        }

        private static void OnUpdate()
        {
            if (!_active || !EditorApplication.isPlaying || _director == null) return;

            if (!_recordingStarted && _director.IsReady)
            {
                if (_mode == ArkansasShowcaseDirector.Mode.Record) StartRecorder();
                _recordingStarted = true;
                _director.RecorderStarted = true;
            }
            else if (_recordingStarted && _director.IsFinished)
            {
                if (_mode == ArkansasShowcaseDirector.Mode.Record) WriteEditTimeline(); // reads the recorder: before it stops
                CleanupRecorder();
                _active = false;
                _recordingStarted = false;
                if (_mode == ArkansasShowcaseDirector.Mode.Record)
                    Debug.Log($"[ArkansasShowcase] Recording complete: {_outputFileBase}.mp4" +
                              (_overlaySettings != null ? $" and the overlay, {_outputFileBase}_Overlay.mov" : ""));
                else if (_mode == ArkansasShowcaseDirector.Mode.DriveTake)
                    SaveTake(_director.CompletedTake);
                EditorApplication.isPlaying = false;
            }
        }

        private static void StartRecorder()
        {
            var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var recordingsDir = Path.Combine(projectRoot, "Recordings");
            Directory.CreateDirectory(recordingsDir);
            _outputFileBase = Path.Combine(recordingsDir,
                _director.Track == ArkansasShowcaseDirector.Soundtrack.VivaldiWinter ? "ArkansasReveal_Vivaldi" : "ArkansasReveal");

            var controllerSettings = ScriptableObject.CreateInstance<RecorderControllerSettings>();
            var movieSettings = ScriptableObject.CreateInstance<MovieRecorderSettings>();
            movieSettings.name = "ArkansasShowcaseMovie";
            movieSettings.Enabled = true;
            movieSettings.EncoderSettings = new CoreEncoderSettings
            {
                Codec = CoreEncoderSettings.OutputCodec.MP4,
                EncodingQuality = CoreEncoderSettings.VideoEncodingQuality.Custom,
                TargetBitRate = 40f // Mbps; the default "High" smears fast fuel and DoF bokeh
            };
            movieSettings.CaptureAudio = true;
            movieSettings.ImageInputSettings = new GameViewInputSettings
            {
                OutputWidth = 1920,
                OutputHeight = 1080
            };
            movieSettings.OutputFile = _outputFileBase;

            controllerSettings.AddRecorderSettings(movieSettings);
            _movieSettings = movieSettings;
            _overlaySettings = null;

            // The overlay alone, from the director's transparent overlay texture, to its own file on the same frames.
            if (_director.OverlayTexture != null)
            {
                var overlaySettings = ScriptableObject.CreateInstance<MovieRecorderSettings>();
                overlaySettings.name = "ArkansasShowcaseOverlay";
                overlaySettings.Enabled = true;
                overlaySettings.EncoderSettings = new ProResEncoderSettings { Format = ProResEncoderSettings.OutputFormat.ProRes4444 };
                overlaySettings.ImageInputSettings = new RenderTextureInputSettings { RenderTexture = _director.OverlayTexture };
                overlaySettings.CaptureAlpha = true; // after ImageInputSettings: it switches the input's transparency on
                overlaySettings.CaptureAudio = false;
                overlaySettings.OutputFile = _outputFileBase + "_Overlay";
                controllerSettings.AddRecorderSettings(overlaySettings);
                _overlaySettings = overlaySettings;
            }
            controllerSettings.SetRecordModeToManual();
            controllerSettings.FrameRate = RecordFps;
            controllerSettings.FrameRatePlayback = FrameRatePlayback.Constant;

            _recorder = new RecorderController(controllerSettings);
            _recorder.PrepareRecording();
            _recorder.StartRecording();
            _startRenderedFrame = Time.renderedFrameCount;
            Debug.Log($"[ArkansasShowcase] Recording started -> {_outputFileBase}.mp4" +
                      (_overlaySettings != null ? $" (overlay -> {_outputFileBase}_Overlay.mov)" : ""));
        }

        // Beside the video: its edit timeline for DaVinci Resolve, one clip per shot (see ArkansasShowcaseTimeline).
        // The director noted the rendered frame each shot started on; the recorder knows the rendered frame it
        // recorded first, so each cut lands on its exact frame of the video.
        private static void WriteEditTimeline()
        {
            try
            {
                const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance |
                                                         System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                // Each recording's session: the rendered frame it recorded first, and how many frames it recorded.
                (int first, int total) Session(RecorderSettings settings)
                {
                    if (settings == null || !(typeof(RecorderController).GetField("m_RecordingSessions", F)?.GetValue(_recorder) is System.Collections.IList sessions))
                        return (-1, -1);
                    var seen = new List<string>();
                    foreach (var session in sessions)
                    {
                        if (!(session is RecordingSession rs) || rs.recorder == null) continue;
                        int f = typeof(RecordingSession).GetField("m_FirstRecordedFrameCount", F)?.GetValue(rs) is int ff ? ff : -1;
                        int n = typeof(Recorder).GetProperty("RecordedFramesCount", F)?.GetValue(rs.recorder) is int nn ? nn : -1;
                        string name = rs.settings != null ? rs.settings.name : "?";
                        seen.Add($"{name}: first {f}, frames {n}");
                        if (rs.settings == settings || name == settings.name) return (f, n);
                    }
                    Debug.LogWarning($"[ArkansasShowcase] No recorder session for {settings.name} ({string.Join("; ", seen)})");
                    return (-1, -1);
                }

                var (first, total) = Session(_movieSettings);
                if (first < 0)
                {
                    first = _startRenderedFrame + 1;
                    Debug.LogWarning("[ArkansasShowcase] Couldn't read the recorder's first frame; the timeline's cuts may be a frame out");
                }
                if (total <= 0) total = Time.renderedFrameCount - first + 1;

                var clips = ArkansasShowcaseTimeline.BuildClips(_director.Cuts, first, total);
                string video = _outputFileBase + ".mp4";
                string title = Path.GetFileName(_outputFileBase);
                ArkansasShowcaseTimeline.Overlay overlay = null;
                if (_overlaySettings != null)
                {
                    var (overlayFirst, overlayTotal) = Session(_overlaySettings);
                    overlay = new ArkansasShowcaseTimeline.Overlay
                    {
                        Path = _outputFileBase + "_Overlay.mov",
                        Offset = overlayFirst >= 0 ? overlayFirst - first : 0, // both start on the same frame, normally 0
                        Frames = overlayTotal > 0 ? overlayTotal : total
                    };
                    if (overlay.Offset != 0)
                        Debug.Log($"[ArkansasShowcase] The overlay started {overlay.Offset} frame(s) after the picture; the timeline allows for it");
                }
                ArkansasShowcaseTimeline.WriteFcpxml(_outputFileBase + ".fcpxml", video, clips, total, RecordFps, AudioSettings.outputSampleRate, title, overlay);
                ArkansasShowcaseTimeline.WriteEdl(_outputFileBase + ".edl", video, clips, RecordFps, title);
                Debug.Log($"[ArkansasShowcase] Edit timeline for DaVinci Resolve ({clips.Count} clips, {total} frames): {_outputFileBase}.fcpxml (and .edl)");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArkansasShowcase] Couldn't write the edit timeline: {e.Message}");
            }
        }

        // ---------------------------------------------------------------- play maximized while recording

        // What each Game view was set to before the recording: "instanceId|how|value;..." (how: behavior,
        // maximizeOnPlay or window). SessionState, because entering Play Mode reloads the scripts.
        private const string MaximizeRestoreKey = "MoSim.ArkansasShowcase.MaximizeRestore";
        private const System.Reflection.BindingFlags AnyInstance = System.Reflection.BindingFlags.Instance |
                                                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        private static readonly Type GameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");

        /// <summary>
        /// Sets every Game view to Play Maximized (the Game view's Play Focused / Play Maximized menu) for the
        /// recording, so Unity fills the window with it when Play Mode starts and puts the layout back when it ends.
        /// What each view was set to is kept and restored by <see cref="RestorePlayMaximized"/>.
        /// </summary>
        private static void SetPlayMaximized()
        {
            if (GameViewType == null) return;
            try
            {
                var views = Resources.FindObjectsOfTypeAll(GameViewType);
                if (views.Length == 0)
                    views = new UnityEngine.Object[] { EditorWindow.GetWindow(GameViewType, false, null, false) };
                var behavior = GameViewProperty("enterPlayModeBehavior");
                var maximizeOnPlay = GameViewProperty("maximizeOnPlay");
                var restore = new List<string>();
                foreach (var view in views)
                {
                    int id = view.GetInstanceID();
                    if (behavior != null && behavior.PropertyType.IsEnum && behavior.CanWrite)
                    {
                        restore.Add($"{id}|behavior|{behavior.GetValue(view)}");
                        behavior.SetValue(view, Enum.Parse(behavior.PropertyType, "PlayMaximized"));
                    }
                    else if (maximizeOnPlay != null && maximizeOnPlay.PropertyType == typeof(bool) && maximizeOnPlay.CanWrite)
                    {
                        restore.Add($"{id}|maximizeOnPlay|{maximizeOnPlay.GetValue(view)}");
                        maximizeOnPlay.SetValue(view, true);
                    }
                    else
                    {
                        restore.Add($"{id}|window|{((EditorWindow)view).maximized}"); // maximized by hand once playing
                    }
                }
                SessionState.SetString(MaximizeRestoreKey, string.Join(";", restore));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ArkansasShowcase] Couldn't set the Game view to Play Maximized: {e.Message}");
            }
        }

        /// <summary>When this Unity has no Play Maximized setting to flip, maximizes the Game view by hand.</summary>
        private static void MaximizeNowIfNeeded()
        {
            foreach (var (view, how, _) in SavedPlayMaximized())
                if (how == "window" && view is EditorWindow window && !window.maximized)
                    window.maximized = true;
        }

        /// <summary>Puts each Game view back to how it was before the recording.</summary>
        private static void RestorePlayMaximized()
        {
            var saved = SavedPlayMaximized();
            SessionState.EraseString(MaximizeRestoreKey);
            foreach (var (view, how, value) in saved)
            {
                try
                {
                    if (how == "behavior")
                    {
                        var p = GameViewProperty("enterPlayModeBehavior");
                        p?.SetValue(view, Enum.Parse(p.PropertyType, value));
                    }
                    else if (how == "maximizeOnPlay")
                        GameViewProperty("maximizeOnPlay")?.SetValue(view, bool.Parse(value));
                    else if (how == "window" && view is EditorWindow window && window.maximized != bool.Parse(value))
                        window.maximized = bool.Parse(value);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ArkansasShowcase] Couldn't put the Game view's Play Maximized setting back: {e.Message}");
                }
            }
        }

        // Nearest declaration first, so a property GameView re-declares over PlayModeView's isn't ambiguous.
        private static System.Reflection.PropertyInfo GameViewProperty(string name)
        {
            for (var t = GameViewType; t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, AnyInstance | System.Reflection.BindingFlags.DeclaredOnly);
                if (p != null) return p;
            }
            return null;
        }

        private static List<(UnityEngine.Object view, string how, string value)> SavedPlayMaximized()
        {
            var list = new List<(UnityEngine.Object, string, string)>();
            string saved = SessionState.GetString(MaximizeRestoreKey, "");
            if (GameViewType == null || string.IsNullOrEmpty(saved)) return list;
            foreach (string entry in saved.Split(';'))
            {
                var parts = entry.Split('|');
                if (parts.Length != 3 || !int.TryParse(parts[0], out int id)) continue;
                var view = EditorUtility.InstanceIDToObject(id);
                if (view != null && GameViewType.IsInstanceOfType(view))
                    list.Add((view, parts[1], parts[2]));
            }
            return list;
        }

        private static void CleanupRecorder()
        {
            if (_recorder != null)
            {
                try
                {
                    if (_recorder.IsRecording())
                        _recorder.StopRecording();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ArkansasShowcase] StopRecording warning: {e.Message}");
                }
                _recorder = null;
            }
        }

        public static string InspectField()
        {
            var sb = new StringBuilder();
            var tower = GameObject.Find("RebuiltField/BlueElements/BlueTower");
            if (tower)
            {
                sb.AppendLine($"BlueTower pos={tower.transform.position} rot={tower.transform.eulerAngles}");
                foreach (var c in tower.GetComponentsInChildren<BoxCollider>(true))
                {
                    if (c.isTrigger || c.name.Contains("Zone") || c.name.Contains("Climb") || c.name.Contains("Rung"))
                        sb.AppendLine($"  TowerCol '{c.name}' center={c.bounds.center} size={c.bounds.size} trigger={c.isTrigger}");
                }
            }

            var hub = GameObject.Find("RebuiltField/BlueElements/BlueHub");
            if (hub) sb.AppendLine($"BlueHub pos={hub.transform.position}");

            var rsc = UnityEngine.Object.FindFirstObjectByType<GameSystems.Management.RobotSpawnController>();
            if (rsc != null)
            {
                var field = typeof(GameSystems.Management.RobotSpawnController).GetField("blueSpawnPoints",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var pts = field?.GetValue(rsc) as Transform[];
                if (pts != null)
                {
                    for (int i = 0; i < pts.Length; i++)
                        if (pts[i]) sb.AppendLine($"blueSpawnPoints[{i}] pos={pts[i].position} rot={pts[i].eulerAngles}");
                }
            }

            return sb.ToString();
        }

        // Lists every solid collider in and around Obsidian's hopper (prefab-local), to locate the spot where fuel
        // wedges at the intake end. Written to Logs/ObsidianHopperColliders.txt and the console.
        [MenuItem("Tools/Modding/Arkansas/Log Obsidian Hopper Colliders")]
        public static void LogObsidianHopperColliders()
        {
            var root = PrefabUtility.LoadPrefabContents(ObsidianPrefabPath);
            try
            {
                var sb = new StringBuilder("Obsidian colliders in x -0.40..0.40, y 0.05..0.70, z -0.30..0.65 (prefab-local)\n");
                var tr = root.transform;
                foreach (var c in root.GetComponentsInChildren<Collider>(true))
                {
                    if (c.isTrigger) continue;
                    var b = c.bounds;
                    Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                    for (int i = 0; i < 8; i++)
                    {
                        var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                        var l = tr.InverseTransformPoint(corner);
                        lo = Vector3.Min(lo, l);
                        hi = Vector3.Max(hi, l);
                    }
                    if (hi.x < -0.40f || lo.x > 0.40f || hi.y < 0.05f || lo.y > 0.70f || hi.z < -0.30f || lo.z > 0.65f) continue;
                    string path = AnimationUtility.CalculateTransformPath(c.transform, tr);
                    string shape = c switch
                    {
                        BoxCollider bc => $"box c{bc.center:F3} s{bc.size:F3}",
                        SphereCollider sc => $"sphere r{sc.radius:F3}",
                        CapsuleCollider cc => $"capsule r{cc.radius:F3} h{cc.height:F3}",
                        MeshCollider mc => $"mesh {(mc.sharedMesh ? mc.sharedMesh.name : "none")} convex={mc.convex}",
                        _ => c.GetType().Name
                    };
                    var mat = c.sharedMaterial;
                    sb.AppendLine($"{path} | {shape} | local min {lo:F3} max {hi:F3} | mat {(mat ? $"{mat.name} f{mat.dynamicFriction:F2}" : "default")} | layer {LayerMask.LayerToName(c.gameObject.layer)}");
                }
                var projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                Directory.CreateDirectory(Path.Combine(projectRoot, "Logs"));
                var file = Path.Combine(projectRoot, "Logs", "ObsidianHopperColliders.txt");
                File.WriteAllText(file, sb.ToString());
                Debug.Log($"[ArkansasShowcase] Obsidian hopper colliders written to {file}");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        public static string InspectClimb()
        {
            var sb = new StringBuilder();
            var tower = GameObject.Find("RebuiltField/BlueElements/BlueTower");
            if (tower)
            {
                foreach (var c in tower.GetComponentsInChildren<Collider>(true))
                {
                    if (c.bounds.center.y > 0.2f && c.bounds.center.y < 1.5f)
                        sb.AppendLine($"Tower '{c.name}' min={c.bounds.min} max={c.bounds.max} center={c.bounds.center} trigger={c.isTrigger}");
                }
            }

            var obsPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(ObsidianPrefabPath);
            if (obsPrefab)
            {
                var obs = obsPrefab.GetComponent<Obsidian>();
                var climbField = typeof(Obsidian).GetField("climberJoint",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var cj = climbField?.GetValue(obs) as Component;
                if (cj != null)
                {
                    sb.AppendLine($"Obsidian climber root localPos={obsPrefab.transform.InverseTransformPoint(cj.transform.position)}");
                    foreach (var c in cj.GetComponentsInChildren<Collider>(true))
                    {
                        Vector3 lmin = obsPrefab.transform.InverseTransformPoint(c.bounds.min);
                        Vector3 lmax = obsPrefab.transform.InverseTransformPoint(c.bounds.max);
                        sb.AppendLine($"  ClimberCol '{c.name}' localCenter={obsPrefab.transform.InverseTransformPoint(c.bounds.center)} localMin={lmin} localMax={lmax}");
                    }
                }
            }
            return sb.ToString();
        }

        public static string InspectShowcaseGeometry()
        {
            var sb = new StringBuilder();

            void DumpBounds(string label, GameObject go)
            {
                if (go == null) { sb.AppendLine($"{label}: NOT FOUND"); return; }
                var cols = go.GetComponentsInChildren<Collider>(true);
                if (cols.Length == 0) { sb.AppendLine($"{label}: no colliders, pos={go.transform.position}"); return; }
                Bounds b = cols[0].bounds;
                for (int i = 1; i < cols.Length; i++) b.Encapsulate(cols[i].bounds);
                sb.AppendLine($"{label}: min={b.min} max={b.max} center={b.center} size={b.size}");
            }

            DumpBounds("BlueHub", GameObject.Find("RebuiltField/BlueElements/BlueHub"));
            var blueBumpParent = GameObject.Find("RebuiltField/BlueElements/BlueBump");
            if (blueBumpParent != null)
            {
                foreach (var c in blueBumpParent.GetComponentsInChildren<Collider>(true))
                {
                    if (c.bounds.size.x > 0.05f || c.bounds.size.z > 0.05f)
                        sb.AppendLine($"  BlueBumpCol '{c.name}' min={c.bounds.min} max={c.bounds.max} trigger={c.isTrigger}");
                }
            }

            var fuel = UnityEngine.Object.FindObjectsByType<Games.Rebuilt.GamePieceSystem.RebuiltGamePieceController>(FindObjectsSortMode.None);
            Bounds fuelB = default;
            int neutralCount = 0;
            foreach (var f in fuel)
            {
                Vector3 p = f.transform.position;
                if (Mathf.Abs(p.x) < 3.0f)
                {
                    if (neutralCount == 0) fuelB = new Bounds(p, Vector3.zero);
                    else fuelB.Encapsulate(p);
                    neutralCount++;
                }
            }
            sb.AppendLine($"NeutralFuel count={neutralCount} min={fuelB.min} max={fuelB.max} center={fuelB.center}");

            return sb.ToString();
        }

        public static string InspectRobotBounds()
        {
            var sb = new StringBuilder();
            void DumpLocalBounds(string label, Transform root, Transform target)
            {
                if (target == null) { sb.AppendLine($"  {label}: null"); return; }
                var cols = target.GetComponentsInChildren<Collider>(true);
                if (cols.Length == 0) { sb.AppendLine($"  {label}: no colliders"); return; }
                bool any = false;
                Vector3 lmin = Vector3.zero, lmax = Vector3.zero;
                foreach (var c in cols)
                {
                    if (c.isTrigger || !c.enabled) continue;
                    var b = c.bounds;
                    Vector3[] pts =
                    {
                        new Vector3(b.min.x, b.min.y, b.min.z), new Vector3(b.max.x, b.min.y, b.min.z),
                        new Vector3(b.min.x, b.max.y, b.min.z), new Vector3(b.max.x, b.max.y, b.min.z),
                        new Vector3(b.min.x, b.min.y, b.max.z), new Vector3(b.max.x, b.min.y, b.max.z),
                        new Vector3(b.min.x, b.max.y, b.max.z), new Vector3(b.max.x, b.max.y, b.max.z),
                    };
                    foreach (var p in pts)
                    {
                        Vector3 lp = root.InverseTransformPoint(p);
                        if (!any) { lmin = lmax = lp; any = true; }
                        else { lmin = Vector3.Min(lmin, lp); lmax = Vector3.Max(lmax, lp); }
                    }
                }
                sb.AppendLine(any ? $"  {label}: localMin={lmin:F3} localMax={lmax:F3}" : $"  {label}: no enabled non-trigger colliders");
            }

            void DumpField(string label, UnityEngine.Object script, string fieldName, Transform root)
            {
                if (script == null) return;
                var f = script.GetType().GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var comp = f?.GetValue(script) as Component;
                DumpLocalBounds(label, root, comp?.transform);
            }

            var obs = AssetDatabase.LoadAssetAtPath<GameObject>(ObsidianPrefabPath);
            if (obs != null)
            {
                sb.AppendLine("=== OBSIDIAN (5454) ===");
                DumpLocalBounds("All", obs.transform, obs.transform);
                var s = obs.GetComponent<Obsidian>();
                DumpField("turret", s, "turret", obs.transform);
                DumpField("spindexerRollers", s, "spindexerRollers", obs.transform);
                DumpField("intakeJoint", s, "intakeJoint", obs.transform);
                DumpField("climberJoint", s, "climberJoint", obs.transform);
                var cf = typeof(Obsidian).GetField("climberJoint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var cj = cf?.GetValue(s) as Component;
                if (cj != null)
                {
                    foreach (var c in cj.GetComponentsInChildren<Collider>(true))
                    {
                        var b = c.bounds;
                        Vector3 lmin = obs.transform.InverseTransformPoint(b.min);
                        Vector3 lmax = obs.transform.InverseTransformPoint(b.max);
                        sb.AppendLine($"    ClimbCol '{c.name}': min={lmin:F3} max={lmax:F3}");
                    }
                }
            }

            var bs = AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadPrefabPath);
            if (bs != null)
            {
                sb.AppendLine("=== BOMBSQUAD (16) ===");
                DumpLocalBounds("All", bs.transform, bs.transform);
                var s = bs.GetComponent<BombSquad>();
                DumpField("rollerBed", s, "rollerBed", bs.transform);
                DumpField("kicker", s, "kicker", bs.transform);
                DumpField("intakeJoint", s, "intakeJoint", bs.transform);
            }

            var br = AssetDatabase.LoadAssetAtPath<GameObject>(BreakawayPrefabPath);
            if (br != null)
            {
                sb.AppendLine("=== BREAKAWAY (3937) ===");
                DumpLocalBounds("All", br.transform, br.transform);
                var s = br.GetComponent<Breakaway>();
                DumpField("turret", s, "turret", br.transform);
                DumpField("hopperRollers", s, "hopperRollers", br.transform);
                DumpField("intakeJoint", s, "intakeJoint", br.transform);
            }

            return sb.ToString();
        }
    }
}
