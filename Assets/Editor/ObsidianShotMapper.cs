using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Games.Rebuilt.Components;
using Games.Rebuilt.FieldScripts;
using Games.Rebuilt.GamePieceSystem;
using Games.Rebuilt.Robots;
using Games.Rebuilt.Scoring;
using GameSystems.Management;
using GameSystems.Settings;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.BaseClasses.GameManagement.TimerManagement;
using MoSimCore.Enums;
using MoSimLib;
using RobotFramework;
using RobotFramework.Components;
using RobotFramework.Controllers.PidSystems;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;

namespace MoSim.EditorTools
{
    /// <summary>
    /// Automatic shot mapping for FRC 5454 Obsidian, built on the same machinery as BreakawayShotMapper.
    /// For each distance in front of the alliance hub and each hood angle, it sweeps flywheel RPM until shots go
    /// from short to long, interpolates the RPM that lands on the hub centre, verifies it with a volley, and keeps
    /// the best hood angle per distance. The result is written to Logs/ObsidianShotMapper_Fit.json and can be
    /// applied to Obsidian.prefab (flywheel map, hood map and SOTM time-of-flight table).
    ///
    /// Tools > Obsidian Shot Mapper > Run Auto Map   (opens the Rebuilt scene and enters Play mode if needed)
    /// Tools > Obsidian Shot Mapper > Apply Fitted Map To Prefab   (after the run, out of Play mode)
    /// Optional settings: Logs/ObsidianShotMapper_Job.json (written with defaults on first run).
    /// </summary>
    [InitializeOnLoad]
    internal static class ObsidianShotMapper
    {
        private const string PrefabPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian.prefab";
        private const string AssetPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian.asset";
        // The map / verify / apply path works for other Arkansas Modpack robots too ("robot <name>" trigger); every
        // other command is Obsidian-specific and keeps using PrefabPath.
        private const string ModpackDir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack";
        private const string RobotPrefKey = "ShotMapper.Robot";
        public static string ActiveRobot { get => EditorPrefs.GetString(RobotPrefKey, "Obsidian"); set => EditorPrefs.SetString(RobotPrefKey, value); }
        private static bool IsObsidian => ActiveRobot == "Obsidian";
        private static string RobotPrefabPath => IsObsidian ? PrefabPath : $"{ModpackDir}/{ActiveRobot}/{ActiveRobot}.prefab";
        private static string RobotAssetPath => IsObsidian ? AssetPath : $"{ModpackDir}/{ActiveRobot}/{ActiveRobot}.asset";
        private static string JobPath => IsObsidian ? JobJsonPath : $"Logs/{ActiveRobot}ShotMapper_Job.json";
        private static string FitPath => IsObsidian ? FitJsonPath : $"Logs/{ActiveRobot}ShotMapper_Fit.json";
        private static string LogPath => IsObsidian ? LogTxtPath : $"Logs/{ActiveRobot}ShotMapper.txt";

        private static string SelectRobot(string name)
        {
            var dirs = Directory.GetDirectories(ModpackDir).Select(Path.GetFileName).ToArray();
            string hit = dirs.FirstOrDefault(d => d.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit == null) return $"ERROR: no robot folder '{name}' in {ModpackDir} ({string.Join(", ", dirs)})";
            if (!File.Exists($"{ModpackDir}/{hit}/{hit}.prefab")) return $"ERROR: {ModpackDir}/{hit}/{hit}.prefab not found";
            ActiveRobot = hit;
            return $"Shot mapper robot = {hit} (job {JobPath}, fit {FitPath}, log {LogPath})";
        }
        private const string FuelPrefabPath = "Assets/Prefabs/Games/Rebuilt/Fuel.prefab";
        private const string RebuiltScenePath = "Assets/Scenes/Rebuilt/Rebuilt.unity";
        private const string JobJsonPath = "Logs/ObsidianShotMapper_Job.json";
        private const string FitJsonPath = "Logs/ObsidianShotMapper_Fit.json";
        private const string PassFitJsonPath = "Logs/ObsidianShotMapper_PassFit.json";
        private static string PassFitPath => IsObsidian ? PassFitJsonPath : $"Logs/{ActiveRobot}ShotMapper_PassFit.json";
        private const string LogTxtPath = "Logs/ObsidianShotMapper.txt";
        private const string PendingKey = "ObsidianShotMapper.PendingJob";

        private static MapperRunner _runner;
        private static string _lastStatus = "Idle";

        static ObsidianShotMapper()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.update += PollTrigger;
        }

        // File trigger, so a run can be started without the Tools menu (for example from a shell while the editor
        // is in the background): write one command to Logs/ObsidianShotMapper_Trigger.txt. Commands: map, verify,
        // probe, study, handoff, apply, stop, cancel, unpause, exitplay, refresh, bakearc (Play mode: record the generated hood arc),
        // applyarc (edit mode: write the recorded arc into the prefab). The result goes to ObsidianShotMapper_TriggerResult.txt.
        private const string TriggerPath = "Logs/ObsidianShotMapper_Trigger.txt";
        private const string TriggerResultPath = "Logs/ObsidianShotMapper_TriggerResult.txt";
        private static double _nextTriggerPoll;

        // Console "Error Pause" (ConsoleWindow flag 1 << 2). HubScoring throws a MissingReferenceException when the
        // mapper deletes balls it is tracking, which would pause Play mode mid-run, so a run switches it off and puts
        // it back when Play mode ends.
        private const string ErrorPauseKey = "ObsidianShotMapper.ErrorPauseWas";
        private static readonly Type LogEntriesType = typeof(EditorWindow).Assembly.GetType("UnityEditor.LogEntries");

        private static void SuspendErrorPause()
        {
            var flags = LogEntriesType?.GetProperty("consoleFlags", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var set = LogEntriesType?.GetMethod("SetConsoleFlag", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (flags == null || set == null) return;
            bool on = ((int)flags.GetValue(null) & (1 << 2)) != 0;
            if (string.IsNullOrEmpty(SessionState.GetString(ErrorPauseKey, ""))) SessionState.SetString(ErrorPauseKey, on ? "1" : "0");
            if (on) set.Invoke(null, new object[] { 1 << 2, false });
        }

        private static void RestoreErrorPause()
        {
            string was = SessionState.GetString(ErrorPauseKey, "");
            if (string.IsNullOrEmpty(was)) return;
            SessionState.SetString(ErrorPauseKey, "");
            LogEntriesType?.GetMethod("SetConsoleFlag", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, new object[] { 1 << 2, was == "1" });
        }

        private static void PollTrigger()
        {
            if (EditorApplication.timeSinceStartup < _nextTriggerPoll) return;
            _nextTriggerPoll = EditorApplication.timeSinceStartup + 1.0;
            // a run should never sit paused (Error Pause or a stray click on Pause)
            if (_runner != null && EditorApplication.isPlaying && EditorApplication.isPaused)
            {
                EditorApplication.isPaused = false;
                Debug.Log("[ObsidianShotMapper] Play mode was paused during a run; unpaused it");
            }
            if (!File.Exists(TriggerPath)) return;
            string cmd;
            try
            {
                cmd = File.ReadAllText(TriggerPath).Trim().ToLowerInvariant();
                File.Delete(TriggerPath);
            }
            catch (IOException) { return; }

            string result;
            try
            {
            if (cmd == "robot" || cmd.StartsWith("robot ")) { result = cmd.Length > 6 ? SelectRobot(cmd.Substring(6).Trim()) : "Shot mapper robot = " + ActiveRobot; cmd = ""; }
            else
            switch (cmd)
            {
                case "map": case "verify": case "probe": case "study": case "handoff": case "bakearc": case "passmap": case "passverify": case "hoodtest": case "speedtest": case "hopperfill": case "hoppermap": case "hopperverify": case "hoppertest": case "jamseed":
                    result = RunAutoMap(cmd); break;
                case "apply": result = ApplyFit(); break;
                case "applypass": result = ApplyPassFit(); break;
                case "applyarc": result = ApplyHoodArcBake(); break;
                case "geomdump": result = DumpHoodGeometry(); break;
                case "feeddump": result = DumpFeedGeometry(); break;
                case "netdump": result = DumpNets(); break;
                case "robotdump": result = DumpRobotShooter(); break;
                case "shooterdump": result = DumpShooterColliders(); break;
                case "boxtrim": { var jb = LoadOrWriteJob(); result = TrimBoxInnerX(jb.trimBoxPath, jb.trimBoxInnerX); break; }
                case "shooterset": result = SetShooterWheel(LoadOrWriteJob().shooterWheelSet); break;
                case "rampclip": result = RampClipCheck(); break;
                case "rampprofile": result = RampProfile(); break;
                case "feedsetup": result = SetupFeed(); break;
                case "rampstop": result = SetupRampBumperStop(); break;
                case "intakedump": result = TiltIntakeSlide(LoadOrWriteJob(), false); break;
                case "rampinspect": result = InspectRampColliders(); break;
                case "ramppass": result = SetupRampPassThrough(); break;
                case "intaketilt": result = TiltIntakeSlide(LoadOrWriteJob(), true); break;
                case "rebuildrails": result = RebuildRailsAndCope(LoadOrWriteJob()); break;
                case "rampsetup": result = SetupSprungRamp(LoadOrWriteJob()); break;
                case "ramptest": result = RunAutoMap("ramptest"); break;
                case "disabletest": result = RunAutoMap("disabletest"); break;
                case "jointaudio": result = RunAutoMap("jointaudio"); break;
                case "climbtest": result = RunAutoMap("climbtest"); break;
                case "jointlock": result = SetJointLockOnDisable(new[] { "Climber Carriage", "Intake Arm" }); break;
                case "spawnfix": result = RebuildSpawnSelectPrefabs.Repair(); break;   // 3937 / 5454 spawn select prefabs
                case "bps": result = RunAutoMap("bps"); break;
                case "stop": result = Stop(); break;
                case "unpause": EditorApplication.isPaused = false; result = "Unpaused"; break;
                case "cancel":
                    // drop a run that is still waiting for Play mode, so pressing Play later doesn't start it
                    SessionState.SetString(PendingKey, "");
                    if (!EditorApplication.isPlaying) EditorApplication.isPlaying = false;
                    RestoreErrorPause();
                    result = "Cancelled the pending run"; break;
                case "play":   // normal Play start (scene's own robot and preloads), no mapper run
                    EditorApplication.isPlaying = true;
                    result = "Entering Play Mode"; break;
                case "exitplay":
                    EditorApplication.isPlaying = false;
                    result = "Exiting Play Mode"; break;
                case "refresh":
                    AssetDatabase.Refresh();
                    result = "Refreshed"; break;
                default: result = "unknown command"; break;
            }
            }
            catch (Exception e)
            {
                result = "ERROR: " + e.GetType().Name + ": " + e.Message;
                Debug.LogException(e);
            }
            Debug.Log($"[ObsidianShotMapper] trigger '{cmd}': {result}");
            File.WriteAllText(TriggerResultPath, $"{DateTime.Now:O} {cmd}: {result}");
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                if (!string.IsNullOrEmpty(SessionState.GetString(PendingKey, "")))
                {
                    SessionState.SetString(PendingKey, "");
                    StartRunner();
                }
            }
            else if (state == PlayModeStateChange.EnteredEditMode)
            {
                RestoreErrorPause();
            }
            else if (state == PlayModeStateChange.ExitingPlayMode)
            {
                Time.timeScale = 1f;
                if (_runner != null)
                {
                    UnityEngine.Object.DestroyImmediate(_runner.gameObject);
                    _runner = null;
                }
            }
        }

        [MenuItem("Tools/Obsidian Shot Mapper/Run Auto Map")]
        public static void RunAutoMapMenu() => Debug.Log("[ObsidianShotMapper] " + RunAutoMap());

        [MenuItem("Tools/Obsidian Shot Mapper/Run Consistency Study")]
        public static void RunStudyMenu() => Debug.Log("[ObsidianShotMapper] " + RunAutoMap("study"));

        [MenuItem("Tools/Obsidian Shot Mapper/Verify Applied Map")]
        public static void RunVerifyMenu() => Debug.Log("[ObsidianShotMapper] " + RunAutoMap("verify"));

        [MenuItem("Tools/Obsidian Shot Mapper/Run Speed Probe")]
        public static void RunProbeMenu() => Debug.Log("[ObsidianShotMapper] " + RunAutoMap("probe"));

        [MenuItem("Tools/Obsidian Shot Mapper/Run Handoff Probe")]
        public static void RunHandoffMenu() => Debug.Log("[ObsidianShotMapper] " + RunAutoMap("handoff"));

        [MenuItem("Tools/Obsidian Shot Mapper/Status")]
        public static void StatusMenu() => Debug.Log("[ObsidianShotMapper] " + GetStatus());

        [MenuItem("Tools/Obsidian Shot Mapper/Stop")]
        public static void StopMenu() => Debug.Log("[ObsidianShotMapper] " + Stop());

        [MenuItem("Tools/Obsidian Shot Mapper/Apply Fitted Map To Prefab")]
        public static void ApplyMenu() => Debug.Log("[ObsidianShotMapper] " + ApplyFit());

        private const string ModeKey = "ObsidianShotMapper.Mode";

        public static string RunAutoMap() => RunAutoMap("map");

        public static string RunAutoMap(string mode)
        {
            LoadOrWriteJob();
            SuspendErrorPause();
            SessionState.SetString(ModeKey, mode);
            if (!EditorApplication.isPlaying)
            {
                if (SceneManager.GetActiveScene().path != RebuiltScenePath)
                {
                    if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return "Cancelled";
                    EditorSceneManager.OpenScene(RebuiltScenePath, OpenSceneMode.Single);
                }
                SessionState.SetString(PendingKey, "1");
                EditorApplication.delayCall += () => EditorApplication.isPlaying = true;
                _lastStatus = "Entering Play Mode to run the auto map...";
                return _lastStatus;
            }
            return StartRunner();
        }

        private static MapJob LoadOrWriteJob()
        {
            Directory.CreateDirectory("Logs");
            if (File.Exists(JobPath))
            {
                var job = JsonUtility.FromJson<MapJob>(File.ReadAllText(JobPath));
                if (job != null) return job;
            }
            var def = new MapJob();
            File.WriteAllText(JobPath, JsonUtility.ToJson(def, true));
            return def;
        }

        private static string StartRunner()
        {
            if (!EditorApplication.isPlaying) return "ERROR: not in Play Mode";
            var job = LoadOrWriteJob();
            if (_runner != null)
            {
                UnityEngine.Object.DestroyImmediate(_runner.gameObject);
                _runner = null;
            }
            var go = new GameObject("ObsidianShotMapperRunner") { hideFlags = HideFlags.DontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            _runner = go.AddComponent<MapperRunner>();
            string mode = SessionState.GetString(ModeKey, "map");
            _runner.StartJob(job, mode);
            _lastStatus = mode == "study"
                ? $"Started consistency study at {job.studyDistance:F1} m, {job.studyRpm:F0} rpm, hood {job.studyHood:F0}"
                : mode == "verify"
                    ? "Started applied-map verification"
                    : $"Started auto map: {job.distances.Length} distance(s) x {job.hoodAngles.Length} hood angle(s)";
            return _lastStatus;
        }

        // ---------------- hood arc bake ----------------
        // One-off move of Obsidian's runtime-generated hood arc into the prefab: "bakearc" spawns the robot with the
        // arc code still in place and records the arc segments (local to the hood) and every turret collider the code
        // switched off; "applyarc" then writes those into Obsidian.prefab with the arc friction as a material asset.
        private const string ArcBakePath = "Logs/ObsidianHoodArcBake.json";
        private const string ArcMaterialPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian Hood Arc.physicMaterial";
        private const string BakedArcName = "Hood Arc";
        private const string AccPrefix = "Acc ";

        [Serializable]
        public class ArcSeg
        {
            public string name; public int layer; public Vector3 pos; public Quaternion rot; public Vector3 scale;
            public string type = "Box"; public Vector3 size; public Vector3 center; public float radius, height; public int direction;
            public string mat = "Obsidian Hood Arc"; public float friction = 0.6f; public int frictionCombine = (int)PhysicMaterialCombine.Maximum;
            public int excludeLayers;
        }
        [Serializable] public class ColliderRef { public string path; public int[] indexPath; public string type; public int index; }
        [Serializable]
        public class ArcBake
        {
            public string hoodPath; public int[] hoodIndexPath; public int layer; public float friction;
            public Vector3 arcPos; public Quaternion arcRot; public Vector3 arcScale;
            public List<ArcSeg> segs = new(); public List<ColliderRef> disabled = new();
        }

        private static string RelPath(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (var x = t; x != null && x != root; x = x.parent) parts.Add(x.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static int[] IndexPath(Transform root, Transform t)
        {
            var idx = new List<int>();
            for (var x = t; x != null && x != root; x = x.parent) idx.Add(x.GetSiblingIndex());
            idx.Reverse();
            return idx.ToArray();
        }

        /// <summary>Walks sibling indices, checking names on the way (duplicate sibling names are common in CAD
        /// imports, so a plain Find can land on the wrong one); falls back to the name path.</summary>
        private static Transform ResolvePath(Transform root, int[] indexPath, string path)
        {
            string[] names = path.Split('/');
            Transform x = root;
            bool ok = indexPath != null && indexPath.Length == names.Length;
            for (int i = 0; ok && i < indexPath.Length; i++)
            {
                if (indexPath[i] >= x.childCount || x.GetChild(indexPath[i]).name != names[i]) { ok = false; break; }
                x = x.GetChild(indexPath[i]);
            }
            return ok ? x : root.Find(path);
        }

        public static string ApplyHoodArcBake()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode before applying prefab edits";
            if (!File.Exists(ArcBakePath)) return "ERROR: " + ArcBakePath + " not found (run bakearc first)";
            var bake = JsonUtility.FromJson<ArcBake>(File.ReadAllText(ArcBakePath));
            if (bake == null || bake.segs.Count == 0) return "ERROR: bake file has no arc segments";

            // one material asset per material name (arc 0.6 Maximum, so the fuel's own 0.1 Average friction doesn't
            // water it down; rails and cope hood frictionless unless tuned otherwise)
            var mats = new Dictionary<string, PhysicMaterial>();
            string folder = Path.GetDirectoryName(ArcMaterialPath).Replace('\\', '/');
            foreach (var sg in bake.segs)
            {
                if (mats.ContainsKey(sg.mat)) continue;
                string mpath = $"{folder}/{sg.mat}.physicMaterial";
                var m = AssetDatabase.LoadAssetAtPath<PhysicMaterial>(mpath);
                if (m == null) { m = new PhysicMaterial(sg.mat); AssetDatabase.CreateAsset(m, mpath); }
                m.dynamicFriction = sg.friction;
                m.staticFriction = sg.friction;
                m.bounciness = 0f;
                m.frictionCombine = (PhysicMaterialCombine)sg.frictionCombine;
                m.bounceCombine = PhysicMaterialCombine.Minimum;
                EditorUtility.SetDirty(m);
                mats[sg.mat] = m;
            }
            AssetDatabase.SaveAssets();

            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var robot = root.GetComponentInChildren<global::Obsidian>(true)?.transform ?? root.transform;
                var hood = ResolvePath(robot, bake.hoodIndexPath, bake.hoodPath);
                if (hood == null) return "ERROR: hood '" + bake.hoodPath + "' not found in the prefab";
                var old = hood.Find(BakedArcName);
                if (old != null) UnityEngine.Object.DestroyImmediate(old.gameObject);

                var arc = new GameObject(BakedArcName) { layer = bake.layer };
                arc.transform.SetParent(hood, false);
                arc.transform.localPosition = bake.arcPos;
                arc.transform.localRotation = bake.arcRot;
                arc.transform.localScale = bake.arcScale;
                foreach (var sg in bake.segs)
                {
                    var go = new GameObject(sg.name.StartsWith(AccPrefix) ? sg.name.Substring(AccPrefix.Length) : sg.name) { layer = sg.layer };
                    go.transform.SetParent(arc.transform, false);
                    go.transform.localPosition = sg.pos;
                    go.transform.localRotation = sg.rot;
                    go.transform.localScale = sg.scale;
                    Collider col;
                    if (sg.type == "Capsule")
                    {
                        var cap = go.AddComponent<CapsuleCollider>();
                        cap.radius = sg.radius; cap.height = sg.height; cap.direction = sg.direction; cap.center = sg.center;
                        col = cap;
                    }
                    else
                    {
                        var box = go.AddComponent<BoxCollider>();
                        box.size = sg.size; box.center = sg.center;
                        col = box;
                    }
                    col.sharedMaterial = mats[sg.mat];
                    col.excludeLayers = sg.excludeLayers;
                }

                int off = 0;
                var missing = new List<string>();
                foreach (var r in bake.disabled)
                {
                    var t = ResolvePath(robot, r.indexPath, r.path);
                    var cs = t != null ? t.GetComponents<Collider>() : null;
                    if (cs == null || r.index >= cs.Length || cs[r.index].GetType().Name != r.type) { missing.Add(r.path); continue; }
                    cs[r.index].enabled = false;
                    off++;
                }
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return $"SAVED {PrefabPath}: '{BakedArcName}' with {bake.segs.Count} segment(s) under {bake.hoodPath}, {off} collider(s) disabled" +
                       (missing.Count > 0 ? $", NOT FOUND: {string.Join(", ", missing)}" : "");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Edit mode: compares the intake ramp's visible meshes with its colliders in the ramp pivot's frame (x = hinge
        /// axis), and, if Logs/ObsidianRampPose.txt holds a robot-local pivot pose captured by the ramp test, poses the
        /// ramp there and reports how deep each ramp mesh sits inside the chassis box colliders (bumper included).
        /// </summary>
        /// <summary>Poses the ramp stowed (Logs/ObsidianRampPose.txt) and writes Logs/ObsidianRampProfile.txt: per 1 cm of
        /// robot-local z, the y span of the ramp's mesh and of its colliders across the middle (|x| &lt; 0.25), so a gap in
        /// the collider panel shows up next to the solid mesh.</summary>
        public static string RampProfile()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                var robot = ob != null ? ob.transform : root.transform;
                var pivot = typeof(global::Obsidian).GetField("intakeRampPivot", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Transform;
                if (pivot == null) return "ERROR: intakeRampPivot not set";
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                const string posePath = "Logs/ObsidianRampPose.txt";
                if (!File.Exists(posePath)) return "ERROR: no ramp pose";
                var f = File.ReadAllText(posePath).Split(new[] { ' ', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Select(x => float.Parse(x, inv)).ToArray();
                // the prefab pose is the stowed pose (it matches where stowed balls touch Box (9) at run time)
                string V3(Vector3 v) => string.Format(inv, "({0:F3},{1:F3},{2:F3})", v.x, v.y, v.z);
                var head = new StringBuilder();
                head.Append($"pivot at robot-local {V3(robot.InverseTransformPoint(pivot.position))}, rot {V3((Quaternion.Inverse(robot.rotation) * pivot.rotation).eulerAngles)}" + "\n");
                foreach (var mf in pivot.GetComponentsInChildren<MeshFilter>(true).Where(m => m.sharedMesh != null))
                {
                    Vector3 mn = Vector3.positiveInfinity, mx = Vector3.negativeInfinity;
                    foreach (var q in mf.sharedMesh.vertices) { var lp = robot.InverseTransformPoint(mf.transform.TransformPoint(q)); mn = Vector3.Min(mn, lp); mx = Vector3.Max(mx, lp); }
                    var b = mf.sharedMesh.bounds;
                    var corners = new List<string>();
                    for (int k = 0; k < 8; k++)
                    {
                        var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                        corners.Add(V3(robot.InverseTransformPoint(mf.transform.TransformPoint(b.center + Vector3.Scale(o, b.size)))));
                    }
                    head.Append($"mesh {mf.name}: robot-local {V3(mn)}..{V3(mx)}; local-bounds corners {string.Join(" ", corners)}" + "\n");
                }
                var mesh = new SortedDictionary<int, (float lo, float hi)>();
                var col = new SortedDictionary<int, (float lo, float hi)>();
                void Add(SortedDictionary<int, (float lo, float hi)> d, Vector3 lp)
                {
                    int k = Mathf.FloorToInt(lp.z * 100f);
                    d[k] = d.TryGetValue(k, out var r) ? (Mathf.Min(r.lo, lp.y), Mathf.Max(r.hi, lp.y)) : (lp.y, lp.y);
                }
                var sb = new StringBuilder();
                foreach (var mf in pivot.GetComponentsInChildren<MeshFilter>(true).Where(m => m.sharedMesh != null))
                {
                    sb.Append($"mesh {RelPath(robot, mf.transform)} ({mf.sharedMesh.vertexCount} verts)\n");
                    foreach (var q in mf.sharedMesh.vertices) Add(mesh, robot.InverseTransformPoint(mf.transform.TransformPoint(q)));
                }
                foreach (var c in pivot.GetComponentsInChildren<Collider>(true))
                {
                    sb.Append($"collider {RelPath(robot, c.transform)} {c.GetType().Name} enabled {c.enabled && c.gameObject.activeInHierarchy} trigger {c.isTrigger}\n");
                    if (!(c is BoxCollider bc) || !c.enabled || c.isTrigger) continue;
                    // sample the box on a 5 mm grid
                    Vector3 sz = bc.size;
                    int nx = Mathf.Max(2, Mathf.CeilToInt(Mathf.Abs(sz.x * bc.transform.lossyScale.x) / 0.005f));
                    int ny = Mathf.Max(2, Mathf.CeilToInt(Mathf.Abs(sz.y * bc.transform.lossyScale.y) / 0.005f));
                    int nz = Mathf.Max(2, Mathf.CeilToInt(Mathf.Abs(sz.z * bc.transform.lossyScale.z) / 0.005f));
                    for (int i = 0; i <= nx; i++) for (int j = 0; j <= ny; j++) for (int k = 0; k <= nz; k++)
                    {
                        var o = new Vector3(i / (float)nx - 0.5f, j / (float)ny - 0.5f, k / (float)nz - 0.5f);
                        Add(col, robot.InverseTransformPoint(bc.transform.TransformPoint(bc.center + Vector3.Scale(o, sz))));
                    }
                }
                sb.Append("z cm | mesh y span (|x|<0.25) | collider y span\n");
                foreach (int k in mesh.Keys.Union(col.Keys).OrderBy(k => k))
                {
                    string m = mesh.TryGetValue(k, out var a) ? string.Format(inv, "{0:F3}..{1:F3}", a.lo, a.hi) : "-";
                    string c = col.TryGetValue(k, out var b) ? string.Format(inv, "{0:F3}..{1:F3}", b.lo, b.hi) : "-";
                    sb.Append($"{k,4} | {m,-14} | {c}\n");
                }
                File.WriteAllText("Logs/ObsidianRampProfile.txt", head.ToString() + sb.ToString());
                return "wrote Logs/ObsidianRampProfile.txt";
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        public static string RampClipCheck()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                var robot = ob != null ? ob.transform : root.transform;
                var pivot = typeof(global::Obsidian).GetField("intakeRampPivot", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Transform;
                var intake = (typeof(global::Obsidian).GetField("intakeJoint", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Component)?.transform;
                if (pivot == null) return "ERROR: intakeRampPivot not set";
                var sb = new StringBuilder();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "({0:F3},{1:F3},{2:F3})", p.x, p.y, p.z);
                foreach (var c in pivot.GetComponentsInChildren<BoxCollider>(true))
                {
                    var pts = new List<Vector3>();
                    for (int k = 0; k < 8; k++)
                    {
                        var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                        pts.Add(pivot.InverseTransformPoint(c.transform.TransformPoint(c.center + Vector3.Scale(o, c.size))));
                    }
                    sb.Append($"collider {c.name}: pivot-local {V(pts.Aggregate(Vector3.Min))}..{V(pts.Aggregate(Vector3.Max))} centre {V(pivot.InverseTransformPoint(c.transform.TransformPoint(c.center)))} size {V(Vector3.Scale(c.size, c.transform.lossyScale))}\n");
                }
                var meshes = pivot.GetComponentsInChildren<MeshFilter>(true).Where(m => m.sharedMesh != null).ToArray();
                foreach (var mf in meshes)
                {
                    var v = mf.sharedMesh.vertices;
                    if (v.Length == 0) continue;
                    Vector3 mn = Vector3.positiveInfinity, mx = Vector3.negativeInfinity;
                    foreach (var q in v) { var p = pivot.InverseTransformPoint(mf.transform.TransformPoint(q)); mn = Vector3.Min(mn, p); mx = Vector3.Max(mx, p); }
                    sb.Append($"mesh {mf.name}: pivot-local {V(mn)}..{V(mx)} ({v.Length} verts)\n");
                }
                const string posePath = "Logs/ObsidianRampPose.txt";
                if (File.Exists(posePath))
                {
                    var f = File.ReadAllText(posePath).Split(new[] { ' ', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Select(s => float.Parse(s, inv)).ToArray();
                    if (f.Length >= 7)
                    {
                        var chassis = robot.GetComponentsInChildren<BoxCollider>(true)
                            .Where(c => c.enabled && c.gameObject.activeInHierarchy && !c.isTrigger && !c.transform.IsChildOf(pivot)
                                        && (intake == null || !c.transform.IsChildOf(intake))).ToArray();
                        // the captured pose may include the intake arm stowed; only the ramp is re-posed here
                        pivot.position = robot.TransformPoint(new Vector3(f[0], f[1], f[2]));
                        pivot.rotation = robot.rotation * new Quaternion(f[3], f[4], f[5], f[6]);
                        Physics.SyncTransforms();
                        sb.Append($"posed the ramp at robot-local {V(new Vector3(f[0], f[1], f[2]))}\n");
                        foreach (var mf in meshes)
                        {
                            float worst = 0f; string with = ""; Vector3 at = Vector3.zero; int inside = 0;
                            Vector3 mn = Vector3.positiveInfinity, mx = Vector3.negativeInfinity;
                            foreach (var q in mf.sharedMesh.vertices)
                            {
                                Vector3 w = mf.transform.TransformPoint(q);
                                var lp = robot.InverseTransformPoint(w); mn = Vector3.Min(mn, lp); mx = Vector3.Max(mx, lp);
                                foreach (var bc in chassis)
                                {
                                    Vector3 d = bc.transform.InverseTransformPoint(w) - bc.center;
                                    Vector3 s = bc.transform.lossyScale;
                                    float depth = Mathf.Min((bc.size.x * 0.5f - Mathf.Abs(d.x)) * Mathf.Abs(s.x),
                                                  Mathf.Min((bc.size.y * 0.5f - Mathf.Abs(d.y)) * Mathf.Abs(s.y), (bc.size.z * 0.5f - Mathf.Abs(d.z)) * Mathf.Abs(s.z)));
                                    if (depth <= 0f) continue;
                                    inside++;
                                    if (depth > worst) { worst = depth; with = RelPath(robot, bc.transform); at = lp; }
                                }
                            }
                            sb.Append($"  stowed mesh {mf.name}: robot-local {V(mn)}..{V(mx)}; {inside} vertex hits, deepest {worst * 1000f:F1} mm" + (worst > 0f ? $" in {with} at {V(at)}" : "") + "\n");
                        }
                    }
                }
                // the visible bumpers (RobotBase.bumpers.bumperMeshes): where the front bumper's mesh is, next to the ramp
                var bumpersField = typeof(RobotBase).GetField("bumpers", BindingFlags.NonPublic | BindingFlags.Instance);
                object bs = bumpersField?.GetValue(ob);
                var bumperRenderers = bs?.GetType().GetField("bumperMeshes")?.GetValue(bs) as MeshRenderer[];
                if (bumperRenderers == null || bumperRenderers.Length == 0)
                    bumperRenderers = robot.GetComponentsInChildren<MeshRenderer>(true).Where(r => r.name.StartsWith("5454-26-P-1100")).ToArray();
                sb.Append($"bumper meshes: {bumperRenderers?.Length ?? 0}\n");
                foreach (var mr in bumperRenderers ?? Array.Empty<MeshRenderer>())
                {
                    var mf = mr != null ? mr.GetComponent<MeshFilter>() : null;
                    if (mf == null || mf.sharedMesh == null) continue;
                    Vector3 mn = Vector3.positiveInfinity, mx = Vector3.negativeInfinity;
                    float frontTop = float.NegativeInfinity, frontInner = float.PositiveInfinity, frontBottom = float.PositiveInfinity;
                    foreach (var q in mf.sharedMesh.vertices)
                    {
                        var lp = robot.InverseTransformPoint(mf.transform.TransformPoint(q));
                        mn = Vector3.Min(mn, lp); mx = Vector3.Max(mx, lp);
                        if (lp.z > 0.30f && Mathf.Abs(lp.x) < 0.30f)
                        {
                            frontTop = Mathf.Max(frontTop, lp.y); frontBottom = Mathf.Min(frontBottom, lp.y); frontInner = Mathf.Min(frontInner, lp.z);
                        }
                    }
                    sb.Append($"  {RelPath(robot, mr.transform)}: robot-local {V(mn)}..{V(mx)}" +
                              (frontTop > float.NegativeInfinity ? string.Format(inv, " | front section (z>0.30, |x|<0.30): y {0:F3}..{1:F3}, inner face z {2:F3}", frontBottom, frontTop, frontInner) : "") + "\n");
                }
                File.WriteAllText("Logs/ObsidianRampClip.txt", sb.ToString());
                return "Wrote Logs/ObsidianRampClip.txt";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Writes Logs/ObsidianFeedGeometry.txt: every InteractionRoller (with its roller group, signed rpm, axis and
        /// size) and every collider in the hopper / feed region, in the robot's local frame, from the saved prefab.
        /// </summary>
        /// <summary>Robot-local extent of each hopper net (corners, anchors) in the saved prefab.</summary>
        public static string DumpNets()
        {
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var sb = new StringBuilder();
                foreach (var net in root.GetComponentsInChildren<MoSimLib.NetSolver>(true))
                {
                    var pts = new List<(string n, Vector3 p)>();
                    foreach (var t in new[] { net.corner00, net.corner10, net.corner01, net.corner11 })
                        if (t != null) pts.Add((t.name, root.transform.InverseTransformPoint(t.position)));
                    foreach (var a in net.customAnchors)
                        if (a.targetTransform != null) pts.Add(($"{a.targetTransform.name}[{a.gridX},{a.gridY}]", root.transform.InverseTransformPoint(a.targetTransform.position)));
                    sb.Append($"{RelPath(root.transform, net.transform)}: res {net.resolutionX}x{net.resolutionY}, collisionRadius {net.collisionRadius}, layers {net.collisionLayers.value}, active {net.gameObject.activeInHierarchy}");
                    if (pts.Count > 0)
                        sb.Append($" | x {pts.Min(q => q.p.x):F3}..{pts.Max(q => q.p.x):F3} y {pts.Min(q => q.p.y):F3}..{pts.Max(q => q.p.y):F3} z {pts.Min(q => q.p.z):F3}..{pts.Max(q => q.p.z):F3}");
                    sb.AppendLine();
                    foreach (var q in pts) sb.AppendLine($"    {q.n} ({q.p.x:F3},{q.p.y:F3},{q.p.z:F3})");
                }
                File.WriteAllText("Logs/ObsidianNets.txt", sb.ToString());
                return sb.Length == 0 ? "no NetSolver in " + RobotPrefabPath : "Wrote Logs/ObsidianNets.txt";
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        public static string DumpFeedGeometry()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                var robot = ob != null ? ob.transform : root.transform;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "({0:F3},{1:F3},{2:F3})", p.x, p.y, p.z);
                string P(Transform tr)
                {
                    var parts = new List<string>();
                    for (var c = tr; c != null && c != robot; c = c.parent) parts.Add(c.name);
                    parts.Reverse();
                    return string.Join("/", parts);
                }
                var sb = new StringBuilder();
                var grouped = new Dictionary<InteractionRoller, string>();
                var rollersField = typeof(RollerGroup).GetField("rollers", BindingFlags.NonPublic | BindingFlags.Instance);
                var rpmField = typeof(InteractionRoller).GetField("rpm", BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var f in typeof(global::Obsidian).GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                {
                    if (f.FieldType != typeof(RollerGroup) || ob == null) continue;
                    var g = f.GetValue(ob) as RollerGroup;
                    var inst = g != null ? rollersField?.GetValue(g) as RollerGroup.RollerInstance[] : null;
                    sb.Append("group ").Append(f.Name).Append(" (").Append(inst?.Length ?? 0).Append(")").Append('\n');
                    if (inst == null) continue;
                    foreach (var ri in inst)
                    {
                        var ir = ri?.GetInteractionRoller();
                        if (ir == null) { sb.Append("  (non-interaction roller)").Append('\n'); continue; }
                        grouped[ir] = f.Name;
                        float rpm = rpmField != null ? (float)rpmField.GetValue(ir) : float.NaN;
                        float eff = rpm * (ri.flipped ? -1f : 1f) * ri.Multiplier;
                        sb.Append(string.Format(inv, "  {0} | pos {1} axis {2} r {3:F3} len {4:F3} | rpm {5:F0} flipped {6} mult {7:F2} -> {8:F0} | active {9}",
                            P(ir.transform), V(robot.InverseTransformPoint(ir.transform.position)), V(robot.InverseTransformDirection(ir.transform.right)),
                            ir.EditorRadius, ir.EditorLength, rpm, ri.flipped, ri.Multiplier, eff, ir.isActiveAndEnabled || ir.gameObject.activeInHierarchy)).Append('\n');
                    }
                }
                sb.Append("ungrouped rollers").Append('\n');
                foreach (var ir in robot.GetComponentsInChildren<InteractionRoller>(true))
                {
                    if (grouped.ContainsKey(ir)) continue;
                    float rpm = rpmField != null ? (float)rpmField.GetValue(ir) : float.NaN;
                    sb.Append(string.Format(inv, "  {0} | pos {1} axis {2} r {3:F3} len {4:F3} | rpm {5:F0} | active {6}",
                        P(ir.transform), V(robot.InverseTransformPoint(ir.transform.position)), V(robot.InverseTransformDirection(ir.transform.right)),
                        ir.EditorRadius, ir.EditorLength, rpm, ir.gameObject.activeInHierarchy)).Append('\n');
                }
                sb.Append("colliders in x -0.5..0.5, y 0..0.9, z -0.5..0.9 (robot-local AABB of the collider)").Append('\n');
                foreach (var c in robot.GetComponentsInChildren<Collider>(true))
                {
                    var corners = new List<Vector3>();
                    if (c is BoxCollider box)
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                            corners.Add(robot.InverseTransformPoint(c.transform.TransformPoint(box.center + Vector3.Scale(o, box.size))));
                        }
                    }
                    else if (c is CapsuleCollider cap)
                    {
                        Vector3 ax = cap.direction == 0 ? Vector3.right : cap.direction == 1 ? Vector3.up : Vector3.forward;
                        float half = Mathf.Max(0f, cap.height * 0.5f - cap.radius);
                        float r = cap.radius * Mathf.Max(c.transform.lossyScale.x, c.transform.lossyScale.y, c.transform.lossyScale.z);
                        foreach (float sg in new[] { -1f, 1f })
                        {
                            var e = robot.InverseTransformPoint(c.transform.TransformPoint(cap.center + ax * (sg * half)));
                            corners.Add(e - Vector3.one * r); corners.Add(e + Vector3.one * r);
                        }
                    }
                    else if (c is SphereCollider sph)
                    {
                        var e = robot.InverseTransformPoint(c.transform.TransformPoint(sph.center));
                        float r = sph.radius * c.transform.lossyScale.x;
                        corners.Add(e - Vector3.one * r); corners.Add(e + Vector3.one * r);
                    }
                    else if (c is MeshCollider mc && mc.sharedMesh != null)
                    {
                        var bb = mc.sharedMesh.bounds;
                        for (int k = 0; k < 8; k++)
                        {
                            var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                            corners.Add(robot.InverseTransformPoint(c.transform.TransformPoint(bb.center + Vector3.Scale(o, bb.size))));
                        }
                    }
                    if (corners.Count == 0) continue;
                    Vector3 mn = corners[0], mx = corners[0];
                    foreach (var q in corners) { mn = Vector3.Min(mn, q); mx = Vector3.Max(mx, q); }
                    if (mx.x < -0.5f || mn.x > 0.5f || mx.y < 0f || mn.y > 0.9f || mx.z < -0.5f || mn.z > 0.9f) continue;
                    bool act = c.enabled && c.gameObject.activeInHierarchy;
                    var rot = (Quaternion.Inverse(robot.rotation) * c.transform.rotation).eulerAngles;
                    string extra = c is BoxCollider b2 ? " size " + V(Vector3.Scale(b2.size, c.transform.lossyScale)) + " rot " + V(rot) : "";
                    sb.Append(string.Format(inv, "  {0}{1} {2} | min {3} max {4}{5} | layer {6} mat {7}{8}",
                        act ? "" : "[off] ", c.GetType().Name.Replace("Collider", ""), P(c.transform), V(mn), V(mx), extra,
                        LayerMask.LayerToName(c.gameObject.layer), c.sharedMaterial != null ? c.sharedMaterial.name : "-", c.isTrigger ? " trigger" : "")).Append('\n');
                }
                File.WriteAllText("Logs/ObsidianFeedGeometry.txt", sb.ToString());
                return "Wrote Logs/ObsidianFeedGeometry.txt";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Writes Logs/ObsidianHoodGeometry.csv: every turret-mounted mesh (sampled vertices), the hood colliders
        /// (box corners, capsule end points) and the shooter wheel, all in the hood joint's local frame (x = flywheel
        /// shaft, origin on the shaft), from the prefab in its saved pose. Used to line the rails and cope hood up
        /// with the CAD hood and side plates.
        /// </summary>
        public static string DumpHoodGeometry()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var robot = root.GetComponentInChildren<global::Obsidian>(true)?.transform ?? root.transform;
                var turret = robot.Find("Turret Offset/Turret Pivot");
                var hood = robot.Find("Turret Offset/Turret Pivot/Hood Offset/Hood");
                if (turret == null || hood == null) return "ERROR: turret or hood not found";
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "{0:F4},{1:F4},{2:F4}", p.x, p.y, p.z);
                var sb = new StringBuilder("kind,part,active,x,y,z,extra\n");
                int meshes = 0;
                foreach (var mf in turret.GetComponentsInChildren<MeshFilter>(true))
                {
                    var m = mf.sharedMesh;
                    if (m == null) continue;
                    Vector3[] v;
                    try { v = m.vertices; } catch { continue; }
                    if (v == null || v.Length == 0) continue;
                    meshes++;
                    int step = Mathf.Max(1, v.Length / 3000);
                    string part = (mf.transform.parent != null ? mf.transform.parent.name + "/" : "") + mf.name;
                    bool act = mf.gameObject.activeInHierarchy;
                    for (int i = 0; i < v.Length; i += step)
                        sb.Append("mesh,").Append(part.Replace(',', ' ')).Append(',').Append(act ? 1 : 0).Append(',')
                          .Append(V(hood.InverseTransformPoint(mf.transform.TransformPoint(v[i])))).Append(","+"\n");
                }
                foreach (var c in turret.GetComponentsInChildren<Collider>(true))
                {
                    string part = ((c.transform.parent != null ? c.transform.parent.name + "/" : "") + c.name).Replace(',', ' ');
                    int act = c.enabled && c.gameObject.activeInHierarchy ? 1 : 0;
                    if (c is CapsuleCollider cap)
                    {
                        Vector3 ax = cap.direction == 0 ? Vector3.right : cap.direction == 1 ? Vector3.up : Vector3.forward;
                        float half = Mathf.Max(0f, cap.height * 0.5f - cap.radius);
                        foreach (float sgn in new[] { -1f, 1f })
                            sb.Append("capsule,").Append(part).Append(',').Append(act).Append(',')
                              .Append(V(hood.InverseTransformPoint(c.transform.TransformPoint(cap.center + ax * (sgn * half)))))
                              .Append(',').Append(cap.radius.ToString("F4", inv)).Append('\n');
                    }
                    else if (c is BoxCollider box)
                    {
                        for (int k = 0; k < 8; k++)
                        {
                            var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                            var lp = box.center + Vector3.Scale(o, box.size);
                            sb.Append("box,").Append(part).Append(',').Append(act).Append(',')
                              .Append(V(hood.InverseTransformPoint(c.transform.TransformPoint(lp)))).Append(","+"\n");
                        }
                    }
                }
                foreach (var ir in turret.GetComponentsInChildren<InteractionRoller>(true))
                {
                    sb.Append("roller,").Append(ir.name.Replace(',', ' ')).Append(",1,").Append(V(hood.InverseTransformPoint(ir.transform.position)))
                      .Append(',').Append(V(hood.InverseTransformDirection(ir.transform.right)).Replace(',', ' '))
                      .Append(' ').Append(ir.EditorRadius.ToString("F4", inv)).Append(' ').Append(ir.EditorLength.ToString("F4", inv)).Append('\n');
                }
                File.WriteAllText("Logs/ObsidianHoodGeometry.csv", sb.ToString());
                return $"Wrote Logs/ObsidianHoodGeometry.csv ({meshes} meshes)";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Replaces the rails and cope hood under Hood/Hood Arc with ones laid out on the CAD hood (see the
        /// rail* / cope*Cad job fields): rails along the lane edges, following the hood plate's circle about the shaft
        /// with an entry flare, and the cope hood carrying on straight from the hood plate's end.
        /// </summary>
        public static string RebuildRailsAndCope(MapJob job)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var robot = root.GetComponentInChildren<global::Obsidian>(true)?.transform ?? root.transform;
                var hood = robot.Find("Turret Offset/Turret Pivot/Hood Offset/Hood");
                var arc = hood != null ? hood.Find(BakedArcName) : null;
                if (arc == null) return "ERROR: Hood/" + BakedArcName + " not found";
                // in-plane basis from the original arc's first and last segment (-40..15 deg, 10 segments)
                Transform s0 = arc.Find("Hood Arc 0"), s9 = arc.Find("Hood Arc 9");
                if (s0 == null || s9 == null) return "ERROR: original arc segments not found";
                float a = (-40f + 2.75f) * Mathf.Deg2Rad, b = (15f - 2.75f) * Mathf.Deg2Rad;
                Vector3 da = Vector3.ProjectOnPlane(hood.InverseTransformPoint(s0.position), Vector3.right).normalized;
                Vector3 db = Vector3.ProjectOnPlane(hood.InverseTransformPoint(s9.position), Vector3.right).normalized;
                float sab = Mathf.Sin(b - a);
                Vector3 outDir = ((da * Mathf.Sin(b) - db * Mathf.Sin(a)) / sab).normalized;
                Vector3 upDir = ((db * Mathf.Cos(a) - da * Mathf.Cos(b)) / sab).normalized;
                Vector3 D(float deg) { float r = deg * Mathf.Deg2Rad; return Mathf.Cos(r) * outDir + Mathf.Sin(r) * upDir; }
                Vector3 T(float deg) { float r = deg * Mathf.Deg2Rad; return -Mathf.Sin(r) * outDir + Mathf.Cos(r) * upDir; }
                float Ride(float deg) => deg >= job.railFlareEndDeg ? job.railRideRadius
                    : Mathf.Lerp(job.railFlareRideRadius, job.railRideRadius, Mathf.InverseLerp(job.railStartDeg, job.railFlareEndDeg, deg));
                const float ball = 0.075f;

                // keep materials and layer from the existing rails / cope hood, then remove them
                PhysicMaterial railMat = null, copeMat = null;
                int layer = arc.gameObject.layer, copeExclude = (1 << 0) | (1 << LayerMask.NameToLayer("Field"));
                for (int i = arc.childCount - 1; i >= 0; i--)
                {
                    var ch = arc.GetChild(i);
                    bool rail = ch.name.StartsWith("Rail "), cope = ch.name == "Cope Hood";
                    if (!rail && !cope) continue;
                    var col = ch.GetComponent<Collider>();
                    if (rail && railMat == null && col != null) railMat = col.sharedMaterial;
                    if (cope && col != null) { copeMat = col.sharedMaterial; copeExclude = col.excludeLayers.value; }
                    UnityEngine.Object.DestroyImmediate(ch.gameObject);
                }
                Vector3 ToArc(Vector3 hoodLocal) => arc.InverseTransformPoint(hood.TransformPoint(hoodLocal));
                Quaternion RotToArc(Vector3 fwd, Vector3 upv) =>
                    Quaternion.Inverse(arc.rotation) * hood.rotation * Quaternion.LookRotation(fwd, upv);

                float half = job.railSpacingCad * 0.5f, reach = ball + job.railRadiusCad;
                float lift = half < reach ? Mathf.Sqrt(reach * reach - half * half) : 0f;
                int n = Mathf.Max(1, job.railCountCad);
                foreach (int side in new[] { -1, 1 })
                    for (int k = 0; k < n; k++)
                    {
                        float t0 = Mathf.Lerp(job.railStartDeg, job.railEndDeg, (float)k / n);
                        float t1 = Mathf.Lerp(job.railStartDeg, job.railEndDeg, (float)(k + 1) / n);
                        Vector3 lat = Vector3.right * (job.railLaneCenterX + side * half);
                        Vector3 A = lat + (Ride(t0) + lift) * D(t0), B = lat + (Ride(t1) + lift) * D(t1);
                        var go = new GameObject($"Rail {(side < 0 ? "L" : "R")} {k}") { layer = layer };
                        go.transform.SetParent(arc, false);
                        go.transform.localPosition = ToArc((A + B) * 0.5f);
                        go.transform.localRotation = RotToArc((B - A).normalized, -D(0.5f * (t0 + t1)));
                        var cap = go.AddComponent<CapsuleCollider>();
                        cap.direction = 2;
                        cap.radius = job.railRadiusCad;
                        cap.height = (B - A).magnitude + 2f * job.railRadiusCad;
                        cap.sharedMaterial = railMat;
                    }

                // cope hood: straight on from the hood's end, its face where the ball's surface is at that point
                float te = job.railEndDeg;
                Vector3 face = Vector3.right * job.railLaneCenterX + (Ride(te) + ball) * D(te);
                Vector3 tan = T(te), inN = -D(te);
                float L = job.copeLenCad, th = job.copeThicknessCad;
                var cg = new GameObject("Cope Hood") { layer = layer };
                cg.transform.SetParent(arc, false);
                cg.transform.localPosition = ToArc(face + tan * (L * 0.5f - 0.005f) - inN * (th * 0.5f));
                cg.transform.localRotation = RotToArc(tan, inN);
                var box = cg.AddComponent<BoxCollider>();
                box.size = new Vector3(job.copeWidthCad, th, L + 0.01f);
                box.sharedMaterial = copeMat;
                box.excludeLayers = copeExclude;

                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "SAVED {0}: {1}x2 rails (r {2:F3}, axes {3:F3} apart, centred x {4:F3}, {5:F0}..{6:F0} deg, ball centre {7:F3} m), cope hood {8:F3} m x {9:F3} m from {6:F0} deg",
                    PrefabPath, n, job.railRadiusCad, job.railSpacingCad, job.railLaneCenterX, job.railStartDeg, job.railEndDeg, job.railRideRadius, L, job.copeWidthCad);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// The intake rides a gear rack that is inclined 8 deg in CAD (it rises as it retracts), but the sim slid it level,
        /// so it sat too low when retracted. This re-aims the intake ConfigurableJoint's slide axis (joint Z) by
        /// job.intakeSlideTiltDeg about the robot's lateral axis so retracting also lifts it, without rotating the intake
        /// body, so the extended pose (the saved pose) is unchanged. Joint X stays the lateral axis; secondaryAxis is
        /// set so X x Y = the tilted slide direction. apply=false only reports the current frame.
        /// </summary>
        public static string TiltIntakeSlide(MapJob job, bool apply)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                var robot = ob != null ? ob.transform : root.transform;
                var gj = typeof(global::Obsidian).GetField("intakeJoint", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Component;
                var cj = gj != null ? gj.GetComponent<ConfigurableJoint>() : null;
                if (cj == null) return "ERROR: intake ConfigurableJoint not found";
                var B = cj.transform;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "({0:F4},{1:F4},{2:F4})", p.x, p.y, p.z);
                Vector3 R(Vector3 localDir) => robot.InverseTransformDirection(B.TransformDirection(localDir)).normalized;
                Vector3 jx = cj.axis.normalized, jy = cj.secondaryAxis.normalized, jz = Vector3.Cross(jx, jy).normalized;
                // the PID reads localPosition.z in the parent frame and drives toward negative values to retract
                Vector3 retract = -robot.InverseTransformDirection(B.parent != null ? B.parent.TransformDirection(Vector3.forward) : B.forward).normalized;
                var sb = new StringBuilder();
                sb.Append($"intake body {RelPath(robot, B)} localRot {V(B.localRotation.eulerAngles)} robot-local pos {V(robot.InverseTransformPoint(B.position))}; ");
                sb.Append($"joint X {V(R(jx))} Y {V(R(jy))} Z {V(R(jz))} (robot frame); retract direction {V(retract)}; ");
                float tiltNow = Mathf.Asin(Mathf.Clamp(Vector3.Dot(R(jz) * Mathf.Sign(Vector3.Dot(R(jz), -retract)), -Vector3.up), -1f, 1f)) * Mathf.Rad2Deg;
                sb.Append($"slide rises {tiltNow:F2} deg per retract now");
                if (!apply) return sb.ToString();
                Vector3 flatRetract = Vector3.ProjectOnPlane(retract, Vector3.up).normalized;
                float a = job.intakeSlideTiltDeg * Mathf.Deg2Rad;
                Vector3 newRetract = (flatRetract * Mathf.Cos(a) + Vector3.up * Mathf.Sin(a)).normalized;
                float sgn = Vector3.Dot(R(jz), retract) < 0f ? -1f : 1f;   // keep joint +Z pointing the same way along the rack
                Vector3 newZr = sgn * newRetract;
                Vector3 newZb = B.InverseTransformDirection(robot.TransformDirection(newZr)).normalized;
                Vector3 xb = Vector3.ProjectOnPlane(jx, newZb).normalized;
                Vector3 yb = Vector3.Cross(newZb, xb).normalized;
                cj.axis = xb;
                cj.secondaryAxis = yb;
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return $"SAVED {PrefabPath}: intake joint axis {V(xb)} secondaryAxis {V(yb)} (body-local); slide Z now {V(newZr)} in the robot frame, " +
                       $"so a 9.5 in retract rises {9.5f * 0.0254f * Mathf.Tan(a) * 1000f:F1} mm | before: " + sb;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Read-only: lists the colliders on the intake ramp (everything under Intake Ramp Pivot) in the open prefab
        /// stage (with its dirty flag), in every Obsidian in the open scenes, and in the saved prefab, with layer,
        /// excludeLayers / includeLayers, trigger and enabled state, and whether anything would stop them hitting the
        /// bumper boxes (layer matrix, excludeLayers, the Obsidian self-collision ignore). Writes Logs/ObsidianRampColliders.txt.
        /// </summary>
        public static string InspectRampColliders()
        {
            var sb = new StringBuilder();
            void Report(string where, GameObject rootGo)
            {
                var ob = rootGo.GetComponentInChildren<global::Obsidian>(true);
                if (ob == null) { sb.Append($"{where}: no Obsidian\n"); return; }
                var robot = ob.transform;
                var pivot = typeof(global::Obsidian).GetField("intakeRampPivot", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Transform;
                var intake = (typeof(global::Obsidian).GetField("intakeJoint", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Component)?.transform;
                sb.Append($"{where}: intakeRampPivot = {(pivot != null ? RelPath(robot, pivot) : "NOT SET")}\n");
                var bumpers = robot.GetComponentsInChildren<Collider>(true)
                    .Where(c => RelPath(robot, c.transform).Contains("110001") || c.name == "Box (35)" || c.name == RampStopName).ToList();
                // colliders that look like ramp colliders: under the pivot, or with "ramp" in the name / path
                var rampLike = robot.GetComponentsInChildren<Collider>(true)
                    .Where(c => (pivot != null && c.transform.IsChildOf(pivot)) || RelPath(robot, c.transform).ToLowerInvariant().Contains("ramp"))
                    .Where(c => c.name != RampStopName).ToList();
                foreach (var c in rampLike)
                {
                    bool underPivot = pivot != null && c.transform.IsChildOf(pivot);
                    bool underIntake = intake != null && c.transform.IsChildOf(intake);
                    var issues = new List<string>();
                    if (!c.enabled || !c.gameObject.activeInHierarchy) issues.Add("disabled/inactive");
                    if (c.isTrigger) issues.Add("is a trigger");
                    if (!underPivot) issues.Add(underIntake ? "not under Intake Ramp Pivot: counted as intake arm, so IgnoreSelfCollisions makes it ignore every chassis collider incl. the bumpers, and it won't move with the sprung ramp"
                                                            : "not under Intake Ramp Pivot");
                    if (c is MeshCollider mc && !mc.convex) issues.Add("non-convex MeshCollider on a moving Rigidbody (PhysX can't collide it)");
                    foreach (var b in bumpers)
                    {
                        int la = c.gameObject.layer, lb = b.gameObject.layer;
                        if (Physics.GetIgnoreLayerCollision(la, lb)) issues.Add($"layer {LayerMask.LayerToName(la)} vs {LayerMask.LayerToName(lb)} ({b.name}) is off in the physics matrix");
                        if ((c.excludeLayers.value & (1 << lb)) != 0) issues.Add($"its excludeLayers drops {LayerMask.LayerToName(lb)} ({b.name})");
                        if ((b.excludeLayers.value & (1 << la)) != 0) issues.Add($"{b.name} excludeLayers drops {LayerMask.LayerToName(la)}");
                    }
                    sb.Append($"  {c.GetType().Name} {RelPath(robot, c.transform)} | layer {LayerMask.LayerToName(c.gameObject.layer)} exclude {c.excludeLayers.value} include {c.includeLayers.value} | " +
                              $"mat {(c.sharedMaterial != null ? c.sharedMaterial.name : "-")} | {(issues.Count == 0 ? "OK: collides with the bumper colliders" : string.Join("; ", issues.Distinct()))}\n");
                }
                sb.Append($"  bumper-side colliders: {string.Join(", ", bumpers.Select(b => $"{b.name} ({LayerMask.LayerToName(b.gameObject.layer)}{(b.enabled && b.gameObject.activeInHierarchy ? "" : ", OFF")})"))}\n");
            }
            var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null) Report($"OPEN PREFAB STAGE {stage.assetPath} (unsaved changes: {stage.scene.isDirty})", stage.prefabContentsRoot);
            else sb.Append("no prefab stage open\n");
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                foreach (var go in sc.GetRootGameObjects())
                    foreach (var ob in go.GetComponentsInChildren<global::Obsidian>(true))
                        Report($"SCENE {sc.name} (unsaved: {sc.isDirty}) object {ob.gameObject.name}", ob.gameObject);
            }
            if (!EditorApplication.isPlaying)
            {
                var root = PrefabUtility.LoadPrefabContents(PrefabPath);
                try { Report("SAVED PREFAB", root); }
                finally { PrefabUtility.UnloadPrefabContents(root); }
            }
            File.WriteAllText("Logs/ObsidianRampColliders.txt", sb.ToString());
            return "Wrote Logs/ObsidianRampColliders.txt";
        }

        /// <summary>
        /// Turns on GenericJoint.lockJointOnDisable for the named joints, so they hold where they are through the
        /// disable between auto and teleop instead of the weak "brake mode" (3x the force at the moment of disable),
        /// which let the 5 kg climber carriage drop 114-330 mm through the robot and the tilted intake slide ~10 mm.
        /// </summary>
        public static string SetJointLockOnDisable(string[] jointNames)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var done = new List<string>();
                foreach (var gj in root.GetComponentsInChildren<GenericJoint>(true).Where(j => jointNames.Contains(j.name)))
                {
                    var so = new SerializedObject(gj);
                    var prop = so.FindProperty("lockJointOnDisable");
                    if (prop == null) continue;
                    prop.boolValue = true;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    done.Add(gj.name);
                }
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return $"SAVED {PrefabPath}: lockJointOnDisable on {string.Join(", ", done)}";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Active robot (any): every InteractionRoller with its RollerGroup field on the robot script, the hood joint's
        /// pivot and every GenericJoint, robot-local, from the saved prefab. Writes Logs/{robot}Geometry.txt.
        /// </summary>
        public static string DumpRobotShooter()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var ob = root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
                if (ob == null) return $"ERROR: no {ActiveRobot} component";
                var robot = ob.transform;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "({0:F3},{1:F3},{2:F3})", p.x, p.y, p.z);
                var sb = new StringBuilder();
                var groupOf = new Dictionary<InteractionRoller, string>();
                var rollersField = typeof(RollerGroup).GetField("rollers", BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var f in ob.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance).Where(f => f.FieldType == typeof(RollerGroup)))
                {
                    var g = f.GetValue(ob) as RollerGroup;
                    var inst = g != null ? rollersField?.GetValue(g) as RollerGroup.RollerInstance[] : null;
                    foreach (var ri in inst ?? Array.Empty<RollerGroup.RollerInstance>())
                        if (ri?.GetInteractionRoller() is InteractionRoller ir) groupOf[ir] = f.Name + (ri.flipped ? " (flipped)" : "");
                }
                var rpmField = typeof(InteractionRoller).GetField("rpm", BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var ir in robot.GetComponentsInChildren<InteractionRoller>(true))
                    sb.Append(string.Format(inv, "roller {0} [{1}] pos {2} axis {3} r {4:F3} len {5:F3} rpm {6:F0}{7}",
                        RelPath(robot, ir.transform), groupOf.TryGetValue(ir, out var gn) ? gn : "-", V(robot.InverseTransformPoint(ir.transform.position)),
                        V(robot.InverseTransformDirection(ir.transform.right)), ir.EditorRadius, ir.EditorLength, rpmField != null ? (float)rpmField.GetValue(ir) : 0f, "\n"));
                foreach (var gj in robot.GetComponentsInChildren<GenericJoint>(true))
                {
                    var cj = gj.GetComponent<ConfigurableJoint>();
                    sb.Append($"joint {RelPath(robot, gj.transform)}: origin {V(robot.InverseTransformPoint(gj.transform.position))}" +
                              (cj != null ? $" anchor {V(robot.InverseTransformPoint(gj.transform.TransformPoint(cj.anchor)))} axis {V(robot.InverseTransformDirection(gj.transform.TransformDirection(cj.axis)))}" : "") + "\n");
                }
                var rb = robot.GetComponent<Rigidbody>();
                sb.Append($"robot root: rigidbody centre of mass {(rb != null ? V(rb.centerOfMass) : "-")}" + "\n");
                string path = $"Logs/{ActiveRobot}Geometry.txt";
                File.WriteAllText(path, sb.ToString());
                return "Wrote " + path;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>Saves InteractionRoller fields ("field=value;...") onto the active robot's first shooter wheel (the
        /// first roller of its shooterWheels / flywheel RollerGroup) in the prefab.</summary>
        public static string SetShooterWheel(string spec)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            if (string.IsNullOrWhiteSpace(spec)) return "ERROR: job shooterWheelSet is empty";
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var ob = root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
                if (ob == null) return $"ERROR: no {ActiveRobot} component";
                const BindingFlags np = BindingFlags.Instance | BindingFlags.NonPublic;
                var group = (ob.GetType().GetField("shooterWheels", np) ?? ob.GetType().GetField("flywheel", np))?.GetValue(ob) as RollerGroup;
                var inst = group != null ? typeof(RollerGroup).GetField("rollers", np)?.GetValue(group) as RollerGroup.RollerInstance[] : null;
                var wheel = inst?.Select(i => i?.GetInteractionRoller()).FirstOrDefault(r => r != null);
                if (wheel == null) return "ERROR: no shooter wheel InteractionRoller";
                var so = new SerializedObject(wheel);
                var notes = new List<string>();
                foreach (string part in spec.Split(';'))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = part.Substring(0, eq).Trim(), v = part.Substring(eq + 1).Trim();
                    var prop = so.FindProperty(k);
                    if (prop == null) { notes.Add($"{k}: no such field"); continue; }
                    string was;
                    switch (prop.propertyType)
                    {
                        case SerializedPropertyType.Enum:
                            was = prop.enumNames[prop.enumValueIndex];
                            int idx = Array.FindIndex(prop.enumNames, n => n.Equals(v, StringComparison.OrdinalIgnoreCase));
                            if (idx < 0) { notes.Add($"{k}: no value {v}"); continue; }
                            prop.enumValueIndex = idx; break;
                        case SerializedPropertyType.Boolean:
                            was = prop.boolValue.ToString(); prop.boolValue = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                        default:
                            was = prop.floatValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            prop.floatValue = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture); break;
                    }
                    notes.Add($"{k} {was} -> {v}");
                }
                so.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(root, RobotPrefabPath);
                return $"SAVED {RobotPrefabPath}: shooter wheel {RelPath(ob.transform, wheel.transform)}: {string.Join(", ", notes)}";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Active robot: every collider within 0.35 m (y/z) of the first shooter wheel's axle, robot-local AABB, with
        /// its x extent called out so left/right asymmetry across the shooter shows. Writes Logs/{robot}ShooterColliders.txt.
        /// </summary>
        public static string DumpShooterColliders()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var ob = root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
                if (ob == null) return $"ERROR: no {ActiveRobot} component";
                var robot = ob.transform;
                const BindingFlags np = BindingFlags.Instance | BindingFlags.NonPublic;
                var group = (ob.GetType().GetField("shooterWheels", np) ?? ob.GetType().GetField("flywheel", np))?.GetValue(ob) as RollerGroup;
                var inst = group != null ? typeof(RollerGroup).GetField("rollers", np)?.GetValue(group) as RollerGroup.RollerInstance[] : null;
                var wheel = inst?.Select(i => i?.GetInteractionRoller()).FirstOrDefault(r => r != null);
                if (wheel == null) return "ERROR: no shooter wheel";
                Vector3 axle = robot.InverseTransformPoint(wheel.transform.position);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string V(Vector3 p) => string.Format(inv, "({0:F3},{1:F3},{2:F3})", p.x, p.y, p.z);
                var rows = new List<(float x0, string line)>();
                foreach (var c in robot.GetComponentsInChildren<Collider>(true))
                {
                    var pts = new List<Vector3>();
                    if (c is BoxCollider b)
                        for (int k = 0; k < 8; k++)
                        {
                            var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                            pts.Add(robot.InverseTransformPoint(c.transform.TransformPoint(b.center + Vector3.Scale(o, b.size))));
                        }
                    else if (c is CapsuleCollider cap)
                    {
                        Vector3 ax = cap.direction == 0 ? Vector3.right : cap.direction == 1 ? Vector3.up : Vector3.forward;
                        float half = Mathf.Max(0f, cap.height * 0.5f - cap.radius);
                        float r = cap.radius * Mathf.Max(Mathf.Abs(c.transform.lossyScale.x), Mathf.Abs(c.transform.lossyScale.y), Mathf.Abs(c.transform.lossyScale.z));
                        foreach (float sg in new[] { -1f, 1f })
                        {
                            var e = robot.InverseTransformPoint(c.transform.TransformPoint(cap.center + ax * (sg * half)));
                            pts.Add(e - Vector3.one * r); pts.Add(e + Vector3.one * r);
                        }
                    }
                    else if (c is SphereCollider sph)
                    {
                        var e = robot.InverseTransformPoint(c.transform.TransformPoint(sph.center));
                        float r = sph.radius * Mathf.Abs(c.transform.lossyScale.x);
                        pts.Add(e - Vector3.one * r); pts.Add(e + Vector3.one * r);
                    }
                    else if (c is MeshCollider mc && mc.sharedMesh != null)
                    {
                        var bb = mc.sharedMesh.bounds;
                        for (int k = 0; k < 8; k++)
                        {
                            var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                            pts.Add(robot.InverseTransformPoint(c.transform.TransformPoint(bb.center + Vector3.Scale(o, bb.size))));
                        }
                    }
                    if (pts.Count == 0) continue;
                    Vector3 mn = pts.Aggregate(Vector3.Min), mx = pts.Aggregate(Vector3.Max);
                    if (mx.y < axle.y - 0.35f || mn.y > axle.y + 0.35f || mx.z < axle.z - 0.35f || mn.z > axle.z + 0.35f) continue;
                    bool act = c.enabled && c.gameObject.activeInHierarchy;
                    rows.Add((mn.x, string.Format(inv, "{0}{1} {2} | x {3:F3}..{4:F3} y {5:F3}..{6:F3} z {7:F3}..{8:F3} | layer {9} mat {10}{11}",
                        act ? "" : "[off] ", c.GetType().Name.Replace("Collider", ""), RelPath(robot, c.transform), mn.x, mx.x, mn.y, mx.y, mn.z, mx.z,
                        LayerMask.LayerToName(c.gameObject.layer), c.sharedMaterial != null ? c.sharedMaterial.name : "-", c.isTrigger ? " trigger" : "")));
                }
                var sb = new StringBuilder($"shooter wheel {RelPath(robot, wheel.transform)} axle robot-local {V(axle)}, r {wheel.EditorRadius:F3}, length {wheel.EditorLength:F3} (x {axle.x - wheel.EditorLength / 2f:F3}..{axle.x + wheel.EditorLength / 2f:F3})" + "\n");
                foreach (var r in rows.OrderBy(r => r.line)) sb.Append(r.line).Append("\n");
                foreach (var ir in robot.GetComponentsInChildren<InteractionRoller>(true))
                {
                    var p = robot.InverseTransformPoint(ir.transform.position);
                    if (Mathf.Abs(p.y - axle.y) > 0.35f || Mathf.Abs(p.z - axle.z) > 0.35f) continue;
                    sb.Append(string.Format(inv, "roller {0}: centre {1}, x {2:F3}..{3:F3}, r {4:F3}", RelPath(robot, ir.transform), V(p),
                        p.x - ir.EditorLength / 2f, p.x + ir.EditorLength / 2f, ir.EditorRadius)).Append("\n");
                }
                string path = $"Logs/{ActiveRobot}ShooterColliders.txt";
                File.WriteAllText(path, sb.ToString());
                return $"Wrote {path} ({rows.Count} colliders)";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Active robot: moves the inner x face (the one nearer the robot's centre line) of the box collider at
        /// <paramref name="path"/> to robot-local x = <paramref name="innerX"/>, keeping the outer face, and saves.
        /// </summary>
        public static string TrimBoxInnerX(string path, float innerX)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            if (string.IsNullOrWhiteSpace(path)) return "ERROR: job trimBoxPath is empty";
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var ob = root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
                if (ob == null) return $"ERROR: no {ActiveRobot} component";
                var robot = ob.transform;
                var boxes = robot.GetComponentsInChildren<BoxCollider>(true).Where(b => RelPath(robot, b.transform) == path).ToList();
                if (boxes.Count != 1) return $"ERROR: {boxes.Count} box colliders at {path}";
                var box = boxes[0];
                Vector3[] axes = { Vector3.right, Vector3.up, Vector3.forward };
                int ai = Enumerable.Range(0, 3).OrderByDescending(i => Mathf.Abs(robot.InverseTransformDirection(box.transform.TransformDirection(axes[i])).x)).First();
                Vector3 rv = robot.InverseTransformVector(box.transform.TransformVector(axes[ai]));   // one local unit along that axis, robot frame
                if (Mathf.Abs(rv.x) < 0.9f * rv.magnitude) return "ERROR: the box isn't aligned with the robot's x axis";
                float Corner(float sign) => robot.InverseTransformPoint(box.transform.TransformPoint(box.center + axes[ai] * (sign * box.size[ai] * 0.5f))).x;
                float xa = Corner(-1f), xb = Corner(1f);
                float lo = Mathf.Min(xa, xb), hi = Mathf.Max(xa, xb);
                bool rightSide = Mathf.Abs(hi) > Mathf.Abs(lo);
                float inner = rightSide ? lo : hi, outer = rightSide ? hi : lo;
                if ((rightSide && innerX >= outer) || (!rightSide && innerX <= outer)) return $"ERROR: {innerX:F3} is past the outer face {outer:F3}";
                float newWidth = Mathf.Abs(outer - innerX);
                float unitX = Mathf.Abs(rv.x);
                float centreShift = ((innerX + outer) * 0.5f - (inner + outer) * 0.5f) / rv.x;   // in local units along the axis
                var size = box.size; size[ai] = newWidth / unitX; box.size = size;
                var centre = box.center; centre[ai] += centreShift; box.center = centre;
                float na = Corner(-1f), nb = Corner(1f);
                PrefabUtility.SaveAsPrefabAsset(root, RobotPrefabPath);
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "SAVED {0}: {1} x {2:F3}..{3:F3} -> {4:F3}..{5:F3}", RobotPrefabPath, path, lo, hi, Mathf.Min(na, nb), Mathf.Max(na, nb));
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private const string RampStopName = "Ramp Bumper Stop";

        /// <summary>
        /// The front bumper's collider (collider-complex-5454-26-P-110001/collider-box (4)) tops out at y 0.108, about
        /// 3 cm below the visible bumper (y 0.140), so the sprung ramp sank into the bumper as it swung over it. This adds
        /// a box under Drive/collider filling that gap (robot-local x -0.42..0.42, y 0.108..0.142, z 0.370..0.432) that
        /// excludes the fuel layers, so ball pickup over the bumper is unchanged; the intake arm ignores it like any
        /// other chassis collider (IgnoreSelfCollisions) and the ramp rests on it. Also sets the ramp body to
        /// continuous-speculative collision so its 3 mm plates don't tunnel when the arm swings fast.
        /// </summary>
        public static string SetupRampBumperStop()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                var robot = ob != null ? ob.transform : root.transform;
                var parent = robot.Find("Drive/collider");
                if (parent == null) return "ERROR: Drive/collider not found";
                var t = parent.Find(RampStopName);
                if (t == null)
                {
                    t = new GameObject(RampStopName).transform;
                    t.SetParent(parent, false);
                }
                t.gameObject.layer = parent.Find("Box (35)") != null ? parent.Find("Box (35)").gameObject.layer : 0;
                Vector3 lo = new Vector3(-0.42f, 0.108f, 0.370f), hi = new Vector3(0.42f, 0.142f, 0.432f);
                t.position = robot.TransformPoint((lo + hi) * 0.5f);
                t.rotation = robot.rotation;
                t.localScale = Vector3.one;
                Vector3 ls = t.lossyScale;
                // a box from the backing board out to where the bumper's front starts to round, and a capsule along the
                // front-top edge, so the ramp tip swinging in from the front slides up over the bumper instead of
                // catching on a square corner
                float edgeR = (hi.y - lo.y) * 0.5f;
                Vector3 c0 = (lo + hi) * 0.5f;
                var box = t.GetComponent<BoxCollider>();
                if (box == null) box = t.gameObject.AddComponent<BoxCollider>();
                float boxFront = hi.z - edgeR;
                box.center = new Vector3(0f, 0f, ((lo.z + boxFront) * 0.5f - c0.z) / Mathf.Abs(ls.z));
                box.size = new Vector3((hi.x - lo.x) / Mathf.Abs(ls.x), (hi.y - lo.y) / Mathf.Abs(ls.y), (boxFront - lo.z) / Mathf.Abs(ls.z));
                var cap = t.GetComponent<CapsuleCollider>();
                if (cap == null) cap = t.gameObject.AddComponent<CapsuleCollider>();
                cap.direction = 0;
                cap.center = new Vector3(0f, 0f, (boxFront - c0.z) / Mathf.Abs(ls.z));
                cap.radius = edgeR / Mathf.Abs(ls.y);
                cap.height = (hi.x - lo.x) / Mathf.Abs(ls.x);
                int fuelMask = 0;
                var fuel = AssetDatabase.LoadAssetAtPath<GameObject>(FuelPrefabPath);
                if (fuel != null) foreach (var c in fuel.GetComponentsInChildren<Collider>(true)) fuelMask |= 1 << c.gameObject.layer;
                for (int l = 0; l < 32; l++)
                {
                    string n = LayerMask.LayerToName(l);
                    if (!string.IsNullOrEmpty(n) && (n.StartsWith("GamePiece") || n == "Fuel")) fuelMask |= 1 << l;
                }
                box.excludeLayers = fuelMask;
                cap.excludeLayers = fuelMask;
                string rbNote = "";
                var pivot = typeof(global::Obsidian).GetField("intakeRampPivot", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Transform;
                var rrb = pivot != null ? pivot.GetComponent<Rigidbody>() : null;
                if (rrb != null) { rrb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative; rbNote = ", ramp body ContinuousSpeculative"; }
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                var names = Enumerable.Range(0, 32).Where(l => (fuelMask & (1 << l)) != 0).Select(LayerMask.LayerToName);
                return $"SAVED {PrefabPath}: '{RampStopName}' under Drive/collider, excludes {string.Join("/", names)}{rbNote}";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// Sets Obsidian.rampIgnoreParts to Drive/collider/Smooth Hopper Wall (the ramp's side arms slide beside it as
        /// the intake retracts) and gives every intake-ramp collider without a physic material the frictionless
        /// "Obsidian Intake Ramp" material (with friction the ramp wedges and its hinge stretches). Saves the prefab.
        /// </summary>
        public static string SetupRampPassThrough()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                if (ob == null) return "ERROR: no Obsidian component";
                var robot = ob.transform;
                var wall = robot.Find("Drive/collider/Smooth Hopper Wall");
                if (wall == null) return "ERROR: Drive/collider/Smooth Hopper Wall not found";
                var so = new SerializedObject(ob);
                var prop = so.FindProperty("rampIgnoreParts");
                if (prop == null) return "ERROR: Obsidian has no rampIgnoreParts field (recompile first)";
                prop.arraySize = 1;
                prop.GetArrayElementAtIndex(0).objectReferenceValue = wall;
                so.ApplyModifiedPropertiesWithoutUndo();
                var pivot = typeof(global::Obsidian).GetField("intakeRampPivot", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(ob) as Transform;
                string matPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian Intake Ramp.physicMaterial";
                var mat = AssetDatabase.LoadAssetAtPath<PhysicMaterial>(matPath);
                int set = 0;
                if (pivot != null && mat != null)
                    foreach (var c in pivot.GetComponentsInChildren<Collider>(true))
                        if (c.sharedMaterial == null) { c.sharedMaterial = mat; set++; }
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return $"SAVED {PrefabPath}: rampIgnoreParts = [{RelPath(robot, wall)}], '{(mat != null ? mat.name : "MISSING " + matPath)}' on {set} ramp collider(s)";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>Points Obsidian.hopperInfeedRoller at the front cross roller ("Spindexer Roller (8)") and saves.</summary>
        public static string SetupFeed()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var ob = root.GetComponentInChildren<global::Obsidian>(true);
                if (ob == null) return "ERROR: no Obsidian component";
                var roller = ob.GetComponentsInChildren<InteractionRoller>(true).FirstOrDefault(r => r.name == "Spindexer Roller (8)");
                if (roller == null) return "ERROR: 'Spindexer Roller (8)' not found";
                var so = new SerializedObject(ob);
                var prop = so.FindProperty("hopperInfeedRoller");
                if (prop == null) return "ERROR: Obsidian has no hopperInfeedRoller field (recompile first)";
                prop.objectReferenceValue = roller;
                so.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return $"SAVED {PrefabPath}: hopperInfeedRoller = {roller.name}";
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>Adds (or updates) the Rigidbody and HingeJoint that make the intake ramp a sprung linkage.</summary>
        public static string SetupSprungRamp(MapJob job)
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var robot = root.GetComponentInChildren<global::Obsidian>(true)?.transform ?? root.transform;
                var ramp = robot.Find("Intake Arm Offset/Intake Arm/Intake Ramp Pivot");
                var arm = robot.Find("Intake Arm Offset/Intake Arm");
                var armRb = arm != null ? arm.GetComponent<Rigidbody>() : null;
                if (ramp == null || armRb == null) return "ERROR: ramp pivot or intake arm Rigidbody not found";
                // explicit null checks: in the Editor GetComponent returns a "fake null" that ?? doesn't catch
                var rb = ramp.GetComponent<Rigidbody>();
                if (rb == null) rb = ramp.gameObject.AddComponent<Rigidbody>();
                rb.mass = job.rampMass;
                rb.useGravity = true;
                rb.isKinematic = false;
                rb.interpolation = RigidbodyInterpolation.None;
                rb.collisionDetectionMode = CollisionDetectionMode.Discrete;
                var hinge = ramp.GetComponent<HingeJoint>();
                if (hinge == null) hinge = ramp.gameObject.AddComponent<HingeJoint>();
                hinge.connectedBody = armRb;
                hinge.anchor = Vector3.zero;
                hinge.axis = Vector3.right;   // the old code folded it about its local X
                hinge.autoConfigureConnectedAnchor = true;
                hinge.enableCollision = false;
                hinge.useSpring = true;
                hinge.spring = new JointSpring { spring = job.rampSpring, damper = job.rampDamper, targetPosition = job.rampTarget };
                hinge.useLimits = job.rampUseLimits;
                hinge.limits = new JointLimits { min = job.rampLimitMin, max = job.rampLimitMax };
                hinge.useMotor = false;
                string matNote = "";
                if (job.rampColliderFriction >= 0f)
                {
                    string mpath = Path.GetDirectoryName(ArcMaterialPath).Replace('\\', '/') + "/Obsidian Intake Ramp.physicMaterial";
                    var m = AssetDatabase.LoadAssetAtPath<PhysicMaterial>(mpath);
                    if (m == null) { m = new PhysicMaterial("Obsidian Intake Ramp"); AssetDatabase.CreateAsset(m, mpath); }
                    m.dynamicFriction = job.rampColliderFriction;
                    m.staticFriction = job.rampColliderFriction;
                    m.bounciness = 0f;
                    m.frictionCombine = PhysicMaterialCombine.Minimum;
                    m.bounceCombine = PhysicMaterialCombine.Minimum;
                    EditorUtility.SetDirty(m);
                    AssetDatabase.SaveAssets();
                    int n = 0;
                    foreach (var c in ramp.GetComponentsInChildren<Collider>(true)) { if (c.isTrigger) continue; c.sharedMaterial = m; n++; }
                    matNote = $", {n} ramp collider(s) friction {job.rampColliderFriction}";
                }
                PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "SAVED {0}: ramp Rigidbody {1:F2} kg, HingeJoint on intake arm, spring {2} damper {3} target {4}, limits {5} {6}..{7}{8}",
                    PrefabPath, job.rampMass, job.rampSpring, job.rampDamper, job.rampTarget, job.rampUseLimits ? "on" : "off", job.rampLimitMin, job.rampLimitMax, matNote);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        public static string GetStatus() => _runner != null ? _runner.StatusSummary : _lastStatus;

        public static string Stop()
        {
            Time.timeScale = 1f;
            if (_runner != null)
            {
                UnityEngine.Object.DestroyImmediate(_runner.gameObject);
                _runner = null;
            }
            _lastStatus = "Stopped";
            return _lastStatus;
        }

        public static string ApplyFit()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode before applying prefab edits";
            if (!File.Exists(FitPath)) return "ERROR: " + FitPath + " not found (run the auto map first)";
            var fit = JsonUtility.FromJson<FitResult>(File.ReadAllText(FitPath));
            if (fit == null || fit.points == null || fit.points.Count == 0) return "ERROR: fit has no points";

            var pts = fit.points.Where(p => p.ok).OrderBy(p => p.interpDistance).ToList();
            if (pts.Count < 2) return $"ERROR: only {pts.Count} usable point(s) in the fit, not applying";

            var stage = PrefabStageUtility.OpenPrefab(RobotPrefabPath);
            if (stage == null) return "ERROR: could not open " + RobotPrefabPath;
            GameObject root = stage.prefabContentsRoot;
            var robot = root.GetComponents<MonoBehaviour>().FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
            if (robot == null) return $"ERROR: {ActiveRobot} component missing";

            var so = new SerializedObject(robot);
            var fw = so.FindProperty("flywheelInterpolation.interpolationMap");
            var hd = so.FindProperty("hoodInterpolation.interpolationMap");
            fw.arraySize = pts.Count;
            hd.arraySize = pts.Count;
            for (int i = 0; i < pts.Count; i++)
            {
                fw.GetArrayElementAtIndex(i).FindPropertyRelative("distance").floatValue = pts[i].interpDistance;
                fw.GetArrayElementAtIndex(i).FindPropertyRelative("value").floatValue = pts[i].rpm;
                hd.GetArrayElementAtIndex(i).FindPropertyRelative("distance").floatValue = pts[i].interpDistance;
                hd.GetArrayElementAtIndex(i).FindPropertyRelative("value").floatValue = pts[i].hood;
            }

            var tofPts = pts.Where(p => p.tof > 0.05f).OrderBy(p => p.horizDistance).ToList();
            if (tofPts.Count >= 2 && so.FindProperty("tofByDistance") != null)
            {
                var tof = so.FindProperty("tofByDistance");
                tof.arraySize = tofPts.Count;
                for (int i = 0; i < tofPts.Count; i++)
                    tof.GetArrayElementAtIndex(i).vector2Value = new Vector2(tofPts[i].horizDistance, tofPts[i].tof);
            }

            string turretNote = "";
            // the map is fitted with the shot trims at neutral (see MapperRunner.NeutralTrims), so reset them with it
            foreach (var (prop, neutral) in new[] { ("flywheelScale", 1f), ("flywheelOffsetRpm", 0f), ("hoodOffsetDegrees", 0f) })
            {
                var tp = so.FindProperty(prop);
                if (tp == null || Mathf.Approximately(tp.floatValue, neutral)) continue;
                turretNote += $", {prop} {tp.floatValue:0.###} -> {neutral:0.###}";
                tp.floatValue = neutral;
            }
            if (fit.setTurretOffset && so.FindProperty("turret")?.objectReferenceValue is GenericTurret turret)
            {
                var tSo = new SerializedObject(turret);
                var off = tSo.FindProperty("angleOffset");
                turretNote = $", turret angleOffset {off.floatValue:F1} -> {fit.turretAngleOffset:F1}";
                off.floatValue = fit.turretAngleOffset;
                tSo.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.RecordPrefabInstancePropertyModifications(turret);
            }

            so.ApplyModifiedPropertiesWithoutUndo();
            PrefabUtility.RecordPrefabInstancePropertyModifications(robot);
            PrefabUtility.SaveAsPrefabAsset(root, RobotPrefabPath, out bool saved);
            if (saved) stage.ClearDirtiness();
            StageUtility.GoToMainStage();
            return saved
                ? $"SAVED {RobotPrefabPath}: {pts.Count} map point(s), {(tofPts.Count >= 2 && so.FindProperty("tofByDistance") != null ? tofPts.Count : 0)} time-of-flight point(s){turretNote}"
                : "ERROR: save failed";
        }

        /// <summary>Writes the pass fit (Logs/{Robot}ShotMapper_PassFit.json) into the active robot's pass interpolation tables.</summary>
        public static string ApplyPassFit()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode before applying prefab edits";
            if (!File.Exists(PassFitPath)) return "ERROR: " + PassFitPath + " not found (run passmap first)";
            var fit = JsonUtility.FromJson<FitResult>(File.ReadAllText(PassFitPath));
            var pts = fit?.points?.Where(p => p.ok).OrderBy(p => p.interpDistance).ToList();
            if (pts == null || pts.Count < 2) return $"ERROR: only {pts?.Count ?? 0} usable pass point(s), not applying";
            var root = PrefabUtility.LoadPrefabContents(RobotPrefabPath);
            try
            {
                var robot = root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(m => m != null && m.GetType().Name == ActiveRobot);
                if (robot == null) return $"ERROR: {ActiveRobot} component missing";
                var so = new SerializedObject(robot);
                var fw = so.FindProperty("passFlywheelInterpolation.interpolationMap");
                var hd = so.FindProperty("passHoodInterpolation.interpolationMap");
                if (fw == null || hd == null) return $"ERROR: {ActiveRobot} has no pass interpolation fields (recompile first)";
                fw.arraySize = pts.Count;
                hd.arraySize = pts.Count;
                for (int i = 0; i < pts.Count; i++)
                {
                    fw.GetArrayElementAtIndex(i).FindPropertyRelative("distance").floatValue = pts[i].interpDistance;
                    fw.GetArrayElementAtIndex(i).FindPropertyRelative("value").floatValue = pts[i].rpm;
                    hd.GetArrayElementAtIndex(i).FindPropertyRelative("distance").floatValue = pts[i].interpDistance;
                    hd.GetArrayElementAtIndex(i).FindPropertyRelative("value").floatValue = pts[i].hood;
                }
                so.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(root, RobotPrefabPath);
                return $"SAVED {RobotPrefabPath}: {pts.Count} pass point(s): " + string.Join(", ", pts.Select(p => $"{p.interpDistance:F2} m {p.rpm:F0} rpm hood {p.hood:F0}"));
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        // ---- Settings & results ----
        [Serializable]
        public class MapJob
        {
            public string alliance = "Blue";
            public float timeScale = 2f;
            public float settleSeconds = 0.9f;
            public float ballInterval = 0.35f;
            public float postLastBallWait = 2.0f;
            // robot-local spawn point: inside the kicker loop, so the rollers carry the ball straight up into the shooter
            public Vector3 ballSpawnLocal = new Vector3(-0.127f, 0.256f, -0.076f);
            // feed balls through the hopper (as in a match) instead of straight into the kicker loop
            public bool feedFromHopper = false;
            public Vector3 hopperDropLocal = new Vector3(0.05f, 0.42f, 0.22f);
            public float hopperExtraWait = 4.0f;
            public bool deployIntakeOnce = true;
            // horizontal turret-to-hub distances (m), measured straight out from the hub into the alliance zone
            public float[] distances = { 2.0f, 2.3f, 2.8f, 3.3f, 3.8f, 4.2f };
            public float lateralOffset = 0f;   // m sideways from the hub centre line
            public float robotYawDeg = 0f;
            public float[] hoodAngles = { 0f, 8f, 16f, 24f, 32f };
            public float rpmStart = 4200f;
            public float rpmStep = 400f;
            public float rpmMin = 1200f;
            public float rpmMax = 7200f;
            public int sweepBalls = 2;
            public int verifyBalls = 6;
            public int minScoredToAccept = 4;   // a verify volley must score at least this many to become a map point
            public int refineSteps = 3;         // bracket-narrowing volleys before the verify volley
            public int refineBalls = 3;
            public float refineMinGap = 60f;    // rpm: stop refining once the bracket is this narrow

            // One hood angle per distance (same order as distances), flatter for longer shots, so neighbouring map
            // points are the same kind of shot. If the scheduled angle can't score, +/- tolerance is tried.
            public bool useHoodSchedule = true;
            public float[] hoodSchedule = { 16f, 16f, 18f, 20f, 24f, 24f };
            public float hoodScheduleTolerance = 4f;
            // no map point above this hood angle: from 26 up, shots exit ~0.45 m to the right and sometimes jam at the kicker
            public float hoodMax = 24f;

            // aim calibration before mapping (centres the sideways miss by adjusting the turret's angleOffset)
            public bool calibrateAim = true;
            public float aimCalDistance = 2.3f;
            public float aimCalRpm = 3000f;
            public float aimCalHood = 20f;
            public float aimCalProbeDeg = 4f;
            public int aimCalBalls = 6;
            public float[] aimCalYaws = { 0f, 90f, 180f, 270f };
            // calibrate on the sideways landing miss (true) rather than the launch direction just past the hood
            public bool aimCalOnLanding = true;

            // test spots: straight out from the hub when that's clear, otherwise swung sideways (up to
            // maxLineAngleDeg) until neither the robot nor the shot path comes near the climb tower
            public bool avoidTower = true;
            public float towerClearance = 0.8f;      // m between the robot centre and the tower
            public float shotPathClearance = 0.35f;  // m between the turret-to-hub line and the tower
            public float maxLineAngleDeg = 70f;
            // turret spots farther than this from the field centre line (m) are rejected: the carpet bounds reach
            // past the alliance wall (x = +/-8.27), so without this long-range spots land inside the wall
            public float maxAbsX = 7.8f;

            // speed probe (Tools > Obsidian Shot Mapper > Run Speed Probe): rebuilds the hood arc with each variant
            // and fires probeBalls from each probe case, logging exit speed, pitch and whether the ball launched
            public int probeBalls = 4;
            public float[] probeDistances = { 3.3f, 3.8f, 4.3f };
            public float[] probeHoods = { 24f, 30f, 32f };
            public float[] probeRpms = { 3000f, 4000f, 5000f };
            public string[] probeVariants =
            {
                "baseline",
                "hoodArcFriction=1.0",
                "hoodArcFriction=1.5",
                "hoodArcFlareEndAngle=-20",
                "hoodArcEntryRadius=0.215",
                "hoodArcEndAngle=25",
                "motor=Unstable",
            };

            // handoff probe (Tools > Obsidian Shot Mapper > Run Handoff Probe): one spot, rpm and hood fired at several
            // robot headings, so the turret meets the chassis-mounted kicker at a different angle each time. Logs exit
            // speed per heading, the ball's state when it reaches the shooter wheel, and which colliders it rubbed.
            // Variants are "field=value" on Obsidian (float, int or bool), applied before the headings are fired.
            public float handoffDistance = 3.3f;
            public float handoffRpm = 2871f;
            public float handoffHood = 24f;
            public int handoffBalls = 4;
            public float[] handoffYaws = { 0f, 45f, 90f, 135f, 180f, 225f, 270f, 315f };
            public string[] handoffVariants = { "baseline" };
            public bool handoffFromHopper = false;
            // accessories built on the arc before "bakearc" records it, e.g. "rails=1;railGap=0.003;cope=1;copeLen=0.08"
            public string bakeAccessories = "";
            // '|'-separated path suffixes of extra robot colliders to switch off in the bake (e.g. side-plate clusters in the ball path)
            public string bakeDisable = "";
            // "rebuildrails" (edit mode): heading rails and cope hood laid out on the CAD hood, all in the hood joint's
            // frame (x = flywheel shaft). Ball-centre radius = where the ball's centre rides, from the shaft.
            public float railLaneCenterX = -0.005f;   // centre of the lane between the hood side plates 5102/5104
            public float railSpacingCad = 0.110f;     // rail axis to rail axis, across the lane
            public float railRadiusCad = 0.026f;
            public float railRideRadius = 0.124f;     // ball centre on the hood (old arc: 0.125)
            public float railFlareRideRadius = 0.165f;// ball centre at the entry
            public float railStartDeg = -40f;         // entry (ball comes up from the kicker)
            public float railFlareEndDeg = -17f;      // where the CAD hood plate 5107 starts
            public float railEndDeg = 27f;            // where the CAD hood plate 5107 ends
            public int railCountCad = 8;
            public float copeLenCad = 0.08f;
            public float copeWidthCad = 0.162f;       // lane width between the hood side plates
            public float copeThicknessCad = 0.01f;
            // "rampsetup" (edit mode): sprung intake ramp per docs.mosimulator.com (Physics > Linkages > Sprung Linkage):
            // a HingeJoint on the ramp pivot, connected to the intake arm, spring 15 / damper 5, target = start angle * -1
            public float rampMass = 0.5f;
            public float rampSpring = 15f;
            public float rampDamper = 5f;
            public float rampTarget = 0f;
            public bool rampUseLimits = true;
            public float rampLimitMin = -60f;
            public float rampLimitMax = 60f;
            // friction on the ramp's colliders (< 0 leaves them alone); with friction the ramp wedges on the bumper
            public float rampColliderFriction = 0f;
            // "ramptest" variants: ';'-separated rampFriction= (ramp collider friction), rampSpring=, rampDamper=,
            // rampLimitMin=, rampLimitMax=, ignore= ('|'-separated chassis collider path suffixes the ramp ignores)
            public string[] rampTestVariants = { "base" };
            // "disabletest" variants: ";"-separated joint:<GameObject name>.<GenericJoint field>=v
            public string[] disableTestVariants = { "base" };
            public float disableSeconds = 3f;
            // "climbtest" variants: ";"-separated com=x|y|z (root centre of mass, robot-local m),
            // layer=<path substring> (puts matching robot colliders on the Robot layer for the run)
            public string[] climbVariants = { "base" };
            public float climbHoldSeconds = 5f;
            // pass lookup table ("passmap"): distances (m, turret to the closest pass node), one hood angle per distance,
            // landing tolerance along the aim line and sideways
            public float[] passDistances = { 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f };
            public float[] passHoodSchedule = { 18f, 20f, 22f, 24f, 26f, 28f, 30f, 32f };
            public float passRpmStart = 1800f;
            public int passSweepBalls = 2;
            public int passVerifyBalls = 4;
            public int passIterations = 6;
            public float passTolerance = 0.5f;
            public float passLatTolerance = 0.8f;
            public float passPostWait = 3.5f;
            public float passMaxLineAngleDeg = 60f;
            public float passNeutralMaxX = 3.3f;
            public float passHoodMax = 34f;
            // pass volleys with a full hopper fed by the robot (intake deployed), instead of balls dropped at the wheel
            public bool passUseHopper = false;
            // hood range for the map; hoodDirection +1 when a larger angle is a flatter shot (Obsidian), -1 when a
            // more negative angle is flatter (BombSquad), so the map never steps back to a steeper hood as range grows
            public float hoodMin = 0f;
            // hopper drop pattern: three across (hopperColStep) per row, rows hopperRowStep apart (Obsidian stacks them up)
            public Vector3 hopperColStep = new Vector3(0.09f, 0f, 0f);
            public Vector3 hopperRowStep = new Vector3(0f, 0.17f, 0f);
            // "hoodtest": hood targets to step through, and hoodPid variants ("kP=6;kI=1;Isaturation=2;Max=8")
            public float[] hoodTestAngles = { -20f, -10f, 0f, 6f, 10f };
            public string[] hoodTestVariants = { "base" };
            public float hoodTestRpm = 4000f;
            // "speedtest": exit speed vs rpm at one hood angle and distance, per shooter-wheel variant
            // ("field=value;..." InteractionRoller fields on the first shooter wheel)
            public float[] speedTestRpms = { 2000f, 3000f, 4000f, 6000f };
            public float speedTestHood = 0f;
            public float speedTestDistance = 2.5f;
            public string[] speedTestVariants = { "base" };
            public int speedTestBalls = 2;
            // "boxtrim": move the inner (toward the robot's centre line) x face of this box collider to trimBoxInnerX
            // (robot-local m), keeping its outer face
            public string trimBoxPath = "";
            // full-hopper volleys ("hopperfill" / "hoppermap" / "hopperverify"): balls are placed on this robot-local
            // grid (every x for every z, layer by layer up the y list), the hopper settles, then the robot's own feed
            // shoots it empty
            public float[] hopperFillX = new float[0];
            public float[] hopperFillZ = new float[0];
            public float[] hopperFillY = new float[0];
            public bool hopperDeployIntake = true;
            public float hopperShootSeconds = 25f;
            public int hopperMapIterations = 4;
            public float hopperAcceptFraction = 0.7f;
            public float hopperFillDistance = 2.0f;
            // "hoppermap": hood to use at each of the distances (same order); a negative entry or a short list = the prefab table's hood
            public float[] hopperHoods = new float[0];
            // "hoppermap": first try at each distance = prefab table rpm x this (after a feed change shifts every shot)
            public float hopperStartRpmScale = 1f;
            // "hoppertest": full-hopper volleys at hopperTestDistance with the prefab table, hopperTestRepeats per
            // variant ("obs.<robot field>=v;roller:<GameObject>.<field>=v"), with a per-ball spread breakdown
            public float hopperTestDistance = 3.0f;
            public int hopperTestRepeats = 2;
            public string[] hopperTestVariants = { "base" };
            public float trimBoxInnerX = 0f;
            // "shooterset": InteractionRoller fields saved onto the active robot's first shooter wheel ("motor=Unstable;...")
            public string shooterWheelSet = "";
            // runtime-only hoodPid override for every run ("kP=6;Max=8"), to try a stiffer hood before saving it
            public string hoodPidOverride = "";
            // kicker-spawned balls are spread across this much of the shooter's width (m between the outermost ball
            // centres), in the order centre, left, right, half-left, half-right; 0 = all at ballSpawnLocal
            public float ballSpawnWidth = 0f;
            // test spots must keep the robot's whole bumper footprint (root BoxCollider at the heading it will face)
            // this far inside the field and clear of the towers and the hub
            public bool keepRobotInField = true;
            public float fieldMargin = 0.10f;
            // field walls (half length along x, half width along z, centred on the origin); 0 = use the carpet's bounds,
            // which run well past the walls. Rebuilt: 16.54 m x 8.07 m
            public float fieldHalfLength = 0f;
            public float fieldHalfWidth = 0f;
            public float hoodDirection = 1f;
            // verify distances for robots without the Obsidian verify set (empty: the map distances plus midpoints)
            public float[] verifyDistances = new float[0];
            // "bps": balls per second. Loads the hopper (waves of 6 dropped in, then settle), holds Shoot with the
            // prefab's own map and times every ball that goes through the shooter wheel.
            public float bpsDistance = 3.3f;
            public int[] bpsLoads = { 8, 16, 24 };
            public float[] bpsYaws = { 0f, 90f };
            public float bpsSettleSeconds = 2.0f;
            // the hopper is loaded with the intake stowed (deployed, the idle spindexer reverse rolls balls out the
            // front); "stowed" shoots with it stowed, "deployed" deploys it as Shoot is pressed (agitation runs)
            public string[] bpsIntakeModes = { "stowed", "deployed" };
            public string[] bpsVariants = { "base" };
            // load the hopper on the hopperFill grid (robot-local, inside the hopper under the net) instead of dropping
            // waves of 6 in from above; bpsRepeats runs each load/yaw/mode case that many times
            public bool bpsFillGrid = false;
            // "jamseed": balls placed at these robot-local points (a jam seen in a bps run) while Shoot is held at the
            // bps spot with robot yaw jamSeedYaw, for jamSeedSeconds; each of jamSeedVariants (bps variant syntax, plus
            // "off=<collider path suffix>" and "rollerat:x|y|z:<field>=v" for the roller nearest that robot-local point)
            public Vector3[] jamSeedBalls = new Vector3[0];
            public float jamSeedYaw = 0f;
            public float jamSeedSeconds = 3f;
            public float jamSeedAimSeconds = 1.2f;
            public int jamSeedRepeats = 1;
            public string[] jamSeedVariants = { "base" };
            // with the intake stowed while loading, grid rows past this robot-local z are left out ("full" mode loads
            // with the intake deployed, as after intaking in a match, and uses every row)
            public float bpsStowedFillMaxZ = 0.31f;
            // "intake" mode: balls rolled at the deployed intake from robot-local z bpsIntakeSpawnZ, one every
            // bpsIntakeInterval s across these lanes, while Intake is held
            public float[] bpsIntakeLanes = { -0.18f, 0f, 0.18f };
            public float bpsIntakeSpawnZ = 0.80f;
            public float bpsIntakeRollSpeed = 0.8f;
            public float bpsIntakeInterval = 0.3f;
            public int bpsRepeats = 1;
            public float intakeSlideTiltDeg = 8f;

            // consistency study (Tools > Obsidian Shot Mapper > Run Consistency Study)
            public float studyDistance = 2.3f;
            public float studyRpm = 2435f;
            public float studyHood = 20f;
            public int studyBalls = 8;
            public float studyInterval = 0.35f;
        }

        [Serializable]
        public class FitPoint
        {
            public float horizDistance;
            public float interpDistance;
            public float rpm;
            public float hood;
            public int scored;
            public int fired;
            public float avgDr;
            public float avgDLat;
            public float tof;
            public bool ok;
        }

        [Serializable]
        public class FitResult
        {
            public string alliance;
            public bool setTurretOffset;
            public float turretAngleOffset;
            public bool done;
            public string error = "";
            public List<FitPoint> points = new();
        }

        private class ShotStats
        {
            public int fired, launched, crossed, scored;
            public int loaded, leftInside;          // full-hopper volleys: balls that settled in the hopper / still inside at the end
            public float bps = float.NaN;           // full-hopper volleys: shots per second from first to last launch
            public float medianDr = float.NaN, avgDr = float.NaN, avgDLat = float.NaN, avgTof = float.NaN;
            public float avgSpeed = float.NaN, avgPitch = float.NaN, avgLaunchY = float.NaN, avgYawDeg = float.NaN;
            public float speedStd = float.NaN, pitchStd = float.NaN, drStd = float.NaN;
            public float hoodErrAvg = float.NaN, hoodErrMax = float.NaN, rpmAtLaunchAvg = float.NaN, spinAvg = float.NaN;
            public readonly List<string> perBall = new();
            public float interpDistance, horizDistance;
            public int frames, feedFrames, trenchFrames, wrapFrames;
            public float turretErrSum;
            public string FeedSummary => frames == 0 ? "-" :
                $"feeding {100f * feedFrames / frames:F0}% of frames, trench {100f * trenchFrames / frames:F0}%, wrapping {100f * wrapFrames / frames:F0}%, avg |turret err| {turretErrSum / frames:F1} deg";
            public bool AllShort => launched > 0 && (crossed == 0 || medianDr < 0f);
            public bool Long => crossed > 0 && medianDr > 0f;
        }

        private class MapperRunner : MonoBehaviour
        {
            public string StatusSummary { get; private set; } = "Starting";
            private MapJob _job;
            private readonly FitResult _fit = new();
            private readonly StringBuilder _log = new();
            private readonly List<GameObject> _spawnedBalls = new();

            private Keyboard _vkb;
            private InputAction _actShoot, _actIntake, _actManual, _actPass;
            private bool _holdShoot, _holdIntake;
            private InputSettings.BackgroundBehavior _origBg;
            private InputSettings.EditorInputBehaviorInPlayMode _origEditorInput;
            private bool _inputSaved;

            // robot state
            private RebuiltRobotBase _robot;
            private Type _rt;                       // the robot's component type
            private Transform _aimOrigin;           // turret (Obsidian) or flywheel: shots are measured from here
            private Transform _shaft;               // launch speed is read once the ball is 0.35 m from this
            private float _launchMinY = 0.62f;      // a ball counts as launched above this height over the robot root
            private MethodInfo _hoodAngleMethod;    // the robot's own hood reading if it has one (BombSquad drives its hood flipped)
            private Vector3 _footCenter, _footExt;  // robot-local bumper footprint (root BoxCollider), zero if none
            private Vector3 _aimLocal;              // aim origin in the robot frame
            private float HoodNow() => _hoodAngleMethod != null ? (float)_hoodAngleMethod.Invoke(_robot, null) : (float)_hood.GetAngle();
            private RebuiltRobotBase FindRobot() => FindObjectsByType<RebuiltRobotBase>(FindObjectsSortMode.None).FirstOrDefault(r => r.GetType().Name == ActiveRobot);
            private GenericTurret _turret;
            private GenericJoint _hood;
            private RebuiltInterpolation _fwInterp, _hoodInterp;
            private DistanceValue[] _origFwMap, _origHoodMap;
            private FieldInfo _sortedCacheField, _hoodTargetField;
            private Rigidbody[] _rbs;
            private Vector3[] _relPos;
            private Quaternion[] _relRot;
            private float _spawnY;
            private Vector3 _hubPos;
            // where Step() measures a ball coming down: the hub rim by default, the floor at a pass node when passing
            private Vector3 _tgtPos;
            private float _crossY;
            private HubScoring _hubScoring;
            private GameObject _fuelPrefab;
            private Transform _gpParent;

            private static readonly FieldInfo LastScoredTimeField =
                typeof(RebuiltGamePieceController).GetField("_lastScoredTime", BindingFlags.Instance | BindingFlags.NonPublic);

            private string _mode = "map";
            private readonly List<Bounds> _towerBounds = new();
            private RollerGroup _shooterWheels;
            private Transform _hoodArc;
            private PidConstants _hoodPid;

            public void StartJob(MapJob job, string mode)
            {
                _job = job;
                _mode = mode;
                StartCoroutine(Run());
            }

            private void OnDestroy()
            {
                Time.timeScale = 1f;
                CleanupBalls();
                RestoreMaps();
                if (_vkb != null && _vkb.added)
                {
                    InputSystem.QueueStateEvent(_vkb, new KeyboardState());
                    InputSystem.Update();
                }
                if (_inputSaved)
                {
                    InputSystem.settings.backgroundBehavior = _origBg;
                    InputSystem.settings.editorInputBehaviorInPlayMode = _origEditorInput;
                }
                foreach (var a in new[] { _actShoot, _actIntake, _actManual, _actPass })
                {
                    if (a == null) continue;
                    a.Disable();
                    a.Dispose();
                }
                if (_vkb != null && _vkb.added) InputSystem.RemoveDevice(_vkb);
            }

            // ---------------- main routine ----------------
            private IEnumerator Run()
            {
                Alliance alliance = _job.alliance.Equals("Red", StringComparison.OrdinalIgnoreCase) ? Alliance.Red : Alliance.Blue;
                _fit.alliance = alliance.ToString();
                yield return EnsureSpawned(alliance);
                if (!string.IsNullOrEmpty(_fit.error)) { Finish(); yield break; }

                _robot = FindRobot();
                if (_robot == null) { _fit.error = $"{ActiveRobot} did not spawn"; Finish(); yield break; }
                _rt = _robot.GetType();

                KeepMatchEnabled();
                Time.timeScale = Mathf.Clamp(_job.timeScale, 0.1f, 8f);
                foreach (var gp in FindObjectsByType<RebuiltGamePieceController>(FindObjectsSortMode.None))
                    if (gp != null) Destroy(gp.gameObject);

                const BindingFlags np = BindingFlags.Instance | BindingFlags.NonPublic;
                var t = _rt;
                _hoodAngleMethod = t.GetMethod("HoodAngle", np);
                _turret = t.GetField("turret", np)?.GetValue(_robot) as GenericTurret;
                _hood = t.GetField("hoodJoint", np)?.GetValue(_robot) as GenericJoint;
                _fwInterp = t.GetField("flywheelInterpolation", np)?.GetValue(_robot) as RebuiltInterpolation;
                _hoodInterp = t.GetField("hoodInterpolation", np)?.GetValue(_robot) as RebuiltInterpolation;
                _hoodTargetField = t.GetField("_hoodTarget", np);
                _shooterWheels = (t.GetField("shooterWheels", np) ?? t.GetField("flywheel", np))?.GetValue(_robot) as RollerGroup;
                _hoodArc = t.GetField("_hoodArc", np)?.GetValue(_robot) as Transform ?? _hood?.transform.Find(BakedArcName);
                _hoodPid = t.GetField("hoodPid", np)?.GetValue(_robot) as PidConstants;
                _sortedCacheField = typeof(Interpolation).GetField("_sortedCache", np);
                if ((IsObsidian && _turret == null) || _hood == null || _fwInterp == null || _hoodInterp == null || _shooterWheels == null)
                {
                    _fit.error = $"Could not read turret/hood/interpolation/shooter fields from {ActiveRobot}";
                    Finish();
                    yield break;
                }
                _origFwMap = _fwInterp.interpolationMap;
                _origHoodMap = _hoodInterp.interpolationMap;
                var wheelT = FirstShooterRoller()?.transform;
                _aimOrigin = _turret != null ? _turret.transform : wheelT;
                _shaft = _turret != null ? _hood.transform : wheelT;
                if (_aimOrigin == null || _shaft == null) { _fit.error = "no shooter wheel InteractionRoller"; Finish(); yield break; }
                if (_turret == null) _launchMinY = _aimOrigin.position.y - _robot.transform.position.y + 0.10f;
                _aimLocal = _robot.transform.InverseTransformPoint(_aimOrigin.position);
                if (_robot.GetComponent<BoxCollider>() is BoxCollider foot)
                {
                    Vector3 sc = foot.transform.lossyScale;
                    _footCenter = Vector3.Scale(foot.center, sc);
                    _footExt = Vector3.Scale(foot.size, new Vector3(Mathf.Abs(sc.x), Mathf.Abs(sc.y), Mathf.Abs(sc.z))) * 0.5f;
                }
                {
                    Bounds fb = FieldBounds();
                    _log.AppendLine($"Field x {fb.min.x:F2}..{fb.max.x:F2} z {fb.min.z:F2}..{fb.max.z:F2}; robot footprint {_footExt.x * 2f:F2} x {_footExt.z * 2f:F2} m " +
                                    $"centred ({_footCenter.x:F2},{_footCenter.z:F2}), aim origin at robot-local ({_aimLocal.x:F2},{_aimLocal.y:F2},{_aimLocal.z:F2}); " +
                                    $"balls across {_job.ballSpawnWidth:F2} m of the shooter");
                }
                if (_mode == "map") NeutralTrims();
                if (!string.IsNullOrWhiteSpace(_job.hoodPidOverride) && _rt.GetField("hoodPid", np)?.GetValue(_robot) is PidConstants hpid)
                {
                    foreach (string part in _job.hoodPidOverride.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        var pf = typeof(PidConstants).GetField(part.Substring(0, eq).Trim());
                        pf?.SetValue(hpid, float.Parse(part.Substring(eq + 1).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                    }
                    _hood.SetPid(hpid);
                    _log.AppendLine($"hoodPid override for this run: kP {hpid.kP} kI {hpid.kI} kD {hpid.kD} Max {hpid.Max} Isat {hpid.Isaturation}");
                }

                string hubNodeName = alliance == Alliance.Blue ? "BlueHub" : "RedHub";
                int autoLayer = LayerMask.NameToLayer("AutoAngleNodes");
                var hubNode = FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .FirstOrDefault(g => g.layer == autoLayer && g.name.Equals(hubNodeName, StringComparison.OrdinalIgnoreCase));
                _hubScoring = FindObjectsByType<HubScoring>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .FirstOrDefault(h => h.Alliance == alliance);
                if (hubNode == null || _hubScoring == null)
                {
                    _fit.error = $"Missing hub node ({hubNode != null}) or HubScoring ({_hubScoring != null})";
                    Finish();
                    yield break;
                }
                _hubPos = hubNode.transform.position;
                _tgtPos = _hubPos;
                _crossY = _hubPos.y;
                _fuelPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(FuelPrefabPath);
                var gpWorld = GameObject.FindGameObjectWithTag("GamePieceWorld");
                _gpParent = gpWorld != null ? gpWorld.transform : null;
                _spawnY = _robot.transform.position.y;

                SetupVirtualInput();
                _log.AppendLine($"Obsidian auto map | alliance {alliance} | hub {Fmt(_hubPos)} | timeScale {Time.timeScale:F1}");

                if (_job.deployIntakeOnce)
                {
                    StatusSummary = "Deploying intake...";
                    SetKeys(false, true);
                    yield return Hold(0.9f);
                    SetKeys(false, false);
                    yield return Hold(0.3f);
                }

                _rbs = _robot.GetComponentsInChildren<Rigidbody>(true);
                _relPos = new Vector3[_rbs.Length];
                _relRot = new Quaternion[_rbs.Length];
                for (int i = 0; i < _rbs.Length; i++)
                {
                    _relPos[i] = _robot.transform.InverseTransformPoint(_rbs[i].transform.position);
                    _relRot[i] = Quaternion.Inverse(_robot.transform.rotation) * _rbs[i].transform.rotation;
                }

                FindTower();

                if (_mode == "study")
                {
                    yield return Study();
                    RestoreMaps();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "probe")
                {
                    yield return SpeedProbe();
                    RestoreMaps();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "jamseed")
                {
                    yield return JamSeedTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "bps")
                {
                    yield return BpsTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "hoppertest")
                {
                    yield return HopperTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "hopperfill" || _mode == "hoppermap" || _mode == "hopperverify")
                {
                    yield return HopperMap(_mode);
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "speedtest")
                {
                    yield return SpeedTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "hoodtest")
                {
                    yield return HoodTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "passmap" || _mode == "passverify")
                {
                    yield return PassMap(_mode == "passverify");
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "disabletest")
                {
                    yield return DisableTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "jointaudio")
                {
                    yield return JointAudioTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "climbtest")
                {
                    yield return ClimbTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "ramptest")
                {
                    yield return RampTest();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "bakearc")
                {
                    if (!string.IsNullOrWhiteSpace(_job.bakeAccessories))
                    {
                        var spec = new AccSpec();
                        foreach (string part in _job.bakeAccessories.Split(';'))
                        {
                            int eq = part.IndexOf('=');
                            if (eq > 0) spec.TrySet(part.Substring(0, eq).Trim(), part.Substring(eq + 1).Trim());
                        }
                        string built = BuildAccessories(spec);
                        _log.AppendLine("Accessories for the bake: " + built);
                    }
                    if (!string.IsNullOrWhiteSpace(_job.bakeDisable))
                    {
                        var keys = _job.bakeDisable.Split('|').Select(k => k.Trim()).Where(k => k.Length > 0).ToList();
                        foreach (var c in _robot.GetComponentsInChildren<Collider>(true))
                        {
                            if (!c.enabled || c.isTrigger) continue;
                            string full = RelPath(_robot.transform, c.transform);
                            if (keys.Any(k => full == k || full.EndsWith("/" + k))) { c.enabled = false; _log.AppendLine("Bake: switched off " + full); }
                        }
                    }
                    CaptureHoodArc();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "handoff")
                {
                    yield return HandoffProbe();
                    RestoreMaps();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }
                if (_mode == "verify")
                {
                    yield return VerifyAppliedMap();
                    SetKeys(false, false);
                    Finish();
                    yield break;
                }

                if (_job.calibrateAim && _turret != null) yield return CalibrateAim();

                var lastRpmForHood = new Dictionary<float, float>();
                float lastAcceptedHood = float.NegativeInfinity;

                for (int di = 0; di < _job.distances.Length; di++)
                {
                    float d = _job.distances[di];
                    if (!TryPickSpot(d, out Vector3 spot, out float lineAngle))
                    {
                        _log.AppendLine($"BEST d={d:F1}m: skipped, no test spot clear of the tower and inside the field");
                        continue;
                    }
                    _log.AppendLine($"d={d:F1}m: testing from turret spot ({spot.x:F2}, {spot.z:F2}), {lineAngle:+0;-0;0} deg off the straight-out line{FootprintNote(spot)}");
                    FitPoint best = null;
                    float bestKey = float.NegativeInfinity;

                    // One smooth hood-vs-distance schedule (flatter as distance grows) so neighbouring map points are
                    // the same kind of shot and blending between them stays valid. The scheduled angle is tried
                    // first; the neighbours only if it can't score.
                    bool scheduled = _job.useHoodSchedule && _job.hoodSchedule != null && di < _job.hoodSchedule.Length;
                    float[] hoodCandidates = scheduled
                        ? new[] { _job.hoodSchedule[di], _job.hoodSchedule[di] + _job.hoodScheduleTolerance, _job.hoodSchedule[di] - _job.hoodScheduleTolerance }
                            .Select(h => Mathf.Max(_job.hoodMin, h)).Distinct()
                            // never step back to a steeper hood: keeps the shot flattening with distance
                            .Where(h => float.IsInfinity(lastAcceptedHood) || _job.hoodDirection * h >= _job.hoodDirection * lastAcceptedHood - 0.01f)
                            .Where(h => h <= _job.hoodMax + 0.01f).ToArray()
                        : _job.hoodAngles.Where(h => h <= _job.hoodMax + 0.01f && h >= _job.hoodMin - 0.01f).ToArray();

                    foreach (float hood in hoodCandidates)
                    {
                        if (scheduled && best != null) break;   // scheduled (or nearest) angle already works
                        string tag = $"[d={d:F1}m hood={hood:F0}]";
                        float startRpm = lastRpmForHood.TryGetValue(hood, out float prev) ? prev - _job.rpmStep : _job.rpmStart;
                        startRpm = Mathf.Clamp(startRpm, _job.rpmMin, _job.rpmMax);

                        // sweep: find a short/long bracket
                        float rShort = float.NaN, drShort = float.NaN, rLong = float.NaN, drLong = float.NaN;
                        float rpm = startRpm;
                        ShotStats s = null;
                        int zeroLaunchStreak = 0;
                        float prevSpeed = float.NaN;
                        for (int guard = 0; guard < 24; guard++)
                        {
                            StatusSummary = $"{tag} sweeping {rpm:F0} rpm";
                            yield return Volley(spot, rpm, hood, _job.sweepBalls, _job.ballInterval, r => s = r);
                            float vReq = RequiredSpeed(s.horizDistance, _hubPos.y - s.avgLaunchY, s.avgPitch);
                            _log.AppendLine($"  {tag} rpm {rpm,5:F0}: launched {s.launched}/{s.fired} crossed {s.crossed} scored {s.scored} medianDr {F(s.medianDr)} | v0 {s.avgSpeed:F2} m/s pitch {s.avgPitch:F1} deg wheel {s.rpmAtLaunchAvg:F0} rpm | needs ~{vReq:F2} m/s");
                            if (s.launched < s.fired)
                            {
                                _log.AppendLine($"    {tag} {s.fired - s.launched} not launched | {s.FeedSummary}");
                                foreach (var pb in s.perBall) _log.AppendLine("      " + pb);
                            }
                            SaveProgress();
                            if (s.launched == 0)
                            {
                                zeroLaunchStreak++;
                                // At low RPM the ball can dribble out below the launch-speed threshold; step up instead of aborting.
                                if (float.IsNaN(rLong) && rpm < _job.rpmMax - 1f && zeroLaunchStreak < 3)
                                {
                                    rShort = rpm;
                                    rpm = Mathf.Min(_job.rpmMax, Mathf.Max(rpm + _job.rpmStep, rpm * 1.25f));
                                    continue;
                                }
                                break;
                            }
                            zeroLaunchStreak = 0;

                            if (s.avgSpeed >= 3.5f && !float.IsNaN(s.avgPitch) && float.IsNaN(vReq))
                            {
                                // at this launch angle the ball would hit the front of the hub below the rim at any speed
                                _log.AppendLine($"  {tag} launch angle {s.avgPitch:F1} deg is too flat to clear the hub rim at {s.horizDistance:F1} m, skipping hood");
                                rShort = rLong = float.NaN;
                                break;
                            }
                            // estimated rpm that gives the required speed, assuming exit speed scales with rpm
                            float ratio = s.avgSpeed >= 3.5f && !float.IsNaN(vReq) ? vReq / s.avgSpeed : float.NaN;
                            if (s.Long)
                            {
                                rLong = rpm; drLong = s.medianDr;
                                if (!float.IsNaN(rShort)) break;
                                if (rpm <= _job.rpmMin) break;
                                float next = float.IsNaN(ratio) ? rpm - _job.rpmStep : rpm * Mathf.Clamp(ratio, 0.6f, 0.97f);
                                rpm = Mathf.Max(_job.rpmMin, Mathf.Min(next, rpm - _job.rpmStep * 0.5f));
                            }
                            else
                            {
                                if (s.avgSpeed >= 3.5f && !float.IsNaN(ratio) && ratio < 0.7f && s.crossed == 0)
                                {
                                    // already well over the speed it needs and still not reaching the rim: something
                                    // (usually the hub's front face) is in the way at this angle
                                    _log.AppendLine($"  {tag} {s.avgSpeed:F1} m/s is well past the ~{vReq:F1} m/s needed but nothing crosses the rim, skipping hood");
                                    rShort = rLong = float.NaN;
                                    break;
                                }
                                rShort = rpm; drShort = s.crossed > 0 ? s.medianDr : float.NaN;
                                if (!float.IsNaN(rLong)) break;
                                if (rpm >= _job.rpmMax) break;
                                if (rpm >= 6500f && !float.IsNaN(prevSpeed) && !float.IsNaN(s.avgSpeed) && s.avgSpeed - prevSpeed < 0.03f)
                                {
                                    _log.AppendLine($"  {tag} exit speed plateaued at {s.avgSpeed:F2} m/s, stopping sweep");
                                    break;
                                }
                                prevSpeed = s.avgSpeed;
                                float next = float.IsNaN(ratio) ? rpm + _job.rpmStep : rpm * Mathf.Clamp(ratio, 1.03f, 1.6f);
                                rpm = Mathf.Min(_job.rpmMax, Mathf.Max(next, rpm + _job.rpmStep * 0.5f));
                            }
                        }

                        if (float.IsNaN(rShort) || float.IsNaN(rLong))
                        {
                            _log.AppendLine($"  {tag} no short/long bracket in {_job.rpmMin:F0}-{_job.rpmMax:F0} rpm, skipped");
                            continue;
                        }

                        // Estimate between the bracket ends. A ball that clips the hub's far rim always reads about
                        // +0.78 m however long it was, so a long end at that value is only trusted as "long": halve.
                        // When the short end didn't reach rim height (dS is NaN) and the long end is already near the hub,
                        // bias toward the long end so we don't repeatedly land just below the front rim.
                        float Estimate(float rS, float dS, float rL, float dL)
                        {
                            bool linear = !float.IsNaN(dS) && !float.IsNaN(dL) && dL > dS && dL < 0.7f;
                            float frac = float.IsNaN(dS) && !float.IsNaN(dL) && dL < 0.45f ? 0.72f : 0.5f;
                            float r = linear ? rS + (0f - dS) * (rL - rS) / (dL - dS) : Mathf.Lerp(rS, rL, frac);
                            return Mathf.Clamp(r, Mathf.Min(rS, rL), Mathf.Max(rS, rL));
                        }

                        // Refine: narrow the bracket a few times before the verify volley.
                        for (int k = 0; k < _job.refineSteps && Mathf.Abs(rLong - rShort) > _job.refineMinGap; k++)
                        {
                            float rMid = Estimate(rShort, drShort, rLong, drLong);
                            StatusSummary = $"{tag} refining {rMid:F0} rpm";
                            yield return Volley(spot, rMid, hood, _job.refineBalls, _job.ballInterval, r => s = r);
                            _log.AppendLine($"  {tag} refine {rMid,5:F0}: crossed {s.crossed}/{s.fired} scored {s.scored} medianDr {F(s.medianDr)} | v0 {s.avgSpeed:F2}±{s.speedStd:F2} pitch {s.avgPitch:F1}");
                            if (s.launched == 0) break;
                            if (s.Long) { rLong = rMid; drLong = s.medianDr; }
                            else { rShort = rMid; drShort = s.crossed > 0 ? s.medianDr : float.NaN; }
                        }

                        float rFit = Estimate(rShort, drShort, rLong, drLong);
                        lastRpmForHood[hood] = rFit;

                        StatusSummary = $"{tag} verifying {rFit:F0} rpm";
                        yield return Volley(spot, rFit, hood, _job.verifyBalls, _job.ballInterval, r => s = r);
                        if (s.scored < Mathf.Min(_job.minScoredToAccept, _job.verifyBalls) && s.crossed == 0 && !float.IsNaN(drLong) && drLong < 0.5f)
                        {
                            float rRetry = Mathf.Lerp(rFit, rLong, 0.65f);
                            StatusSummary = $"{tag} re-verifying {rRetry:F0} rpm";
                            yield return Volley(spot, rRetry, hood, _job.verifyBalls, _job.ballInterval, r => s = r);
                            rFit = rRetry;
                            lastRpmForHood[hood] = rFit;
                        }
                        var fp = new FitPoint
                        {
                            horizDistance = s.horizDistance,
                            interpDistance = s.interpDistance,
                            rpm = rFit,
                            hood = hood,
                            scored = s.scored,
                            fired = s.fired,
                            avgDr = s.avgDr,
                            avgDLat = s.avgDLat,
                            tof = s.avgTof,
                            ok = s.scored >= Mathf.Min(_job.minScoredToAccept, _job.verifyBalls)
                        };
                        _log.AppendLine($"  {tag} VERIFY {rFit:F0} rpm: scored {s.scored}/{s.fired} avgDr {F(s.avgDr)} avgDLat {F(s.avgDLat)} tof {F(s.avgTof)} v0 {s.avgSpeed:F2}±{s.speedStd:F2} pitch {s.avgPitch:F1}±{s.pitchStd:F1} (map distance {s.interpDistance:F2})");

                        // best hood: most scored, then closest to the centre; only accepted volleys count
                        float key = s.scored * 100f - (float.IsNaN(s.avgDr) ? 50f : Mathf.Abs(s.avgDr) * 10f);
                        if (fp.ok && key > bestKey) { bestKey = key; best = fp; }
                        SaveProgress();
                    }

                    if (best != null)
                    {
                        _fit.points.Add(best);
                        lastAcceptedHood = best.hood;
                        _log.AppendLine($"BEST d={d:F1}m: {best.rpm:F0} rpm, hood {best.hood:F0}, scored {best.scored}/{best.fired}, map distance {best.interpDistance:F2}, tof {F(best.tof)}");
                    }
                    else
                    {
                        _log.AppendLine($"BEST d={d:F1}m: none found (no hood angle scored {_job.minScoredToAccept}/{_job.verifyBalls})");
                    }
                    SaveProgress();
                }

                RestoreMaps();
                SetKeys(false, false);
                Finish();
            }

            // ---------------- one volley ----------------
            private IEnumerator Volley(Vector3 spot, float rpm, float hood, int balls, float interval, Action<ShotStats> done)
                => Volley(spot, rpm, hood, balls, interval, _job.feedFromHopper, false, done);

            private IEnumerator Volley(Vector3 spot, float rpm, float hood, int balls, float interval, bool hopper, Action<ShotStats> done)
                => Volley(spot, rpm, hood, balls, interval, hopper, false, done);

            private IEnumerator Volley(Vector3 spot, float rpm, float hood, int balls, float interval, bool hopper, bool usePrefabMap, Action<ShotStats> done)
            {
                KeepMatchEnabled();
                CleanupBalls();
                SetKeys(false, false);
                if (usePrefabMap) RestoreMaps();
                else SetOverride(rpm, hood);

                // place the robot so the turret (or the shooter, on a robot that aims with its drivetrain) sits on the
                // chosen spot, facing the shooter at the target
                var pos = new Vector3(spot.x, _spawnY, spot.z);
                float yaw = SpotYaw(spot);
                Teleport(pos, yaw);
                yield return new WaitForFixedUpdate();
                Vector3 tp = _aimOrigin.position;
                Teleport(pos + new Vector3(spot.x - tp.x, 0f, spot.z - tp.z), yaw);

                SetKeys(true, false);
                yield return Hold(_job.settleSeconds);

                var stats = new ShotStats { fired = balls };
                Vector3 turretPos = _aimOrigin.position;
                stats.horizDistance = Vector2.Distance(new Vector2(turretPos.x, turretPos.z), new Vector2(_tgtPos.x, _tgtPos.z));
                stats.interpDistance = _fwInterp.Distance;
                Vector3 toHub = new Vector3(_tgtPos.x - turretPos.x, 0f, _tgtPos.z - turretPos.z).normalized;
                Vector3 right = new Vector3(toHub.z, 0f, -toHub.x);

                var tracked = new List<Tracked>();
                for (int bi = 0; bi < balls; bi++)
                {
                    // hopper feed: drop balls in over the spindexer and let the robot's own feed path (spindexer,
                    // kicker entry, kicker loop) deliver them, as in a match; kicker feed: straight into the loop
                    Vector3 local = hopper
                        ? _job.hopperDropLocal + _job.hopperColStep * ((bi % 3) - 1) + _job.hopperRowStep * (bi / 3)
                        : _job.ballSpawnLocal + Vector3.right * LaneOffset(bi);
                    Vector3 wp = _robot.transform.TransformPoint(local);
                    var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                    _spawnedBalls.Add(go);
                    var rb = go.GetComponent<Rigidbody>();
                    if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                    var tb = new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp };
                    if (_logContacts)
                    {
                        tb.contactLog = go.AddComponent<ContactLog>();
                        tb.contactLog.Init(_robot.transform, _aimOrigin, _hood.transform);
                    }
                    tracked.Add(tb);
                    float next = Time.time + interval;
                    while (Time.time < next)
                    {
                        KeepMatchEnabled();
                        PumpKeys();
                        yield return new WaitForFixedUpdate();
                        Step(tracked, toHub, right);
                        SampleFeed(stats);
                    }
                }
                float end = Time.time + _job.postLastBallWait + (hopper ? _job.hopperExtraWait : 0f);
                while (Time.time < end)
                {
                    KeepMatchEnabled();
                    PumpKeys();
                    yield return new WaitForFixedUpdate();
                    Step(tracked, toHub, right);
                    SampleFeed(stats);
                }
                SetKeys(false, false);

                stats.launched = tracked.Count(b => b.launched);
                if (stats.launched > 0)
                {
                    var measured = tracked.Where(b => b.launched && b.measured).ToList();
                    if (measured.Count > 0)
                    {
                        stats.avgSpeed = measured.Average(b => b.launchSpeed);
                        stats.avgPitch = measured.Average(b => b.launchPitch);
                        stats.avgLaunchY = measured.Average(b => b.launchY);
                        stats.avgYawDeg = measured.Average(b => b.launchYawDeg);
                        stats.speedStd = Std(measured.Select(b => b.launchSpeed));
                        stats.pitchStd = Std(measured.Select(b => b.launchPitch));
                        stats.hoodErrAvg = measured.Average(b => b.hoodErr);
                        stats.hoodErrMax = measured.Max(b => Mathf.Abs(b.hoodErr));
                        stats.rpmAtLaunchAvg = measured.Average(b => b.wheelRpm);
                        stats.spinAvg = measured.Average(b => b.spin);
                    }
                }
                foreach (var b in tracked)
                {
                    if (b.rb != null) b.endLocal = _robot.transform.InverseTransformPoint(b.rb.position);
                    stats.perBall.Add(!b.launched
                        ? $"not launched (ended at robot-local {Fmt(_robot.transform.InverseTransformPoint(b.rb != null ? b.rb.position : Vector3.zero))})"
                        : $"v0 {b.launchSpeed:F2} pitch {b.launchPitch:F1} hoodErr {b.hoodErr:+0.0;-0.0;0.0} wheel {b.wheelRpm:F0} rpm spin {b.spin:F0} rad/s" +
                          (b.crossed ? $" dr {b.dr:+0.00;-0.00;0.00} dLat {b.dLat:+0.00;-0.00;0.00}" : " (never came down through rim height)") +
                          (b.scored ? " SCORED" : ""));
                }
                stats.scored = tracked.Count(b => b.scored);
                _lastTracked = tracked;
                var crossed = tracked.Where(b => b.crossed).ToList();
                stats.crossed = crossed.Count;
                if (crossed.Count > 0)
                {
                    var drs = crossed.Select(b => b.dr).OrderBy(x => x).ToList();
                    stats.medianDr = drs.Count % 2 == 1 ? drs[drs.Count / 2] : 0.5f * (drs[drs.Count / 2 - 1] + drs[drs.Count / 2]);
                    stats.avgDr = drs.Average();
                    stats.avgDLat = crossed.Average(b => b.dLat);
                    stats.avgTof = crossed.Average(b => b.tof);
                    stats.drStd = Std(drs);
                }
                CleanupBalls();
                done(stats);
            }

            private class Tracked
            {
                public GameObject go;
                public Rigidbody rb;
                public RebuiltGamePieceController ctrl;
                public float spawnTime, launchTime;
                public Vector3 prevPos;
                public bool launched, crossed, scored;
                public float dr, dLat, tof;
                public float launchSpeed, launchPitch, launchY, launchYawDeg;
                public float launchX;                // robot-local sideways position when the launch was measured
                public float hoodErr, wheelRpm, spin;
                public bool measured;
                // ball state on first reaching the shooter wheel (turret frame and chassis frame)
                public bool touched;
                public Vector3 touchVelT, touchSpinT, touchPosT, touchVelC;
                public float touchRelYaw;
                public ContactLog contactLog;
                public Vector3 endLocal;
            }

            private List<Tracked> _lastTracked;
            private bool _logContacts;
            private InteractionRoller _wheelIr;

            /// <summary>
            /// Sums the collision impulse a fuel ball takes from each collider until it is measured at launch,
            /// grouped by which part of the robot the collider rides on.
            /// </summary>
            private class ContactLog : MonoBehaviour
            {
                public readonly Dictionary<string, float> impulse = new();
                public bool armed = true;
                private Transform _robot, _turret, _hood;

                public void Init(Transform robot, Transform turret, Transform hood)
                {
                    _robot = robot; _turret = turret; _hood = hood;
                }

                private void OnCollisionEnter(Collision c) => Add(c);
                private void OnCollisionStay(Collision c) => Add(c);

                private void Add(Collision c)
                {
                    if (!armed || c.collider == null) return;
                    Transform t = c.collider.transform;
                    string group = c.collider.GetComponentInParent<RebuiltGamePieceController>() != null ? "fuel"
                        : _hood != null && t.IsChildOf(_hood) ? "hood"
                        : _turret != null && t.IsChildOf(_turret) ? "turret"
                        : _robot != null && t.IsChildOf(_robot) ? "chassis" : "field";
                    string key = group == "fuel" ? "fuel" : $"{group}:{(t.parent != null ? t.parent.name + "/" : "")}{t.name}";
                    impulse.TryGetValue(key, out float sum);
                    impulse[key] = sum + c.impulse.magnitude;
                }
            }

            private static float Std(IEnumerable<float> values)
            {
                var list = values.ToList();
                if (list.Count < 2) return 0f;
                float mean = list.Average();
                return Mathf.Sqrt(list.Sum(x => (x - mean) * (x - mean)) / (list.Count - 1));
            }

            private void Step(List<Tracked> tracked, Vector3 fwd, Vector3 right)
            {
                foreach (var b in tracked)
                {
                    if (b.go == null || b.rb == null) continue;
                    Vector3 p = b.rb.position;
                    Vector3 v = b.rb.velocity;
                    if (b.ctrl != null && ((b.ctrl.SlotIndex >= 0 && b.ctrl.scored) ||
                                           (LastScoredTimeField != null && (float)LastScoredTimeField.GetValue(b.ctrl) >= b.spawnTime)))
                        b.scored = true;

                    if (!b.launched)
                    {
                        if (p.y > _robot.transform.position.y + _launchMinY && v.y > 0f && v.magnitude > 2f)
                        {
                            b.launched = true;
                            b.launchTime = Time.time;
                        }
                    }
                    if (!b.touched && _wheelIr != null)
                    {
                        Transform w = _wheelIr.transform;
                        Vector3 axis = w.right;
                        Vector3 d = p - w.position;
                        float radial = (d - Vector3.Dot(d, axis) * axis).magnitude;
                        if (radial < _wheelIr.EditorRadius + 0.075f + 0.005f)
                        {
                            Transform tt = _aimOrigin;
                            b.touched = true;
                            b.touchVelT = tt.InverseTransformDirection(v);
                            b.touchSpinT = tt.InverseTransformDirection(b.rb.angularVelocity);
                            b.touchPosT = tt.InverseTransformPoint(p);
                            b.touchVelC = _robot.transform.InverseTransformDirection(v);
                            b.touchRelYaw = _turret != null ? TurretRelYaw() : 0f;
                            if (_despinAtWheel) b.rb.angularVelocity = Vector3.zero;
                        }
                    }
                    if (b.launched && !b.measured)
                    {
                        // measure once the ball is clear of the hood (0.35 m from the shaft), so the reading isn't
                        // taken while the wheel is still accelerating it
                        Vector3 shaft = _shaft.position;
                        if ((p - shaft).magnitude > 0.35f)
                        {
                            b.measured = true;
                            if (b.contactLog != null) b.contactLog.armed = false;
                            b.launchSpeed = v.magnitude;
                            b.launchX = _robot.transform.InverseTransformPoint(p).x;
                            b.launchPitch = Mathf.Atan2(v.y, new Vector2(v.x, v.z).magnitude) * Mathf.Rad2Deg;
                            b.launchY = p.y;
                            b.launchYawDeg = Mathf.Atan2(Vector3.Dot(v, right), Vector3.Dot(v, fwd)) * Mathf.Rad2Deg;
                            b.spin = b.rb.angularVelocity.magnitude;
                            float target = _hoodTargetField != null ? (float)_hoodTargetField.GetValue(_robot) : 0f;
                            b.hoodErr = Mathf.DeltaAngle(target, HoodNow());
                            b.wheelRpm = FirstShooterRoller() is InteractionRoller ir ? Mathf.Abs(ir.realRpm) : 0f;
                        }
                    }
                    if (b.launched && !b.crossed && b.prevPos.y >= _crossY && p.y < _crossY && v.y < 0f)
                    {
                        float frac = Mathf.Clamp01((b.prevPos.y - _crossY) / Mathf.Max(1e-4f, b.prevPos.y - p.y));
                        Vector3 c = Vector3.Lerp(b.prevPos, p, frac);
                        Vector3 err = new Vector3(c.x - _tgtPos.x, 0f, c.z - _tgtPos.z);
                        b.crossed = true;
                        b.dr = Vector3.Dot(err, fwd);
                        b.dLat = Vector3.Dot(err, right);
                        b.tof = Mathf.Lerp(Time.time - Time.fixedDeltaTime, Time.time, frac) - b.launchTime;
                    }
                    b.prevPos = p;
                }
            }

            // ---------------- aim calibration ----------------
            private static readonly FieldInfo TurretOffsetField =
                typeof(GenericTurret).GetField("angleOffset", BindingFlags.Instance | BindingFlags.NonPublic);

            /// <summary>
            /// Fires one volley at the current turret angleOffset and one at +probe degrees, measures how the
            /// sideways miss moves per degree, and sets the offset that centres the shots. The rest of the run is
            /// measured with the corrected aim, and Apply writes it to the prefab's turret.
            /// </summary>
            /// <summary>Calibration volleys from every robot heading in aimCalYaws, merged: the sideways miss still
            /// shifts with the turret's angle to the chassis, so one heading can pull the aim off for the others.</summary>
            private IEnumerator CalVolleys(Vector3 spot, float rpm, Action<ShotStats> done)
            {
                var yaws = _job.aimCalYaws != null && _job.aimCalYaws.Length > 0 ? _job.aimCalYaws : new[] { _job.robotYawDeg };
                float origYaw = _job.robotYawDeg;
                var merged = new ShotStats();
                var lat = new List<float>();
                var yawDeg = new List<float>();
                foreach (float y in yaws)
                {
                    _job.robotYawDeg = y;
                    ShotStats s = null;
                    yield return Volley(spot, rpm, _job.aimCalHood, _job.aimCalBalls, _job.ballInterval, r => s = r);
                    merged.fired += s.fired;
                    merged.launched += s.launched;
                    merged.crossed += s.crossed;
                    if (_lastTracked != null)
                    {
                        lat.AddRange(_lastTracked.Where(t => t.crossed).Select(t => t.dLat));
                        yawDeg.AddRange(_lastTracked.Where(t => t.measured).Select(t => t.launchYawDeg));
                    }
                }
                _job.robotYawDeg = origYaw;
                merged.avgDLat = lat.Count > 0 ? lat.Average() : float.NaN;
                merged.avgYawDeg = yawDeg.Count > 0 ? yawDeg.Average() : float.NaN;
                done(merged);
            }

            private IEnumerator CalibrateAim()
            {
                if (TurretOffsetField == null) yield break;
                if (!TryPickSpot(_job.aimCalDistance, out Vector3 spot, out _)) { _log.AppendLine("Aim calibration: no clear spot, skipped"); yield break; }
                float orig = (float)TurretOffsetField.GetValue(_turret);
                float calRpm = Mathf.Max(_job.aimCalRpm, 1500f);
                ShotStats a = null, b = null;

                StatusSummary = $"Aim calibration (current offset, {calRpm:F0} rpm)";
                yield return CalVolleys(spot, calRpm, r => a = r);
                TurretOffsetField.SetValue(_turret, orig + _job.aimCalProbeDeg);
                StatusSummary = $"Aim calibration (probe offset, {calRpm:F0} rpm)";
                yield return CalVolleys(spot, calRpm, r => b = r);
                TurretOffsetField.SetValue(_turret, orig);

                // Centre where the balls land (sideways miss at rim height), not the launch direction: the two can
                // differ by a couple of degrees, which shows up as every shot landing ~0.1 m to one side.
                if (_job.aimCalOnLanding && !float.IsNaN(a.avgDLat) && !float.IsNaN(b.avgDLat))
                {
                    float slope = (b.avgDLat - a.avgDLat) / _job.aimCalProbeDeg;   // m of sideways miss per degree
                    if (Mathf.Abs(slope) > 0.01f)
                    {
                        float landCorr = Mathf.Clamp(-a.avgDLat / slope, -15f, 15f);
                        float landOffset = orig + landCorr;
                        TurretOffsetField.SetValue(_turret, landOffset);
                        _fit.setTurretOffset = true;
                        _fit.turretAngleOffset = landOffset;
                        _log.AppendLine($"Aim calibration (landing): sideways miss {a.avgDLat:+0.00;-0.00} m at offset {orig:F1}, {b.avgDLat:+0.00;-0.00} m at {orig + _job.aimCalProbeDeg:F1} " +
                                        $"({slope:+0.000;-0.000} m/deg) -> angleOffset set to {landOffset:F1} for this run");
                        SaveProgress();
                        yield break;
                    }
                    _log.AppendLine($"Aim calibration (landing): sideways miss barely moved ({a.avgDLat:+0.00;-0.00} -> {b.avgDLat:+0.00;-0.00} m); aim left at {orig:F1}");
                    yield break;
                }
                if (_job.aimCalOnLanding)
                {
                    // the launch-direction fallback below has the wrong sign on this robot, so don't use it
                    _log.AppendLine($"Aim calibration (landing): calibration shots didn't come down through rim height " +
                                    $"(crossed {a.crossed}, {b.crossed}); aim left at {orig:F1}");
                    yield break;
                }

                if (float.IsNaN(a.avgYawDeg) || float.IsNaN(b.avgYawDeg))
                {
                    _log.AppendLine($"Aim calibration: shots did not launch cleanly at {calRpm:F0} rpm / hood {_job.aimCalHood:F0} (launched {a.launched}, {b.launched}); aim left at {orig:F1}");
                    yield break;
                }
                float deltaYaw = b.avgYawDeg - a.avgYawDeg;
                if (Mathf.Abs(deltaYaw) < 0.5f)
                {
                    _log.AppendLine($"Aim calibration: launch yaw barely moved with the offset (yaw {a.avgYawDeg:+0.00;-0.00} -> {b.avgYawDeg:+0.00;-0.00} deg); aim left at {orig:F1}");
                    yield break;
                }
                float sign = Mathf.Sign(deltaYaw);
                float corr = Mathf.Clamp(-a.avgYawDeg * sign, -15f, 15f);
                float newOffset = orig + corr;
                TurretOffsetField.SetValue(_turret, newOffset);
                _fit.setTurretOffset = true;
                _fit.turretAngleOffset = newOffset;
                _log.AppendLine($"Aim calibration: launch yaw {a.avgYawDeg:+0.00;-0.00} deg at offset {orig:F1}, {b.avgYawDeg:+0.00;-0.00} deg at {orig + _job.aimCalProbeDeg:F1} " +
                                $"-> sign {sign:+0;-0}, angleOffset set to {newOffset:F1} for this run");
                SaveProgress();
            }

            // ---------------- tower avoidance ----------------
            private void FindTower()
            {
                _towerBounds.Clear();
                foreach (var c in FindObjectsByType<Collider>(FindObjectsSortMode.None))
                {
                    if (c == null || !c.enabled || c.isTrigger || c.transform.IsChildOf(_robot.transform)) continue;
                    if (c.GetComponentInParent<RebuiltGamePieceController>() != null) continue;
                    bool tower = false;
                    for (Transform t = c.transform; t != null; t = t.parent)
                    {
                        if (t.name.IndexOf("Tower", StringComparison.OrdinalIgnoreCase) >= 0) { tower = true; break; }
                    }
                    if (tower) _towerBounds.Add(c.bounds);
                }
                if (_towerBounds.Count == 0)
                {
                    _log.AppendLine("No tower colliders found (nothing named *Tower*): test spots are not tower-checked");
                    return;
                }
                // log each tower as one box (towers on both alliances)
                var merged = new List<Bounds>();
                foreach (var b in _towerBounds)
                {
                    int i = merged.FindIndex(m => { var e = m; e.Expand(0.5f); return e.Intersects(b); });
                    if (i < 0) merged.Add(b);
                    else { var m = merged[i]; m.Encapsulate(b); merged[i] = m; }
                }
                foreach (var m in merged)
                    _log.AppendLine($"Tower colliders: x {m.min.x:F2}..{m.max.x:F2}, z {m.min.z:F2}..{m.max.z:F2}, top {m.max.y:F2} m");
            }

            private static float DistXZ(Bounds b, Vector3 p)
            {
                float dx = Mathf.Max(b.min.x - p.x, 0f, p.x - b.max.x);
                float dz = Mathf.Max(b.min.z - p.z, 0f, p.z - b.max.z);
                return Mathf.Sqrt(dx * dx + dz * dz);
            }

            private static bool SegmentHitsXZ(Bounds b, Vector3 a, Vector3 c, float pad)
            {
                for (int i = 0; i <= 40; i++)
                {
                    if (DistXZ(b, Vector3.Lerp(a, c, i / 40f)) < pad) return true;
                }
                return false;
            }

            /// <summary>
            /// Turret spot <paramref name="d"/> m from the hub: straight out into the alliance zone if that's clear,
            /// otherwise the smallest swing to either side that keeps the robot and the shot path clear of the tower
            /// and the robot inside the field.
            /// </summary>
            private bool TryPickSpot(float d, out Vector3 spot, out float angleUsed)
            {
                float outX = Mathf.Sign(_hubPos.x);
                if (outX == 0f) outX = 1f;
                Bounds field = FieldBounds();
                spot = default;
                angleUsed = 0f;
                for (float a = 0f; a <= _job.maxLineAngleDeg + 0.01f; a += 5f)
                {
                    foreach (float sgn in a == 0f ? new[] { 1f } : new[] { 1f, -1f })
                    {
                        float ang = a * sgn;
                        float rad = ang * Mathf.Deg2Rad;
                        Vector3 dir = new Vector3(outX * Mathf.Cos(rad), 0f, Mathf.Sin(rad));
                        Vector3 perp = new Vector3(-dir.z, 0f, dir.x);
                        Vector3 p = new Vector3(_hubPos.x, _spawnY, _hubPos.z) + dir * d + perp * _job.lateralOffset;
                        if (p.x < field.min.x + 0.55f || p.x > field.max.x - 0.55f || p.z < field.min.z + 0.55f || p.z > field.max.z - 0.55f) continue;
                        if (Mathf.Abs(p.x) > _job.maxAbsX) continue;
                        if (_job.avoidTower && _towerBounds.Any(b => DistXZ(b, p) < _job.towerClearance ||
                                                                     SegmentHitsXZ(b, p, _hubPos, _job.shotPathClearance)))
                            continue;
                        if (_job.keepRobotInField && !FootprintFits(p, field)) continue;
                        spot = p;
                        angleUsed = ang;
                        return true;
                    }
                }
                return false;
            }

            /// <summary>Per-ball results of the last volley by shooter lane (with ballSpawnWidth set).</summary>
            private string LaneNote()
            {
                if (_job.ballSpawnWidth <= 0f || _lastTracked == null) return "";
                string[] names = { "C", "L", "R", "l", "r" };
                var parts = new List<string>();
                for (int i = 0; i < _lastTracked.Count; i++)
                {
                    var b = _lastTracked[i];
                    string res = !b.launched ? "no launch" : b.scored ? "IN" : b.crossed ? $"dr {b.dr:+0.00;-0.00}" : "low";
                    parts.Add($"{names[i % names.Length]} v0 {b.launchSpeed:F2} {b.launchPitch:F0}deg {res}");
                }
                return " | lanes: " + string.Join(", ", parts);
            }

            /// <summary>Ball i's sideways offset across the shooter: centre, left, right, half-left, half-right, repeat.</summary>
            private float LaneOffset(int i)
            {
                if (_job.ballSpawnWidth <= 0f) return 0f;
                float[] lanes = { 0f, -1f, 1f, -0.5f, 0.5f };
                return lanes[i % lanes.Length] * _job.ballSpawnWidth * 0.5f;
            }

            /// <summary>
            /// True when the robot's bumper footprint, placed the way Volley places it (aim origin on the spot, heading
            /// from SpotYaw), stays fieldMargin inside the field and doesn't overlap a tower or the hub. Samples the
            /// corners, edge midpoints and centre.
            /// </summary>
            private bool FootprintFits(Vector3 spot, Bounds field)
            {
                if (_footExt == Vector3.zero) return true;
                Quaternion rot = Quaternion.Euler(0f, SpotYaw(spot), 0f);
                Vector3 root = spot - rot * new Vector3(_aimLocal.x, 0f, _aimLocal.z);
                float m = _job.fieldMargin;
                var hub = new Bounds(new Vector3(_hubPos.x, 1f, _hubPos.z), new Vector3(1.25f, 4f, 1.25f));
                for (int ix = -1; ix <= 1; ix++)
                    for (int iz = -1; iz <= 1; iz++)
                    {
                        Vector3 w = root + rot * new Vector3(_footCenter.x + ix * _footExt.x, 0f, _footCenter.z + iz * _footExt.z);
                        if (w.x < field.min.x + m || w.x > field.max.x - m || w.z < field.min.z + m || w.z > field.max.z - m) return false;
                        if (_towerBounds.Any(b => DistXZ(b, w) < 0.05f)) return false;
                        if (DistXZ(hub, w) < 0.05f) return false;
                    }
                return true;
            }

            private string FootprintNote(Vector3 spot)
            {
                if (_footExt == Vector3.zero) return "";
                Quaternion rot = Quaternion.Euler(0f, SpotYaw(spot), 0f);
                Vector3 root = spot - rot * new Vector3(_aimLocal.x, 0f, _aimLocal.z);
                float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
                foreach (int ix in new[] { -1, 1 })
                    foreach (int iz in new[] { -1, 1 })
                    {
                        Vector3 w = root + rot * new Vector3(_footCenter.x + ix * _footExt.x, 0f, _footCenter.z + iz * _footExt.z);
                        x0 = Mathf.Min(x0, w.x); x1 = Mathf.Max(x1, w.x); z0 = Mathf.Min(z0, w.z); z1 = Mathf.Max(z1, w.z);
                    }
                return $" | robot heading {Mathf.Repeat(SpotYaw(spot), 360f):F0} deg, footprint x {x0:F2}..{x1:F2} z {z0:F2}..{z1:F2}";
            }

            private Bounds FieldBounds()
            {
                if (_job.fieldHalfLength > 0f && _job.fieldHalfWidth > 0f)
                    return new Bounds(Vector3.zero, new Vector3(_job.fieldHalfLength * 2f, 4f, _job.fieldHalfWidth * 2f));
                var carpet = GameObject.Find("Carpet");
                if (carpet != null)
                {
                    var cols = carpet.GetComponentsInChildren<Collider>().Where(c => c.enabled).ToArray();
                    if (cols.Length > 0)
                    {
                        Bounds b = cols[0].bounds;
                        foreach (var c in cols) b.Encapsulate(c.bounds);
                        if (b.size.x > 5f && b.size.z > 3f) return b;
                    }
                }
                return new Bounds(Vector3.zero, new Vector3(16.5f, 4f, 8.0f));
            }

            // ---------------- consistency study ----------------
            private InteractionRoller FirstShooterRoller()
            {
                var inst = ShooterInstances();
                return inst != null && inst.Length > 0 ? inst[0]?.GetInteractionRoller() : null;
            }

            private RollerGroup.RollerInstance[] ShooterInstances()
            {
                if (_shooterWheels == null) return null;
                var f = typeof(RollerGroup).GetField("rollers", BindingFlags.Instance | BindingFlags.NonPublic);
                return f?.GetValue(_shooterWheels) as RollerGroup.RollerInstance[];
            }

            private static readonly FieldInfo IrSlip = typeof(InteractionRoller).GetField("motorSlipResponse", BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo IrStiff = typeof(InteractionRoller).GetField("compressionStiffness", BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly FieldInfo IrFc = typeof(InteractionRoller).GetField("frictionCoupledToNormal", BindingFlags.Instance | BindingFlags.NonPublic);

            private IEnumerator Study()
            {
                if (!TryPickSpot(_job.studyDistance, out Vector3 spot, out float ang))
                {
                    _fit.error = $"No clear test spot at {_job.studyDistance:F1} m";
                    yield break;
                }
                _log.AppendLine($"Consistency study: {_job.studyBalls} balls per variant at {_job.studyRpm:F0} rpm, hood {_job.studyHood:F0}, " +
                                $"{_job.studyDistance:F1} m from turret spot ({spot.x:F2}, {spot.z:F2}), {ang:+0;-0;0} deg off straight-out");
                _log.AppendLine("hoodErr = hood joint angle minus commanded angle at launch (deg); wheel = first shooter wheel's real rpm at launch");

                var rollers = (ShooterInstances() ?? Array.Empty<RollerGroup.RollerInstance>())
                    .Select(i => i?.GetInteractionRoller()).Where(r => r != null).ToArray();
                var origSlip = rollers.Select(r => (float)IrSlip.GetValue(r)).ToArray();
                var origStiff = rollers.Select(r => (float)IrStiff.GetValue(r)).ToArray();
                var origFc = rollers.Select(r => (bool)IrFc.GetValue(r)).ToArray();
                PhysicMaterial arcMat = _hoodArc != null ? _hoodArc.GetComponentInChildren<Collider>()?.sharedMaterial : null;
                float origArcFriction = arcMat != null ? arcMat.dynamicFriction : 0f;
                float origHoodP = _hoodPid != null ? _hoodPid.kP : 0f;
                float origHoodMax = _hoodPid != null ? _hoodPid.Max : 0f;

                // kicker rollers run at their Inspector rpm (never SetRpm'd by Obsidian), so scale that field
                var kickerGroup = typeof(global::Obsidian).GetField("kickerRollers", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_robot) as RollerGroup;
                var rgRollers = typeof(RollerGroup).GetField("rollers", BindingFlags.Instance | BindingFlags.NonPublic);
                var kickerInstances = kickerGroup != null ? rgRollers?.GetValue(kickerGroup) as RollerGroup.RollerInstance[] : null;
                var kickers = (kickerInstances ?? Array.Empty<RollerGroup.RollerInstance>())
                    .Select(i => i?.GetInteractionRoller()).Where(r => r != null).ToArray();
                var irRpm = typeof(InteractionRoller).GetField("rpm", BindingFlags.Instance | BindingFlags.NonPublic);
                var origKickRpm = kickers.Select(r => (float)irRpm.GetValue(r)).ToArray();
                void ScaleKicker(float k)
                {
                    for (int i = 0; i < kickers.Length; i++) irRpm.SetValue(kickers[i], origKickRpm[i] * k);
                }
                _log.AppendLine($"kicker rollers: {kickers.Length} at {(origKickRpm.Length > 0 ? Mathf.Abs(origKickRpm[0]) : 0f):F0} rpm");

                Action resetReach = null;
                void ResetVariant()
                {
                    ScaleKicker(1f);
                    resetReach?.Invoke();
                    for (int i = 0; i < rollers.Length; i++)
                    {
                        IrSlip.SetValue(rollers[i], origSlip[i]);
                        IrStiff.SetValue(rollers[i], origStiff[i]);
                        IrFc.SetValue(rollers[i], origFc[i]);
                    }
                    if (arcMat != null) { arcMat.dynamicFriction = origArcFriction; arcMat.staticFriction = origArcFriction; }
                    if (_hoodPid != null) { _hoodPid.kP = origHoodP; _hoodPid.Max = origHoodMax; }
                }

                // Shooter wheel reach: grow each wheel's grip zone (radius) by the same amount as its squish, so the
                // solid core is unchanged, and raise contact damping so a ball doesn't bounce out of the grip early.
                var irRadius = typeof(InteractionRoller).GetField("radius", BindingFlags.Instance | BindingFlags.NonPublic);
                var irSquish = typeof(InteractionRoller).GetField("maxSquish", BindingFlags.Instance | BindingFlags.NonPublic);
                var irMRadius = typeof(InteractionRoller).GetField("_mRadius", BindingFlags.Instance | BindingFlags.NonPublic);
                var irTrigger = typeof(InteractionRoller).GetField("_triggerCollider", BindingFlags.Instance | BindingFlags.NonPublic);
                var irDamp = typeof(InteractionRoller).GetField("compressionDamping", BindingFlags.Instance | BindingFlags.NonPublic);
                var origRad = rollers.Select(r => (float)irRadius.GetValue(r)).ToArray();
                var origSq = rollers.Select(r => (float)irSquish.GetValue(r)).ToArray();
                var origDamp = rollers.Select(r => (float)irDamp.GetValue(r)).ToArray();
                void SetReach(float extraIn, float damping)
                {
                    for (int i = 0; i < rollers.Length; i++)
                    {
                        float rad = origRad[i] + extraIn;
                        irRadius.SetValue(rollers[i], rad);
                        irSquish.SetValue(rollers[i], origSq[i] + extraIn);
                        irMRadius.SetValue(rollers[i], rad * 0.0254f);
                        if (irTrigger.GetValue(rollers[i]) is CapsuleCollider cap) cap.radius = rad * 0.0254f;
                        irDamp.SetValue(rollers[i], damping < 0f ? origDamp[i] : damping);
                    }
                }
                resetReach = () => SetReach(0f, -1f);
                _log.AppendLine("shooter wheels: " + string.Join(", ", rollers.Select((r, i) => $"radius {origRad[i]:F2} in, squish {origSq[i]:F2} in, damping {origDamp[i]:F0}")));

                var variants = new List<(string name, float interval, bool hopper, Action apply)>
                {
                    ("kicker-loop feed, current wheels", 0.14f, false, () => { }),
                    ("hopper feed, current wheels", 0.1f, true, () => { }),
                    ("kicker-loop feed, wheel reach +0.5 in, damping 150", 0.14f, false, () => SetReach(0.5f, 150f)),
                    ("hopper feed, wheel reach +0.5 in, damping 150", 0.1f, true, () => SetReach(0.5f, 150f)),
                    ("kicker-loop feed, wheel reach +1.0 in, damping 150", 0.14f, false, () => SetReach(1.0f, 150f)),
                    ("hopper feed, wheel reach +1.0 in, damping 150", 0.1f, true, () => SetReach(1.0f, 150f)),
                };

                foreach (var v in variants)
                {
                    ResetVariant();
                    v.apply();
                    StatusSummary = $"Study: {v.name}";
                    ShotStats s = null;
                    yield return Volley(spot, _job.studyRpm, _job.studyHood, _job.studyBalls, v.interval, v.hopper, r => s = r);
                    _log.AppendLine($"\n== {v.name}: scored {s.scored}/{s.fired}, launched {s.launched} | v0 {s.avgSpeed:F2} ± {s.speedStd:F2} m/s | pitch {s.avgPitch:F1} ± {s.pitchStd:F1} deg | " +
                                    $"range spread ± {s.drStd:F2} m (avg {F(s.avgDr)}) | hoodErr avg {s.hoodErrAvg:+0.0;-0.0;0.0} max {s.hoodErrMax:F1} | wheel {s.rpmAtLaunchAvg:F0} rpm | spin {s.spinAvg:F0} rad/s");
                    for (int i = 0; i < s.perBall.Count; i++) _log.AppendLine($"   ball {i}: {s.perBall[i]}");
                    SaveProgress();
                }
                ResetVariant();
            }

            private IEnumerator VerifyAppliedMap()
            {
                float origYaw = _job.robotYawDeg;
                var cases = new (float dist, float yaw, string label)[]
                {
                    (2.0f, 0f, "mapped 2.0m yaw 0"),
                    (2.3f, 0f, "mapped 2.3m yaw 0"),
                    (2.55f, 0f, "interp 2.55m yaw 0"),
                    (2.8f, 0f, "mapped 2.8m yaw 0"),
                    (3.05f, 0f, "interp 3.05m yaw 0"),
                    (3.3f, 0f, "mapped 3.3m yaw 0"),
                    (3.75f, 45f, "interp 3.75m yaw 45"),
                    (4.2f, 0f, "mapped 4.2m yaw 0"),
                    (4.6f, 0f, "interp 4.6m yaw 0"),
                    (5.0f, 0f, "interp 5.0m yaw 0"),
                    (2.3f, 90f, "2.3m yaw 90"),
                    (3.3f, -90f, "3.3m yaw -90"),
                    (3.3f, 180f, "3.3m yaw 180"),
                    (4.0f, 135f, "4.0m yaw 135"),
                };
                if (_turret == null)
                {
                    // drivetrain-aimed robot: heading follows the spot, so verify along the map distances and between them
                    var vd = _job.verifyDistances != null && _job.verifyDistances.Length > 0 ? _job.verifyDistances
                        : _job.distances.Concat(_job.distances.Zip(_job.distances.Skip(1), (a, b) => 0.5f * (a + b))).OrderBy(x => x).ToArray();
                    cases = vd.Select(d => (d, 0f, $"{d:F2}m")).ToArray();
                }
                int totalScored = 0, totalFired = 0;
                _log.AppendLine($"VerifyAppliedMap {ActiveRobot} (using prefab interpolation{(_turret != null ? " & turret offset" : "")}, no overrides):");
                foreach (var c in cases)
                {
                    if (!TryPickSpot(c.dist, out Vector3 spot, out float ang))
                    {
                        _log.AppendLine($"  [{c.label}] skipped (no clear spot)");
                        continue;
                    }
                    _job.robotYawDeg = c.yaw;
                    StatusSummary = $"Verify: {c.label}";
                    ShotStats s = null;
                    yield return Volley(spot, 0f, 0f, 5, _job.ballInterval, false, true, r => s = r);
                    totalScored += s.scored;
                    totalFired += s.fired;
                    float mapRpm = (float)_fwInterp.Interpolate();
                    float mapHood = (float)_hoodInterp.Interpolate();
                    _log.AppendLine($"  [{c.label}] spot ({spot.x:F2},{spot.z:F2}) line {ang:+0;-0;0}deg | map({s.interpDistance:F2}m)->{mapRpm:F0}rpm hood {mapHood:F0} | " +
                                    $"scored {s.scored}/{s.fired} launched {s.launched} wheel {s.rpmAtLaunchAvg:F0} hoodErr {s.hoodErrAvg:+0.0;-0.0;0.0} avgDr {F(s.avgDr)} avgDLat {F(s.avgDLat)} tof {F(s.avgTof)} v0 {s.avgSpeed:F2}" +
                                    LaneNote());
                    SaveProgress();
                }
                _job.robotYawDeg = origYaw;
                _log.AppendLine($"VerifyAppliedMap TOTAL: {totalScored}/{totalFired} scored");
            }

            // ---------------- feed diagnostics ----------------
            private static readonly FieldInfo FeedingField =
                typeof(global::Obsidian).GetField("_feeding", BindingFlags.Instance | BindingFlags.NonPublic);
            private static readonly MethodInfo NearTrenchMethod =
                typeof(global::Obsidian).GetMethod("NearTrench", BindingFlags.Instance | BindingFlags.NonPublic);

            private void SampleFeed(ShotStats s)
            {
                if (_robot == null || _turret == null) return;
                s.frames++;
                if (FeedingField != null && (bool)FeedingField.GetValue(_robot)) s.feedFrames++;
                if (NearTrenchMethod != null && (bool)NearTrenchMethod.Invoke(_robot, null)) s.trenchFrames++;
                if ((bool)_turret.IsWrapping()) s.wrapFrames++;
                s.turretErrSum += Mathf.Abs((float)_turret.GetError());
            }

            // ---------------- speed probe ----------------
            private const BindingFlags Np = BindingFlags.Instance | BindingFlags.NonPublic;

            /// <summary>
            /// Re-enables the CAD hood colliders the first arc build switched off, destroys the generated arc and
            /// builds it again from the robot's current hood-arc fields, then reapplies the arc material and the
            /// self-collision ignores (both normally done once in LateInit).
            /// </summary>
            private void RebuildHoodArc()
            {
                var t = typeof(global::Obsidian);
                if (t.GetMethod("BuildHoodArc", Np) == null) return;   // arc is baked into the prefab now
                Transform hood = _hood.transform;
                Transform oldArc = hood.Find("Generated Hood Arc");
                float minRadius = (float)t.GetField("hoodCadColliderMinRadius", Np).GetValue(_robot);
                foreach (var c in hood.GetComponentsInChildren<Collider>(true))
                {
                    if (c.enabled || c.isTrigger || (oldArc != null && c.transform.IsChildOf(oldArc))) continue;
                    Vector3 radial = Vector3.ProjectOnPlane(c.bounds.center - hood.position, hood.right);
                    if (radial.magnitude >= minRadius) c.enabled = true;
                }
                if (oldArc != null) DestroyImmediate(oldArc.gameObject);
                t.GetField("_hoodArc", Np).SetValue(_robot, null);
                Physics.SyncTransforms();
                t.GetMethod("BuildHoodArc", Np).Invoke(_robot, null);
                var arc = t.GetField("_hoodArc", Np).GetValue(_robot) as Transform;
                _hoodArc = arc;
                if (arc != null)
                {
                    float f = (float)t.GetField("hoodArcFriction", Np).GetValue(_robot);
                    var mat = new PhysicMaterial("Obsidian Hood Arc")
                    {
                        dynamicFriction = f, staticFriction = f, bounciness = 0f,
                        frictionCombine = PhysicMaterialCombine.Maximum, bounceCombine = PhysicMaterialCombine.Minimum
                    };
                    foreach (var c in arc.GetComponentsInChildren<Collider>(true)) c.sharedMaterial = mat;
                }
                t.GetMethod("IgnoreSelfCollisions", Np).Invoke(_robot, null);
            }

            private IEnumerator SpeedProbe()
            {
                var t = typeof(global::Obsidian);
                var rollers = (ShooterInstances() ?? Array.Empty<RollerGroup.RollerInstance>())
                    .Select(i => i?.GetInteractionRoller()).Where(r => r != null).ToArray();
                var changeMotor = typeof(InteractionRoller).GetMethod("ChangeMotorV1", Np);
                var motorField = typeof(InteractionRoller).GetField("motor", Np);
                var origMotors = rollers.Select(r => motorField.GetValue(r)).ToArray();

                // remember every field a variant might touch so each variant starts from the prefab values
                var touched = new Dictionary<string, object>();
                foreach (string v in _job.probeVariants)
                {
                    int eq = v.IndexOf('=');
                    if (eq <= 0) continue;
                    string name = v.Substring(0, eq).Trim();
                    if (name == "motor" || touched.ContainsKey(name)) continue;
                    var f = t.GetField(name, Np);
                    if (f != null) touched[name] = f.GetValue(_robot);
                    else _log.AppendLine($"Probe: Obsidian has no field '{name}', variant will be skipped");
                }

                int n = Mathf.Min(_job.probeDistances.Length, Mathf.Min(_job.probeHoods.Length, _job.probeRpms.Length));
                _log.AppendLine($"Speed probe: {_job.probeBalls} balls per case, cases: " +
                                string.Join(", ", Enumerable.Range(0, n).Select(i => $"{_job.probeDistances[i]:F1} m / hood {_job.probeHoods[i]:F0} / {_job.probeRpms[i]:F0} rpm")));

                foreach (string variant in _job.probeVariants)
                {
                    // reset to prefab values
                    foreach (var kv in touched) t.GetField(kv.Key, Np).SetValue(_robot, kv.Value);
                    for (int i = 0; i < rollers.Length; i++) changeMotor?.Invoke(rollers[i], new[] { origMotors[i] });

                    bool ok = true;
                    int eq = variant.IndexOf('=');
                    if (eq > 0)
                    {
                        string name = variant.Substring(0, eq).Trim();
                        string val = variant.Substring(eq + 1).Trim();
                        if (name == "motor")
                        {
                            var m = Enum.Parse(typeof(InteractionRoller.RollerMotor), val);
                            foreach (var r in rollers) changeMotor?.Invoke(r, new[] { m });
                        }
                        else if (touched.ContainsKey(name))
                            t.GetField(name, Np).SetValue(_robot, float.Parse(val, System.Globalization.CultureInfo.InvariantCulture));
                        else ok = false;
                    }
                    if (!ok) continue;

                    // put the hood back at its spawn angle so the arc is rebuilt in the same pose as in LateInit
                    _hoodTargetField?.SetValue(_robot, 0f);
                    SetOverride(0f, 0f);
                    SetKeys(false, false);
                    yield return Hold(0.6f);
                    RebuildHoodArc();

                    _log.AppendLine($"\n== {variant}");
                    for (int ci = 0; ci < n; ci++)
                    {
                        float d = _job.probeDistances[ci], hood = _job.probeHoods[ci], rpm = _job.probeRpms[ci];
                        if (!TryPickSpot(d, out Vector3 spot, out _)) { _log.AppendLine($"  {d:F1} m: no clear spot"); continue; }
                        StatusSummary = $"Probe {variant}: {d:F1} m hood {hood:F0} {rpm:F0} rpm";
                        ShotStats s = null;
                        yield return Volley(spot, rpm, hood, _job.probeBalls, _job.ballInterval, r => s = r);
                        float vReq = RequiredSpeed(s.horizDistance, _hubPos.y - s.avgLaunchY, s.avgPitch);
                        _log.AppendLine($"  {d:F1} m hood {hood:F0} {rpm:F0} rpm: launched {s.launched}/{s.fired} scored {s.scored} medianDr {F(s.medianDr)} | " +
                                        $"v0 {s.avgSpeed:F2}±{s.speedStd:F2} pitch {s.avgPitch:F1}±{s.pitchStd:F1} needs ~{vReq:F2} | {s.FeedSummary}");
                        if (s.launched < s.fired)
                            foreach (var pb in s.perBall) _log.AppendLine("      " + pb);
                        SaveProgress();
                    }
                }

                foreach (var kv in touched) t.GetField(kv.Key, Np).SetValue(_robot, kv.Value);
                for (int i = 0; i < rollers.Length; i++) changeMotor?.Invoke(rollers[i], new[] { origMotors[i] });
                RebuildHoodArc();
            }

            // ---------------- balls per second ----------------
            /// <summary>For balls stuck inside the robot: where each one is (robot-local), how fast it moves and spins,
            /// and every collider it touches (robot parts by path, other balls by their position).</summary>
            private void JamContacts(List<Rigidbody> balls)
            {
                Transform R = _robot.transform;
                foreach (var rb in balls.OrderByDescending(b => R.InverseTransformPoint(b.position).y))
                {
                    var sc = rb.GetComponentInChildren<SphereCollider>();
                    float r = sc != null ? sc.radius * Mathf.Max(sc.transform.lossyScale.x, sc.transform.lossyScale.y, sc.transform.lossyScale.z) : 0.075f;
                    Vector3 lp = R.InverseTransformPoint(rb.position);
                    var parts = new List<string>();
                    foreach (var c in Physics.OverlapSphere(rb.position, r + 0.004f, ~0, QueryTriggerInteraction.Ignore))
                    {
                        if (c.attachedRigidbody == rb) continue;
                        if (c.attachedRigidbody != null && c.attachedRigidbody.GetComponent<RebuiltGamePieceController>() != null)
                        {
                            Vector3 o = R.InverseTransformPoint(c.attachedRigidbody.position);
                            parts.Add($"ball({o.x:F2},{o.y:F2},{o.z:F2})");
                            continue;
                        }
                        if (!c.transform.IsChildOf(R)) { parts.Add("field:" + c.name); continue; }
                        Vector3 cp = R.InverseTransformPoint(c.ClosestPoint(rb.position));
                        var roller = c.GetComponentInParent<InteractionRoller>();
                        string tag = roller != null ? $" [roller {roller.name} {roller.realRpm:F0}rpm]" : "";
                        parts.Add($"{RelPath(R, c.transform)} at ({cp.x:F3},{cp.y:F3},{cp.z:F3}){tag}");
                    }
                    Vector3 lv = R.InverseTransformDirection(rb.velocity);
                    _log.AppendLine($"        ball ({lp.x:F3},{lp.y:F3},{lp.z:F3}) v ({lv.x:F2},{lv.y:F2},{lv.z:F2}) spin {rb.angularVelocity.magnitude * 9.549f:F0} rpm touches: " +
                                    (parts.Count == 0 ? "nothing" : string.Join("; ", parts)));
                }
            }

            /// <summary>Places balls where a jam was seen and holds Shoot: does the feed clear them, per variant.</summary>
            private IEnumerator JamSeedTest()
            {
                _wheelIr = FirstShooterRoller();   // "shot" needs the wheel to have touched the ball
                if (!TryPickSpot(_job.bpsDistance, out Vector3 spot, out float line)) { _fit.error = "no bps spot"; yield break; }
                var deployedField = _rt.GetField("_intakeDeployed", Np);
                _log.AppendLine($"Jam seed test: {_job.jamSeedBalls.Length} ball(s) at {string.Join(" ", _job.jamSeedBalls.Select(v => $"({v.x:F3},{v.y:F3},{v.z:F3})"))}, " +
                                $"robot yaw {_job.jamSeedYaw:F0} at ({spot.x:F2},{spot.z:F2}), {_job.jamSeedSeconds:F1} s of Shoot, prefab map");
                foreach (string variant in _job.jamSeedVariants ?? new[] { "base" })
                {
                    var undo = ApplyBpsVariant(variant);
                    int cleared = 0, runs = 0;
                    for (int rep = 0; rep < Mathf.Max(1, _job.jamSeedRepeats); rep++)
                    {
                        deployedField?.SetValue(_robot, false);
                        KeepMatchEnabled();
                        CleanupBalls();
                        SetKeys(false, false);
                        RestoreMaps();
                        var pos = new Vector3(spot.x, _spawnY, spot.z);
                        Teleport(pos, _job.jamSeedYaw);
                        yield return new WaitForFixedUpdate();
                        Vector3 tp = _turret.transform.position;
                        Teleport(pos + new Vector3(spot.x - tp.x, 0f, spot.z - tp.z), _job.jamSeedYaw);
                        yield return Hold(0.8f);
                        SetKeys(true, false);
                        yield return Hold(_job.jamSeedAimSeconds);   // turret on target, wheel at speed
                        float turretYaw = Mathf.DeltaAngle(0f, (Quaternion.Inverse(_robot.transform.rotation) * _turret.transform.rotation).eulerAngles.y);
                        var tracked = new List<Tracked>();
                        foreach (var lp in _job.jamSeedBalls)
                        {
                            Vector3 wp = _robot.transform.TransformPoint(lp);
                            var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                            _spawnedBalls.Add(go);
                            var rb = go.GetComponent<Rigidbody>();
                            if (rb != null) { rb.velocity = _robot.GetComponent<Rigidbody>() != null ? _robot.GetComponent<Rigidbody>().velocity : Vector3.zero; rb.angularVelocity = Vector3.zero; }
                            tracked.Add(new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp });
                        }
                        Vector3 turretPos = _turret.transform.position;
                        Vector3 toHub = new Vector3(_hubPos.x - turretPos.x, 0f, _hubPos.z - turretPos.z).normalized;
                        Vector3 right = new Vector3(toHub.z, 0f, -toHub.x);
                        float t0 = Time.time, end = t0 + _job.jamSeedSeconds;
                        float firstShot = float.NaN;
                        while (Time.time < end)
                        {
                            KeepMatchEnabled(); PumpKeys();
                            yield return new WaitForFixedUpdate();
                            Step(tracked, toHub, right);
                            if (float.IsNaN(firstShot) && tracked.Any(b => b.launched && b.touched)) firstShot = Time.time - t0;
                        }
                        SetKeys(false, false);
                        int shot = tracked.Count(b => b.launched && b.touched);
                        int scored = tracked.Count(b => b.scored);
                        int escaped = tracked.Count(b => !b.launched && b.rb != null && !InsideRobot(b.rb.position));
                        var left = tracked.Where(b => !b.launched && b.rb != null && InsideRobot(b.rb.position)).ToList();
                        runs++;
                        if (left.Count == 0) cleared++;
                        _log.AppendLine($"  [{variant}] turret yaw {turretYaw:+0;-0;0} deg: {shot}/{tracked.Count} shot{(float.IsNaN(firstShot) ? "" : $" (first at {firstShot:F2} s)")}, {scored} scored, {escaped} fell out unshot, {left.Count} left");
                        if (left.Count > 0) JamContacts(left.Select(b => b.rb).ToList());
                        CleanupBalls();
                        SaveProgress();
                    }
                    undo();
                    _log.AppendLine($"  [{variant}] cleared {cleared}/{runs}");
                    SaveProgress();
                }
                _log.AppendLine("JAM SEED DONE");
            }

            private IEnumerator BpsTest()
            {
                _wheelIr = FirstShooterRoller();
                if (!TryPickSpot(_job.bpsDistance, out Vector3 spot, out float line)) { _fit.error = "no clear spot for the BPS test"; yield break; }
                _log.AppendLine($"BPS test: {_job.bpsDistance:F1} m spot ({spot.x:F2},{spot.z:F2}) line {line:+0;-0;0}deg, prefab map, hopper loads " +
                                $"{string.Join("/", _job.bpsLoads)}, robot yaw {string.Join("/", _job.bpsYaws)} (times are game seconds)");
                var allRates = new List<float>();
                var deployedField = typeof(global::Obsidian).GetField("_intakeDeployed", Np);
                var summaries = new List<string>();
                foreach (string variant in _job.bpsVariants == null || _job.bpsVariants.Length == 0 ? new[] { "base" } : _job.bpsVariants)
                {
                var undoVariant = ApplyBpsVariant(variant);
                _log.AppendLine($"== {variant}");
                var rates = new List<float>();
                int totLoaded = 0, totShot = 0, totLeft = 0, totScored = 0;
                var kindTotals = new Dictionary<string, int>();
                foreach (string mode in _job.bpsIntakeModes ?? new[] { "stowed" })
                foreach (int load in _job.bpsLoads)
                    foreach (float yaw in _job.bpsYaws)
                    for (int rep = 0; rep < Mathf.Max(1, _job.bpsRepeats); rep++)
                    {
                        bool viaIntake = mode == "intake";
                        bool loadDeployed = mode == "full" || viaIntake;
                        deployedField?.SetValue(_robot, loadDeployed);
                        KeepMatchEnabled();
                        CleanupBalls();
                        SetKeys(false, false);
                        RestoreMaps();
                        var pos = new Vector3(spot.x, _spawnY, spot.z);
                        Teleport(pos, yaw);
                        yield return new WaitForFixedUpdate();
                        Vector3 tp = _turret.transform.position;
                        Teleport(pos + new Vector3(spot.x - tp.x, 0f, spot.z - tp.z), yaw);
                        StatusSummary = $"BPS: intake {mode}, load {load}, yaw {yaw:F0}";
                        yield return Hold(loadDeployed ? 1.6f : 0.8f);   // let the intake stow (or deploy) before loading

                        // load the hopper in waves of 6
                        var tracked = new List<Tracked>();
                        if (viaIntake)
                        {
                            // as in a match: balls rolled into the deployed intake while Intake is held
                            SetKeys(false, true);
                            for (int bi = 0; bi < load; bi++)
                            {
                                float lx = _job.bpsIntakeLanes[bi % _job.bpsIntakeLanes.Length];
                                Vector3 wp = _robot.transform.TransformPoint(new Vector3(lx, 0.078f, _job.bpsIntakeSpawnZ));
                                var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                                _spawnedBalls.Add(go);
                                var rb = go.GetComponent<Rigidbody>();
                                if (rb != null) { rb.velocity = -_robot.transform.forward * _job.bpsIntakeRollSpeed; rb.angularVelocity = Vector3.zero; }
                                tracked.Add(new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp });
                                yield return Hold(_job.bpsIntakeInterval);
                            }
                            yield return Hold(1.5f);
                            SetKeys(false, false);
                        }
                        else if (_job.bpsFillGrid && _job.hopperFillX.Length > 0)
                        {
                            foreach (float fy in _job.hopperFillY)
                            {
                                foreach (float fz in _job.hopperFillZ)
                                    foreach (float fx in _job.hopperFillX)
                                    {
                                        if (tracked.Count >= load) break;
                                        if (!loadDeployed && fz > _job.bpsStowedFillMaxZ) continue;
                                        Vector3 wp = _robot.transform.TransformPoint(new Vector3(fx, fy, fz));
                                        var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                                        _spawnedBalls.Add(go);
                                        var rb = go.GetComponent<Rigidbody>();
                                        if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                                        tracked.Add(new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp });
                                    }
                                yield return Hold(0.35f);
                            }
                        }
                        else
                        for (int bi = 0; bi < load; bi++)
                        {
                            int w = bi % 6;
                            Vector3 local = _job.hopperDropLocal + new Vector3(((w % 3) - 1) * 0.09f, (w / 3) * 0.17f, 0f);
                            Vector3 wp = _robot.transform.TransformPoint(local);
                            var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                            _spawnedBalls.Add(go);
                            var rb = go.GetComponent<Rigidbody>();
                            if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                            tracked.Add(new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp });
                            if (w == 5 || bi == load - 1) yield return Hold(0.4f);
                        }
                        yield return Hold(_job.bpsSettleSeconds);
                        int loaded = tracked.Count(b => b.rb != null && InsideRobot(b.rb.position, loadDeployed) && _robot.transform.InverseTransformPoint(b.rb.position).y > 0.15f);
                        var outside = tracked.Where(b => b.rb != null && !InsideRobot(b.rb.position, loadDeployed))
                            .Select(b => _robot.transform.InverseTransformPoint(b.rb.position)).ToList();
                        if (outside.Count > 0)
                            _log.AppendLine($"    after loading, {outside.Count} ball(s) outside the robot, robot-local: " +
                                            string.Join(" ", outside.Take(8).Select(v => $"({v.x:F2},{v.y:F2},{v.z:F2})")));
                        {
                            // fuel staging: is a fuel at the kicker, is the spindexer stopped, and where the balls near the kicker sit
                            var stagedField = _robot.GetType().GetField("_fuelStaged", Np);
                            var spx0 = GroupRollers("spindexerRollers").FirstOrDefault();
                            var nearKicker = tracked.Where(b => b.rb != null && NearKickerEntry(_robot.transform.InverseTransformPoint(b.rb.position)))
                                .Select(b => _robot.transform.InverseTransformPoint(b.rb.position)).OrderBy(v => v.y).ToList();
                            _log.AppendLine($"    before Shoot: staged {(stagedField != null ? stagedField.GetValue(_robot) : "n/a")}, spindexer {(spx0 != null ? spx0.realRpm : float.NaN):F0} rpm, " +
                                            $"{nearKicker.Count} in the kicker zone: {string.Join(" ", nearKicker.Select(v => $"({v.x:F3},{v.y:F3},{v.z:F3})"))}");
                        }

                        Vector3 turretPos = _turret.transform.position;
                        Vector3 toHub = new Vector3(_hubPos.x - turretPos.x, 0f, _hubPos.z - turretPos.z).normalized;
                        Vector3 right = new Vector3(toHub.z, 0f, -toHub.x);
                        if (mode == "deployed" || loadDeployed) deployedField?.SetValue(_robot, true);
                        bool ext = mode == "deployed" || loadDeployed;
                        SetKeys(true, false);
                        float t0 = Time.time, lastLaunch = float.NaN, deadline = t0 + 30f;
                        var spx = GroupRollers("spindexerRollers").FirstOrDefault();
                        var kck = GroupRollers("kickerRollers").FirstOrDefault();
                        var timeline = new List<(float t, bool feed, float err, float spRpm, float kRpm, int inKicker, int inHopper)>();
                        var wasInside = tracked.ToDictionary(b => b, b => b.rb != null && InsideRobot(b.rb.position, ext));
                        var lastInsideLocal = new Dictionary<Tracked, Vector3>();
                        var exits = new List<string>();
                        var unjamField = _robot.GetType().GetField("_unjamCount", Np);
                        int unjam0 = unjamField != null ? (int)unjamField.GetValue(_robot) : 0;
                        int stallDumps = 0; float stallSince = float.NaN;
                        while (Time.time < deadline)
                        {
                            KeepMatchEnabled();
                            PumpKeys();
                            yield return new WaitForFixedUpdate();
                            Step(tracked, toHub, right);
                            int ik = 0, ih = 0;
                            foreach (var b in tracked)
                            {
                                if (b.rb == null) continue;
                                bool inside = InsideRobot(b.rb.position, ext);
                                Vector3 lp = _robot.transform.InverseTransformPoint(b.rb.position);
                                if (inside)
                                {
                                    lastInsideLocal[b] = lp;
                                    if (InKicker(lp)) ik++; else ih++;
                                }
                                else if (wasInside[b] && !b.launched)
                                    exits.Add($"t+{Time.time - t0:F1}s from ({lastInsideLocal.GetValueOrDefault(b).x:F2},{lastInsideLocal.GetValueOrDefault(b).y:F2},{lastInsideLocal.GetValueOrDefault(b).z:F2})");
                                wasInside[b] = inside;
                            }
                            bool feedNow = FeedingField != null && (bool)FeedingField.GetValue(_robot);
                            {
                                // a stall: Shoot held, balls in the robot, no shot for 1 s; dump the kicker once per stall (2 max)
                                float since = float.IsNaN(lastLaunch) ? t0 : lastLaunch;
                                if (Time.time - since > 1.0f && ih + ik > 0)
                                {
                                    if (float.IsNaN(stallSince) && stallDumps < 2)
                                    {
                                        stallSince = since; stallDumps++;
                                        int pulses = unjamField != null ? (int)unjamField.GetValue(_robot) - unjam0 : -1;
                                        _log.AppendLine($"      stall at t+{Time.time - t0:F1}s (no shot since t+{since - t0:F1}s), feeding {feedNow}, {pulses} unjam pulse(s) so far, kicker {(kck != null ? kck.realRpm : float.NaN):F0} rpm; balls near the kicker:");
                                        JamContacts(tracked.Where(b => !b.launched && b.rb != null && InKicker(_robot.transform.InverseTransformPoint(b.rb.position))).Select(b => b.rb).ToList());
                                    }
                                }
                                else if (Time.time - since <= 1.0f) stallSince = float.NaN;
                            }
                            timeline.Add((Time.time, feedNow, Mathf.Abs((float)_turret.GetError()), spx != null ? spx.realRpm : float.NaN, kck != null ? kck.realRpm : float.NaN, ik, ih));
                            var shotsNow = tracked.Where(b => b.launched && b.touched).ToList();
                            if (shotsNow.Count > 0) lastLaunch = shotsNow.Max(b => b.launchTime);
                            int left = tracked.Count(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, ext));
                            if (left == 0 && shotsNow.Count > 0 && Time.time > lastLaunch + 1.5f) break;
                            if (shotsNow.Count > 0 && Time.time > lastLaunch + 3f) break;
                        }
                        // let the last balls land before reading the score
                        float landBy = Time.time + 1.5f;
                        while (Time.time < landBy) { KeepMatchEnabled(); PumpKeys(); yield return new WaitForFixedUpdate(); Step(tracked, toHub, right); }
                        SetKeys(false, false);

                        var shots = tracked.Where(b => b.launched && b.touched).OrderBy(b => b.launchTime).ToList();
                        int popped = tracked.Count(b => b.launched && !b.touched);
                        int stuck = tracked.Count(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, ext));
                        int scored = tracked.Count(b => b.scored);
                        totLoaded += loaded; totShot += shots.Count; totLeft += stuck; totScored += scored;
                        if (shots.Count >= 2)
                        {
                            float first = shots[0].launchTime, last = shots[shots.Count - 1].launchTime;
                            float steady = (shots.Count - 1) / Mathf.Max(1e-3f, last - first);
                            float overall = shots.Count / Mathf.Max(1e-3f, last - t0);
                            var gaps = shots.Zip(shots.Skip(1), (a, b) => b.launchTime - a.launchTime).OrderBy(x => x).ToList();
                            float median = gaps[gaps.Count / 2];
                            allRates.Add(steady);
                            rates.Add(steady);
                            _log.AppendLine($"  intake {mode,-8} load {load,2} yaw {yaw,3:F0}: {loaded} in the hopper after settling, {shots.Count} shot, {scored} scored, {popped} popped out, {stuck} left inside | " +
                                            $"first shot {first - t0:F2} s after Shoot, last {last - t0:F2} s | {steady:F2} balls/s while firing " +
                                            $"(median gap {median:F2} s, longest {gaps[gaps.Count - 1]:F2} s), {overall:F2} balls/s counting spin-up");
                            // what the feed was doing during each long gap
                            for (int gi = 1; gi < shots.Count; gi++)
                            {
                                float ga = shots[gi - 1].launchTime, gb = shots[gi].launchTime;
                                if (gb - ga < 0.4f) continue;
                                var seg = timeline.Where(x => x.t > ga && x.t < gb).ToList();
                                if (seg.Count == 0) continue;
                                _log.AppendLine($"      gap {ga - t0:F2}-{gb - t0:F2} s: feeding {100f * seg.Count(x => x.feed) / seg.Count:F0}% of it, turret err avg {seg.Average(x => x.err):F1} max {seg.Max(x => x.err):F1} deg, " +
                                                $"spindexer {seg.Average(x => x.spRpm):F0} rpm, kicker {seg.Average(x => x.kRpm):F0} rpm, balls in kicker {seg.Average(x => x.inKicker):F1}, in hopper {seg.Average(x => x.inHopper):F1}");
                            }
                        }
                        else
                            _log.AppendLine($"  intake {mode,-8} load {load,2} yaw {yaw,3:F0}: {loaded} in the hopper, only {shots.Count} shot ({popped} popped, {stuck} left inside)");
                        if (exits.Count > 0) _log.AppendLine($"      left the robot without being shot: {string.Join("; ", exits.Take(8))}");
                        var leftover = tracked.Where(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, ext))
                            .Select(b => _robot.transform.InverseTransformPoint(b.rb.position)).ToList();
                        if (leftover.Count > 0) _log.AppendLine($"      still inside at the end (robot-local): {string.Join(" ", leftover.Take(8).Select(v => $"({v.x:F2},{v.y:F2},{v.z:F2})"))}");
                        {
                            int pulsesRun = unjamField != null ? (int)unjamField.GetValue(_robot) - unjam0 : -1;
                            var cats = leftover.GroupBy(LeftoverKind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}").ToList();
                            foreach (var lv in leftover) { string kd = LeftoverKind(lv); kindTotals[kd] = kindTotals.GetValueOrDefault(kd) + 1; }
                            _log.AppendLine($"      unjam pulses {pulsesRun}; left by place: {(cats.Count == 0 ? "none" : string.Join(", ", cats))}");
                        }
                        if (leftover.Count > 0) JamContacts(tracked.Where(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, ext)).Select(b => b.rb).ToList());
                        CleanupBalls();
                        SaveProgress();
                    }
                undoVariant();
                string sum = $"[{variant}] {(rates.Count > 0 ? rates.Average() : 0f):F2} balls/s while firing ({(rates.Count > 0 ? rates.Min() : 0f):F2}..{(rates.Count > 0 ? rates.Max() : 0f):F2}) | " +
                             $"loaded {totLoaded}, shot {totShot}, scored {totScored}, left inside {totLeft}, lost {totLoaded - totShot - totLeft}" +
                             $" | left by place: {string.Join(", ", kindTotals.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))}";
                summaries.Add(sum);
                _log.AppendLine("  " + sum);
                SaveProgress();
                }
                _log.AppendLine("BPS summary:");
                foreach (var sm in summaries) _log.AppendLine("  " + sm);
                if (allRates.Count > 0)
                    _log.AppendLine($"BPS while firing: {allRates.Average():F2} average ({allRates.Min():F2}..{allRates.Max():F2})");
            }

            /// <summary>Where a leftover ball sits (robot-local): the front trough on the bumper behind the stowed ramp, the
            /// stowed intake's cover shelf, the front-left corner, the kicker, the intake floor, or elsewhere in the hopper.</summary>
            private static string LeftoverKind(Vector3 l)
            {
                if (l.z > 0.45f) return "intake";
                if (l.z > 0.38f) return "trough";
                if (InKicker(l)) return "kicker";
                if (l.x < -0.20f && l.z > 0.08f && l.z < 0.20f && l.y < 0.27f) return "corner";
                if (l.z > 0.20f) return "shelf";
                return "hopper";
            }

            // the kicker column plus its entrance from the spindexer's back row (robot-local)
            private static bool NearKickerEntry(Vector3 l) => l.x > -0.30f && l.x < 0.10f && l.z > -0.20f && l.z < 0.05f && l.y > 0.08f && l.y < 0.45f;

            // robot-local box around the kicker column (turret axis at x -0.14, z -0.076)
            private static bool InKicker(Vector3 l) => l.x > -0.26f && l.x < -0.02f && l.z > -0.17f && l.z < 0.02f && l.y > 0.08f && l.y < 0.40f;

            // with the intake deployed the hopper extends over it, out to about z 0.70
            private bool InsideRobot(Vector3 world, bool intakeOut = false)
            {
                Vector3 l = _robot.transform.InverseTransformPoint(world);
                return Mathf.Abs(l.x) < 0.45f && l.z > -0.45f && l.z < (intakeOut ? 0.70f : 0.45f) && l.y > 0.03f && l.y < 0.9f;
            }

            /// <summary>Applies a BPS variant ("roller:&lt;GameObject name&gt;.&lt;field&gt;=v", "obs.&lt;field&gt;=v"; an
            /// InteractionRoller field takes a roller GameObject name or "none") and returns the undo.</summary>
            private Action ApplyBpsVariant(string variant)
            {
                var undo = new List<Action>();
                foreach (string part in (variant ?? "").Split(';'))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = part.Substring(0, eq).Trim(), v = part.Substring(eq + 1).Trim();
                    if (k == "box")
                    {
                        // a ball-only box on the chassis: box=cx|cy|cz|sx|sy|sz|rotX (robot-local metres, degrees about x)
                        var f = v.Split('|').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                        var go = new GameObject("Variant Ball Box");
                        go.transform.SetParent(_robot.transform, false);
                        go.transform.localPosition = new Vector3(f[0], f[1], f[2]);
                        go.transform.localRotation = Quaternion.Euler(f.Length > 6 ? f[6] : 0f, 0f, 0f);
                        var bc = go.AddComponent<BoxCollider>();
                        Vector3 ls = _robot.transform.lossyScale;
                        bc.size = new Vector3(f[3] / ls.x, f[4] / ls.y, f[5] / ls.z);
                        int gp = LayerMask.GetMask("GamePiece1", "GamePiece2", "GamePieceAlt");
                        bc.excludeLayers = ~gp;
                        Physics.SyncTransforms();
                        undo.Add(() => UnityEngine.Object.Destroy(go));
                        continue;
                    }
                    if (k.StartsWith("roller:"))
                    {
                        string spec = k.Substring(7);
                        int dot = spec.LastIndexOf('.');
                        if (dot <= 0) continue;
                        string goName = spec.Substring(0, dot), field = spec.Substring(dot + 1);
                        var hits = _robot.GetComponentsInChildren<InteractionRoller>(true).Where(x => x.name == goName).ToList();
                        if (hits.Count == 0) _log.AppendLine($"  (variant: no roller named {goName})");
                        foreach (var r in hits)
                        {
                            var snap = SnapshotRoller(r);
                            if (SetRollerField(r, field, v)) undo.Add(() => RestoreRoller(r, snap));
                            else _log.AppendLine($"  (variant: could not set {field} on {goName})");
                        }
                    }
                    else if (k == "off" || k == "on")
                    {
                        bool en = k == "on";
                        var cols = _robot.GetComponentsInChildren<Collider>(true).Where(c => RelPath(_robot.transform, c.transform).EndsWith(v)).ToList();
                        if (cols.Count == 0) _log.AppendLine($"  (variant: no collider path ends with {v})");
                        foreach (var c in cols)
                        {
                            bool was = c.enabled;
                            c.enabled = en;
                            undo.Add(() => c.enabled = was);
                        }
                    }
                    else if (k.StartsWith("rollerat:"))
                    {
                        // rollerat:x|y|z:field
                        var bits = k.Substring(9).Split(':');
                        if (bits.Length != 2) continue;
                        var xyz = bits[0].Split('|').Select(t => float.Parse(t, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                        var at = new Vector3(xyz[0], xyz[1], xyz[2]);
                        var r = _robot.GetComponentsInChildren<InteractionRoller>(true)
                            .OrderBy(x => (_robot.transform.InverseTransformPoint(x.transform.position) - at).sqrMagnitude).FirstOrDefault();
                        if (r == null) continue;
                        var snap = SnapshotRoller(r);
                        if (SetRollerField(r, bits[1], v)) { undo.Add(() => RestoreRoller(r, snap)); _log.AppendLine($"  (variant: {RelPath(_robot.transform, r.transform)} {bits[1]}={v})"); }
                        else _log.AppendLine($"  (variant: could not set {bits[1]} on {r.name})");
                    }
                    else if (k.StartsWith("obs."))
                    {
                        var f = (_rt ?? typeof(global::Obsidian)).GetField(k.Substring(4), Np);
                        if (f == null) { _log.AppendLine($"  (variant: no Obsidian field {k.Substring(4)})"); continue; }
                        object old = f.GetValue(_robot);
                        object nv = f.FieldType == typeof(InteractionRoller)
                            ? (v == "none" ? null : _robot.GetComponentsInChildren<InteractionRoller>(true).FirstOrDefault(x => x.name == v))
                            : ParseFieldValue(f.FieldType, v);
                        f.SetValue(_robot, nv);
                        undo.Add(() => f.SetValue(_robot, old));
                    }
                }
                return () => { for (int i = undo.Count - 1; i >= 0; i--) undo[i](); };
            }

            // ---------------- sprung intake ramp test ----------------
            // ---------------- full-hopper shooting ----------------
            private void CaptureRelPoses()
            {
                _rbs = _robot.GetComponentsInChildren<Rigidbody>(true);
                _relPos = new Vector3[_rbs.Length];
                _relRot = new Quaternion[_rbs.Length];
                for (int i = 0; i < _rbs.Length; i++)
                {
                    _relPos[i] = _robot.transform.InverseTransformPoint(_rbs[i].transform.position);
                    _relRot[i] = Quaternion.Inverse(_robot.transform.rotation) * _rbs[i].transform.rotation;
                }
            }

            /// <summary>Deploys the intake (as a full hopper is shot in a match), re-records the moving parts' poses so
            /// teleports keep it out, and grows the in-field footprint to the robot's solid colliders with it out.</summary>
            private IEnumerator DeployIntakeForHopper()
            {
                if (_job.hopperDeployIntake)
                {
                    SetKeys(false, true);
                    yield return Hold(1.2f);
                    SetKeys(false, false);
                    yield return Hold(0.8f);
                }
                CaptureRelPoses();
                Transform R = _robot.transform;
                float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
                foreach (var c in _robot.GetComponentsInChildren<Collider>())
                {
                    if (!c.enabled || c.isTrigger) continue;
                    string ln = LayerMask.LayerToName(c.gameObject.layer);
                    if (ln.StartsWith("GamePiece") || ln == "Fuel") continue;
                    var b = c.bounds;
                    for (int k = 0; k < 8; k++)
                    {
                        var w = new Vector3((k & 1) == 0 ? b.min.x : b.max.x, b.center.y, (k & 4) == 0 ? b.min.z : b.max.z);
                        var l = R.InverseTransformPoint(w);
                        x0 = Mathf.Min(x0, l.x); x1 = Mathf.Max(x1, l.x); z0 = Mathf.Min(z0, l.z); z1 = Mathf.Max(z1, l.z);
                    }
                }
                if (x1 > x0)
                {
                    _footCenter = new Vector3((x0 + x1) * 0.5f, 0f, (z0 + z1) * 0.5f);
                    _footExt = new Vector3((x1 - x0) * 0.5f, 0f, (z1 - z0) * 0.5f);
                }
                int preloads = _robot.GetComponentsInChildren<Collider>().Count(c => c.enabled && LayerMask.LayerToName(c.gameObject.layer).StartsWith("GamePiece"));
                _log.AppendLine($"Hopper runs: intake {(_job.hopperDeployIntake ? "deployed" : "stowed")}, robot footprint now x {x0:F2}..{x1:F2} z {z0:F2}..{z1:F2} (robot-local), " +
                                $"{preloads} game-piece collider(s) still on the robot, fill grid {_job.hopperFillX.Length}x{_job.hopperFillZ.Length}x{_job.hopperFillY.Length}");
            }

            /// <summary>Prefab table value at the robot's interpolation distance (robot root to the hub node), clamped at the ends.</summary>
            private static float TableAt(DistanceValue[] map, float d)
            {
                if (map == null || map.Length == 0) return float.NaN;
                var m = map.OrderBy(x => x.distance).ToArray();
                if (d <= m[0].distance) return m[0].value;
                if (d >= m[^1].distance) return m[^1].value;
                for (int i = 1; i < m.Length; i++)
                    if (d <= m[i].distance) return Mathf.Lerp(m[i - 1].value, m[i].value, (d - m[i - 1].distance) / (m[i].distance - m[i - 1].distance));
                return m[^1].value;
            }

            /// <summary>
            /// One full-hopper volley: robot on the spot (intake as left by DeployIntakeForHopper), hopper filled on the
            /// hopperFill grid and settled, then Shoot is held while the robot's own roller bed / kickers feed until the
            /// hopper is empty or nothing has launched for 4 s. Stats count every ball that settled in the hopper.
            /// </summary>
            private IEnumerator HopperVolley(Vector3 spot, float rpm, float hood, bool usePrefabMap, Action<ShotStats> done)
            {
                KeepMatchEnabled();
                CleanupBalls();
                SetKeys(false, false);
                if (usePrefabMap) RestoreMaps();
                else SetOverride(rpm, hood);
                var pos = new Vector3(spot.x, _spawnY, spot.z);
                float yaw = SpotYaw(spot);
                Teleport(pos, yaw);
                yield return new WaitForFixedUpdate();
                Vector3 tp = _aimOrigin.position;
                Teleport(pos + new Vector3(spot.x - tp.x, 0f, spot.z - tp.z), yaw);
                yield return Hold(0.5f);

                var tracked = new List<Tracked>();
                int perLayer = Mathf.Max(1, _job.hopperFillX.Length * _job.hopperFillZ.Length);
                foreach (float y in _job.hopperFillY)
                {
                    foreach (float z in _job.hopperFillZ)
                        foreach (float x in _job.hopperFillX)
                        {
                            Vector3 wp = _robot.transform.TransformPoint(new Vector3(x, y, z));
                            var go = Instantiate(_fuelPrefab, wp, Quaternion.identity, _gpParent);
                            _spawnedBalls.Add(go);
                            var rb = go.GetComponent<Rigidbody>();
                            if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                            tracked.Add(new Tracked { go = go, rb = rb, ctrl = go.GetComponent<RebuiltGamePieceController>(), spawnTime = Time.time, prevPos = wp });
                        }
                    yield return Hold(0.35f);
                }
                yield return Hold(_job.bpsSettleSeconds);
                var inHopper = tracked.Where(b => b.rb != null && InsideRobot(b.rb.position, true)).ToList();
                var stats = new ShotStats { fired = inHopper.Count, loaded = inHopper.Count };
                Vector3 turretPos = _aimOrigin.position;
                stats.horizDistance = Vector2.Distance(new Vector2(turretPos.x, turretPos.z), new Vector2(_tgtPos.x, _tgtPos.z));
                Vector3 toHub = new Vector3(_tgtPos.x - turretPos.x, 0f, _tgtPos.z - turretPos.z).normalized;
                Vector3 right = new Vector3(toHub.z, 0f, -toHub.x);

                SetKeys(true, false);
                float t0 = Time.time, lastLaunch = t0, deadline = t0 + _job.hopperShootSeconds;
                int launchedSoFar = 0;
                while (Time.time < deadline)
                {
                    KeepMatchEnabled();
                    PumpKeys();
                    yield return new WaitForFixedUpdate();
                    Step(inHopper, toHub, right);
                    int ln = inHopper.Count(b => b.launched);
                    if (ln > launchedSoFar) { launchedSoFar = ln; lastLaunch = Time.time; }
                    int inside = inHopper.Count(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, true));
                    if (inside == 0 && Time.time > lastLaunch + 1.5f) break;
                    if (Time.time > lastLaunch + 4f) break;
                }
                stats.interpDistance = _fwInterp.Distance;
                float landBy = Time.time + 2f;
                while (Time.time < landBy) { KeepMatchEnabled(); PumpKeys(); yield return new WaitForFixedUpdate(); Step(inHopper, toHub, right); }
                SetKeys(false, false);

                stats.launched = inHopper.Count(b => b.launched);
                var measured = inHopper.Where(b => b.launched && b.measured).ToList();
                if (measured.Count > 0)
                {
                    stats.avgSpeed = measured.Average(b => b.launchSpeed);
                    stats.avgPitch = measured.Average(b => b.launchPitch);
                    stats.speedStd = Std(measured.Select(b => b.launchSpeed));
                    stats.pitchStd = Std(measured.Select(b => b.launchPitch));
                    stats.hoodErrAvg = measured.Average(b => b.hoodErr);
                    stats.rpmAtLaunchAvg = measured.Average(b => b.wheelRpm);
                }
                stats.scored = inHopper.Count(b => b.scored);
                stats.leftInside = inHopper.Count(b => !b.launched && b.rb != null && InsideRobot(b.rb.position, true));
                var launchTimes = inHopper.Where(b => b.launched).Select(b => b.launchTime).OrderBy(x => x).ToList();
                if (launchTimes.Count >= 2) stats.bps = (launchTimes.Count - 1) / Mathf.Max(1e-3f, launchTimes[^1] - launchTimes[0]);
                var crossed = inHopper.Where(b => b.crossed).ToList();
                stats.crossed = crossed.Count;
                if (crossed.Count > 0)
                {
                    var drs = crossed.Select(b => b.dr).OrderBy(x => x).ToList();
                    stats.medianDr = drs.Count % 2 == 1 ? drs[drs.Count / 2] : 0.5f * (drs[drs.Count / 2 - 1] + drs[drs.Count / 2]);
                    stats.avgDr = drs.Average();
                    stats.avgDLat = crossed.Average(b => b.dLat);
                    stats.avgTof = crossed.Average(b => b.tof);
                    stats.drStd = Std(drs);
                }
                _lastTracked = inHopper;
                CleanupBalls();
                done(stats);
            }

            private string HopperLine(ShotStats s) =>
                $"loaded {s.loaded}, launched {s.launched}, scored {s.scored} ({(s.loaded > 0 ? 100f * s.scored / s.loaded : 0f):F0}%), left inside {s.leftInside} | " +
                $"range error median {F(s.medianDr)} avg {F(s.avgDr)} std {F(s.drStd)}, sideways {F(s.avgDLat)} | v0 {s.avgSpeed:F2}+/-{s.speedStd:F2} pitch {s.avgPitch:F1}+/-{s.pitchStd:F1} " +
                $"hoodErr {s.hoodErrAvg:+0.0;-0.0;0.0} | {s.bps:F1} balls/s";

            /// <summary>
            /// Full-hopper feed variants at one distance with the prefab table: scoring, exit-speed spread and range
            /// spread per variant, and what the spread tracks (the gap to the ball before, launch order, sideways position).
            /// </summary>
            private IEnumerator HopperTest()
            {
                if (!TryPickSpot(_job.hopperTestDistance, out Vector3 park, out _)) { _fit.error = "no spot"; yield break; }
                Teleport(new Vector3(park.x, _spawnY, park.z), SpotYaw(park));
                yield return DeployIntakeForHopper();
                if (!TryPickSpot(_job.hopperTestDistance, out Vector3 spot, out float ang)) { _fit.error = "no spot with the intake out"; yield break; }
                _log.AppendLine($"Hopper test at {_job.hopperTestDistance:F2} m from ({spot.x:F2},{spot.z:F2}) {ang:+0;-0;0}deg, prefab table, {_job.hopperTestRepeats} full hopper(s) per variant");
                foreach (string variant in _job.hopperTestVariants ?? new[] { "base" })
                {
                    var undo = ApplyBpsVariant(variant);
                    var balls = new List<Tracked>();
                    int loaded = 0, scored = 0, leftIn = 0;
                    var rates = new List<float>();
                    for (int r = 0; r < Mathf.Max(1, _job.hopperTestRepeats); r++)
                    {
                        ShotStats s = null;
                        StatusSummary = $"hopper test {variant} #{r + 1}";
                        yield return HopperVolley(spot, 0f, 0f, true, x => s = x);
                        loaded += s.loaded; scored += s.scored; leftIn += s.leftInside;
                        if (!float.IsNaN(s.bps)) rates.Add(s.bps);
                        balls.AddRange(_lastTracked.Where(b => b.launched && b.measured));
                    }
                    undo();
                    var crossed = balls.Where(b => b.crossed).ToList();
                    string Stat(IEnumerable<float> xs) { var l = xs.ToList(); return l.Count == 0 ? "-" : $"{l.Average():F2}+/-{Std(l):F2}"; }
                    // gap to the ball launched just before (same volley), and launch order within the volley
                    var byVolley = balls.OrderBy(b => b.launchTime).ToList();
                    var gaps = new Dictionary<Tracked, float>();
                    for (int i = 1; i < byVolley.Count; i++)
                    {
                        float g = byVolley[i].launchTime - byVolley[i - 1].launchTime;
                        if (g < 3f) gaps[byVolley[i]] = g;
                    }
                    float medGap = gaps.Count > 0 ? gaps.Values.OrderBy(x => x).ElementAt(gaps.Count / 2) : float.NaN;
                    var close = gaps.Where(kv => kv.Value < medGap).Select(kv => kv.Key).ToList();
                    var spaced = gaps.Where(kv => kv.Value >= medGap).Select(kv => kv.Key).ToList();
                    var mid = balls.Where(b => Mathf.Abs(b.launchX) < 0.10f).ToList();
                    var edge = balls.Where(b => Mathf.Abs(b.launchX) >= 0.10f).ToList();
                    _log.AppendLine($"  {variant,-44} scored {scored}/{loaded} ({(loaded > 0 ? 100f * scored / loaded : 0f):F0}%), left inside {leftIn} | v0 {Stat(balls.Select(b => b.launchSpeed))} m/s, " +
                                    $"range error {Stat(crossed.Select(b => b.dr))} m | {(rates.Count > 0 ? rates.Average() : 0f):F1} balls/s");
                    _log.AppendLine($"      by gap to the ball before (median {medGap:F2} s): closer v0 {Stat(close.Select(b => b.launchSpeed))}, further v0 {Stat(spaced.Select(b => b.launchSpeed))} | " +
                                    $"by position: middle v0 {Stat(mid.Select(b => b.launchSpeed))} ({mid.Count}), sides v0 {Stat(edge.Select(b => b.launchSpeed))} ({edge.Count}) | " +
                                    $"pitch {Stat(balls.Select(b => b.launchPitch))}");
                    SaveProgress();
                }
                _log.AppendLine("HOPPER TEST DONE");
            }

            private IEnumerator HopperMap(string mode)
            {
                if (_job.hopperFillX.Length == 0 || _job.hopperFillZ.Length == 0 || _job.hopperFillY.Length == 0) { _fit.error = "job hopperFillX/Z/Y not set"; yield break; }
                if (!TryPickSpot(2.0f, out Vector3 park, out _)) park = new Vector3(_hubPos.x + Mathf.Sign(_hubPos.x) * 2f, 0f, _hubPos.z);
                Teleport(new Vector3(park.x, _spawnY, park.z), SpotYaw(park));
                yield return DeployIntakeForHopper();
                var fwMap = _origFwMap; var hoodMap = _origHoodMap;
                float[] dists = mode == "hopperfill" ? new[] { _job.hopperFillDistance }
                    : mode == "hopperverify" && _job.verifyDistances != null && _job.verifyDistances.Length > 0 ? _job.verifyDistances : _job.distances;
                int totalScored = 0, totalLoaded = 0;
                for (int di = 0; di < dists.Length; di++)
                {
                    float d = dists[di];
                    if (!TryPickSpot(d, out Vector3 spot, out float ang))
                    {
                        _log.AppendLine($"HOPPER d={d:F2}m: skipped, no spot that keeps the whole robot (intake out) on the field");
                        continue;
                    }
                    // the robot's own interpolation distance from that spot: robot root to the hub node
                    Quaternion rot = Quaternion.Euler(0f, SpotYaw(spot), 0f);
                    Vector3 rootPos = new Vector3(spot.x, _spawnY, spot.z) - rot * new Vector3(_aimLocal.x, 0f, _aimLocal.z);
                    float mapD = Vector3.Distance(rootPos, _hubPos);
                    float rpm0 = TableAt(fwMap, mapD), hood0 = TableAt(hoodMap, mapD);
                    if (mode == "hoppermap" && _job.hopperHoods != null && di < _job.hopperHoods.Length && _job.hopperHoods[di] >= 0f) hood0 = _job.hopperHoods[di];
                    string head = $"HOPPER d={d:F2}m from ({spot.x:F2},{spot.z:F2}) {ang:+0;-0;0}deg{FootprintNote(spot)} | table at {mapD:F2} m: {rpm0:F0} rpm hood {hood0:F1}";
                    ShotStats s = null;
                    if (mode != "hoppermap")
                    {
                        StatusSummary = $"hopper {mode} d={d:F2}m";
                        yield return HopperVolley(spot, 0f, 0f, true, r => s = r);
                        totalScored += s.scored; totalLoaded += s.loaded;
                        _log.AppendLine(head);
                        _log.AppendLine($"  {HopperLine(s)}");
                        if (mode == "hopperfill")
                        {
                            var left = _lastTracked.Where(b => !b.launched && b.rb != null).Select(b => _robot.transform.InverseTransformPoint(b.rb.position)).ToList();
                            if (left.Count > 0) _log.AppendLine("  still in the robot (robot-local): " + string.Join(" ", left.Take(12).Select(v => $"({v.x:F2},{v.y:F2},{v.z:F2})")));
                        }
                        SaveProgress();
                        continue;
                    }
                    _log.AppendLine(head);
                    float rpm = rpm0 * (_job.hopperStartRpmScale > 0f ? _job.hopperStartRpmScale : 1f), prevRpm = float.NaN, prevDr = float.NaN, bestErr = float.PositiveInfinity, bestRpm = rpm0;
                    for (int it = 0; it < _job.hopperMapIterations; it++)
                    {
                        StatusSummary = $"hopper map d={d:F2}m {rpm:F0} rpm";
                        yield return HopperVolley(spot, rpm, hood0, false, r => s = r);
                        _log.AppendLine($"  {rpm,5:F0} rpm: {HopperLine(s)}");
                        SaveProgress();
                        if (s.crossed == 0) { prevRpm = float.NaN; rpm *= 1.08f; continue; }
                        float dr = s.medianDr;
                        if (Mathf.Abs(dr) < bestErr) { bestErr = Mathf.Abs(dr); bestRpm = rpm; }
                        if (Mathf.Abs(dr) < 0.10f) break;
                        float next = !float.IsNaN(prevDr) && Mathf.Abs(dr - prevDr) > 0.02f
                            ? rpm - dr * (rpm - prevRpm) / (dr - prevDr)
                            : rpm * Mathf.Sqrt(Mathf.Max(0.5f, s.horizDistance) / Mathf.Max(0.5f, s.horizDistance + dr));
                        prevRpm = rpm; prevDr = dr;
                        rpm = Mathf.Clamp(next, Mathf.Max(_job.rpmMin, rpm * 0.8f), Mathf.Min(_job.rpmMax, rpm * 1.25f));
                    }
                    yield return HopperVolley(spot, bestRpm, hood0, false, r => s = r);
                    bool ok = s.loaded > 0 && s.scored >= _job.hopperAcceptFraction * s.loaded;
                    _log.AppendLine($"  VERIFY {bestRpm:F0} rpm hood {hood0:F1}: {HopperLine(s)}{(ok ? "" : " REJECTED")}");
                    _fit.points.Add(new FitPoint
                    {
                        horizDistance = s.horizDistance, interpDistance = s.interpDistance > 0.1f ? s.interpDistance : mapD, rpm = bestRpm, hood = hood0,
                        scored = s.scored, fired = s.loaded, avgDr = s.avgDr, avgDLat = s.avgDLat, tof = s.avgTof, ok = ok
                    });
                    _log.AppendLine($"HOPPER BEST d={d:F2}m: {bestRpm:F0} rpm, hood {hood0:F1}, {s.scored}/{s.loaded} scored{(ok ? "" : " (rejected)")}");
                    SaveProgress();
                }
                if (mode != "hoppermap") _log.AppendLine($"HOPPER {mode.ToUpperInvariant()} TOTAL: {totalScored}/{totalLoaded} scored");
                _log.AppendLine("HOPPER RUN DONE");
            }

            // ---------------- exit speed vs rpm ----------------
            private IEnumerator SpeedTest()
            {
                NeutralTrims();
                var wheel = FirstShooterRoller();
                if (wheel == null) { _fit.error = "no shooter wheel"; yield break; }
                if (!TryPickSpot(_job.speedTestDistance, out Vector3 spot, out _)) { _fit.error = "no spot"; yield break; }
                var snap = SnapshotRoller(wheel);
                var hoodCols = _hood.GetComponentsInChildren<Collider>(true).Where(c => !c.isTrigger).ToArray();
                var hoodMats = hoodCols.Select(c => c.sharedMaterial).ToArray();
                _log.AppendLine("Hood colliders: " + string.Join(", ", hoodCols.Select(c => $"{c.GetType().Name.Replace("Collider", "")} {c.name} ({(c.sharedMaterial != null ? $"{c.sharedMaterial.name} {c.sharedMaterial.dynamicFriction:0.##}/{c.sharedMaterial.frictionCombine}" : "default 0.6")})")));
                _log.AppendLine($"Speed test {ActiveRobot}: hood {_job.speedTestHood:F0}, {_job.speedTestDistance:F1} m, wheel {wheel.name} " +
                                string.Join(" ", snap.Select(kv => $"{kv.Key}={kv.Value}")));
                foreach (string variant in _job.speedTestVariants ?? new[] { "base" })
                {
                    RestoreRoller(wheel, snap);
                    for (int i = 0; i < hoodCols.Length; i++) hoodCols[i].sharedMaterial = hoodMats[i];
                    float hoodForVariant = _job.speedTestHood;
                    var switchedOff = new List<Collider>();
                    foreach (string part in variant.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = part.Substring(0, eq).Trim(), val = part.Substring(eq + 1).Trim();
                        if (key == "hood") { hoodForVariant = float.Parse(val, System.Globalization.CultureInfo.InvariantCulture); continue; }
                        if (key == "off")
                        {
                            // switch off colliders whose robot-relative path is this, or sits under it
                            foreach (var c in _robot.GetComponentsInChildren<Collider>(true))
                            {
                                string rp = RelPath(_robot.transform, c.transform);
                                if (c.enabled && (rp == val || rp.StartsWith(val + "/"))) { c.enabled = false; switchedOff.Add(c); }
                            }
                            if (switchedOff.Count == 0) _log.AppendLine($"  (no collider at {val})");
                            continue;
                        }
                        if (key == "hoodFriction")
                        {
                            float fr = float.Parse(val, System.Globalization.CultureInfo.InvariantCulture);
                            var m = new PhysicMaterial("Speed test hood") { dynamicFriction = fr, staticFriction = fr, bounciness = 0f,
                                frictionCombine = PhysicMaterialCombine.Minimum, bounceCombine = PhysicMaterialCombine.Minimum };
                            foreach (var c in hoodCols) c.sharedMaterial = m;
                        }
                        else if (!SetRollerField(wheel, key, val)) _log.AppendLine($"  (can't set {part})");
                    }
                    var line = new StringBuilder($"  {variant,-40}");
                    foreach (float rpm in _job.speedTestRpms)
                    {
                        ShotStats s = null;
                        yield return Volley(spot, rpm, hoodForVariant, Mathf.Max(1, _job.speedTestBalls), _job.ballInterval, r => s = r);
                        line.Append($" | {rpm,5:F0}: v0 {s.avgSpeed:F2} pitch {s.avgPitch:F1} wheel {s.rpmAtLaunchAvg:F0} ({s.launched}/{s.fired}, scored {s.scored}, dr {F(s.medianDr)}){LaneNote()}");
                    }
                    foreach (var c in switchedOff) c.enabled = true;
                    _log.AppendLine(line.ToString());
                    SaveProgress();
                }
                RestoreRoller(wheel, snap);
                for (int i = 0; i < hoodCols.Length; i++) hoodCols[i].sharedMaterial = hoodMats[i];
                RestoreMaps();
                _log.AppendLine("SPEED TEST DONE");
            }

            // ---------------- hood hold test ----------------
            /// <summary>Steps the hood through hoodTestAngles while shooting (flywheel at hoodTestRpm, no balls) and logs
            /// how long it takes to get within 1.5 deg and the settled error, for each hoodPid variant.</summary>
            private IEnumerator HoodTest()
            {
                NeutralTrims();
                var pidField = _rt.GetField("hoodPid", BindingFlags.Instance | BindingFlags.NonPublic);
                var pid = pidField?.GetValue(_robot) as PidConstants;
                if (pid == null) { _fit.error = "no hoodPid"; yield break; }
                var orig = (pid.kP, pid.kI, pid.kD, pid.Max, pid.Isaturation);
                if (!TryPickSpot(3.0f, out Vector3 spot, out _)) spot = new Vector3(_hubPos.x + 3f, 0f, _hubPos.z);
                _log.AppendLine($"Hood test {ActiveRobot}: hoodPid kP {pid.kP} kI {pid.kI} kD {pid.kD} Max {pid.Max} Isat {pid.Isaturation}, flywheel {_job.hoodTestRpm:F0} rpm");
                foreach (string variant in _job.hoodTestVariants ?? new[] { "base" })
                {
                    (pid.kP, pid.kI, pid.kD, pid.Max, pid.Isaturation) = orig;
                    foreach (string part in variant.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = part.Substring(0, eq).Trim();
                        float v = float.Parse(part.Substring(eq + 1).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                        var f = typeof(PidConstants).GetField(k);
                        if (f != null) f.SetValue(pid, v);
                    }
                    _hood.SetPid(pid);
                    var line = new StringBuilder($"  {variant,-34}");
                    foreach (float target in _job.hoodTestAngles)
                    {
                        SetOverride(_job.hoodTestRpm, target);
                        var pos = new Vector3(spot.x, _spawnY, spot.z);
                        Teleport(pos, SpotYaw(spot));
                        SetKeys(true, false);
                        float t0 = Time.time, reach = float.NaN;
                        var errs = new List<float>();
                        while (Time.time < t0 + 3.5f)
                        {
                            KeepMatchEnabled(); PumpKeys();
                            yield return new WaitForFixedUpdate();
                            float tgt = _hoodTargetField != null ? (float)_hoodTargetField.GetValue(_robot) : target;
                            float err = Mathf.DeltaAngle(tgt, HoodNow());
                            if (float.IsNaN(reach) && Mathf.Abs(err) < 1.5f) reach = Time.time - t0;
                            if (Time.time > t0 + 2.5f) errs.Add(err);
                        }
                        SetKeys(false, false);
                        line.Append($" | {target,4:+0;-0;0}: {errs.Average():+0.00;-0.00} (max {errs.Max(Mathf.Abs):F2}) in {(float.IsNaN(reach) ? "never" : reach.ToString("F2") + "s")}");
                        yield return Hold(0.6f);   // hood back to stow between steps, like between shots
                    }
                    _log.AppendLine(line.ToString());
                    SaveProgress();
                }
                (pid.kP, pid.kI, pid.kD, pid.Max, pid.Isaturation) = orig;
                _hood.SetPid(pid);
                RestoreMaps();
                _log.AppendLine("HOOD TEST DONE");
            }

            // ---------------- pass lookup table ----------------
            private List<(string name, Vector3 pos)> PassNodes()
            {
                int layer = LayerMask.NameToLayer("AutoAngleNodes");
                string other = _fit.alliance == "Red" ? "blue" : "red";
                return FindObjectsByType<GameObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                    .Where(g => g.layer == layer && g.name.ToLowerInvariant().Contains("pass") && !g.name.ToLowerInvariant().Contains(other))
                    .Select(g => (g.name, g.transform.position)).OrderBy(n => n.position.z).ToList();
            }

            /// <summary>A turret spot in the neutral zone d m (flat) from a pass node that is the closest one to it,
            /// with the flight line clear of the hub and towers.</summary>
            private bool TryPickPassSpot(float d, List<(string name, Vector3 pos)> nodes, out Vector3 spot, out (string name, Vector3 pos) node, out float angleUsed)
            {
                float side = Mathf.Sign(_hubPos.x);
                if (side == 0f) side = 1f;
                Bounds field = FieldBounds();
                var hub = new Bounds(new Vector3(_hubPos.x, 1f, _hubPos.z), new Vector3(1.3f, 4f, 1.3f));
                spot = default; node = default; angleUsed = 0f;
                for (float a = 0f; a <= _job.passMaxLineAngleDeg + 0.01f; a += 5f)
                    foreach (var n in nodes)
                        foreach (float sgn in a == 0f ? new[] { 1f } : new[] { 1f, -1f })
                        {
                            float rad = a * sgn * Mathf.Deg2Rad;
                            Vector3 dir = new Vector3(-side * Mathf.Cos(rad), 0f, Mathf.Sin(rad));
                            Vector3 p = new Vector3(n.pos.x, _spawnY, n.pos.z) + dir * d;
                            if (p.x < field.min.x + 0.6f || p.x > field.max.x - 0.6f || p.z < field.min.z + 0.6f || p.z > field.max.z - 0.6f) continue;
                            if (Mathf.Abs(p.x) > _job.passNeutralMaxX) continue;   // stay in the neutral zone (off the bumps)
                            float dn = new Vector2(p.x - n.pos.x, p.z - n.pos.z).magnitude;
                            if (nodes.Any(o => o.name != n.name && new Vector2(p.x - o.pos.x, p.z - o.pos.z).magnitude < dn - 0.05f)) continue;
                            if (SegmentHitsXZ(hub, p, n.pos, 0.2f)) continue;
                            if (_job.avoidTower && _towerBounds.Any(b => DistXZ(b, p) < _job.towerClearance || SegmentHitsXZ(b, p, n.pos, _job.shotPathClearance))) continue;
                            _tgtPos = n.pos;   // FootprintFits heads the robot at the target
                            if (!FootprintFits(p, field)) continue;   // the whole robot (intake too, once deployed) on the field
                            spot = p; node = n; angleUsed = a * sgn;
                            return true;
                        }
                return false;
            }

            /// <summary>One pass volley: a full hopper fed by the robot (passUseHopper) or balls dropped at the shooter wheel.</summary>
            private IEnumerator PassVolley(Vector3 spot, float rpm, float hood, int balls, bool usePrefabMap, Action<ShotStats> done)
            {
                if (_job.passUseHopper) return HopperVolley(spot, rpm, hood, usePrefabMap, done);
                return Volley(spot, rpm, hood, balls, _job.ballInterval, _job.feedFromHopper, usePrefabMap, done);
            }

            private string HopperExtra(ShotStats s) => _job.passUseHopper ? $" | loaded {s.loaded}, left inside {s.leftInside}, {s.bps:F1} balls/s" : "";

            /// <summary>
            /// Maps (or, with verifyOnly, re-tests) the pass lookup table: from neutral-zone spots at each distance it fires
            /// volleys at the closest pass node and finds the rpm whose balls first come down to the floor on the node, at the
            /// scheduled hood angle (neighbours +/-4 deg if that fails). Range scales with v^2, so each step rescales rpm by
            /// sqrt(target / landed).
            /// </summary>
            private IEnumerator PassMap(bool verifyOnly)
            {
                var t = _rt;
                var pf = t.GetField("passFlywheelInterpolation", Np)?.GetValue(_robot) as RebuiltInterpolation;
                var ph = t.GetField("passHoodInterpolation", Np)?.GetValue(_robot) as RebuiltInterpolation;
                if (pf == null || ph == null) { _fit.error = $"{ActiveRobot} has no pass interpolations (recompile)"; yield break; }
                if (pf.interpolationMap == null) pf.interpolationMap = new DistanceValue[0];
                if (ph.interpolationMap == null) ph.interpolationMap = new DistanceValue[0];
                var nodes = PassNodes();
                if (nodes.Count == 0) { _fit.error = "no pass nodes (AutoAngleNodes with 'pass' in the name) found"; yield break; }
                float floorY = 0f;
                int carpetMask = LayerMask.GetMask("Carpet", "Field");
                var hits = Physics.RaycastAll(nodes[0].pos + Vector3.up * 3f, Vector3.down, 10f, carpetMask == 0 ? ~0 : carpetMask, QueryTriggerInteraction.Ignore);
                if (hits.Length > 0) floorY = hits.Max(h => h.point.y);
                _log.AppendLine($"Pass {(verifyOnly ? "verify (prefab pass tables)" : "map")}: nodes {string.Join(", ", nodes.Select(n => $"{n.name} {Fmt(n.pos)}"))}, floor y {floorY:F3}; " +
                                $"a ball counts as landed where it first comes down through y {floorY + 0.10f:F3}");
                // route SetOverride / RestoreMaps to the pass tables for the duration
                var hubFw = _fwInterp; var hubHood = _hoodInterp; var hubFwMap = _origFwMap; var hubHoodMap = _origHoodMap;
                _fwInterp = pf; _hoodInterp = ph;
                _origFwMap = pf.interpolationMap ?? new DistanceValue[0];
                _origHoodMap = ph.interpolationMap ?? new DistanceValue[0];
                float oldPost = _job.postLastBallWait;
                _job.postLastBallWait = Mathf.Max(oldPost, _job.passPostWait);
                _crossY = floorY + 0.10f;
                if (_job.passUseHopper)
                {
                    // full-hopper volleys, intake deployed like in a match (it widens the footprint the spots are checked with)
                    if (TryPickPassSpot(_job.passDistances[0], nodes, out Vector3 park, out var pn, out _))
                    {
                        _tgtPos = pn.pos;
                        Teleport(new Vector3(park.x, _spawnY, park.z), SpotYaw(park));
                    }
                    yield return DeployIntakeForHopper();
                }
                float lastRpm = _job.passRpmStart;
                for (int di = 0; di < _job.passDistances.Length; di++)
                {
                    float d = _job.passDistances[di];
                    if (!TryPickPassSpot(d, nodes, out Vector3 spot, out var node, out float ang))
                    {
                        _log.AppendLine($"PASS d={d:F1}m: skipped, no neutral-zone spot that far from a pass node with a clear line");
                        continue;
                    }
                    _tgtPos = node.pos;
                    ShotStats s = null;
                    if (verifyOnly)
                    {
                        StatusSummary = $"pass verify d={d:F1}m";
                        yield return PassVolley(spot, 0f, 0f, _job.passVerifyBalls, true, r => s = r);
                        int inTol = _lastTracked.Count(b => b.crossed && Mathf.Abs(b.dr) < _job.passTolerance && Mathf.Abs(b.dLat) < _job.passLatTolerance);
                        _log.AppendLine($"PASS VERIFY d={d:F1}m to {node.name} from ({spot.x:F2},{spot.z:F2}) {ang:+0;-0;0}deg: table {pf.Output:F0} rpm hood {ph.Output:F1} at map distance {s.interpDistance:F2} | " +
                                        $"landed {s.crossed}/{s.fired}, {inTol} within {_job.passTolerance:F1} m, range error avg {F(s.avgDr)} (std {F(s.drStd)}), sideways {F(s.avgDLat)}, flight {F(s.avgTof)} s{HopperExtra(s)}");
                        SaveProgress();
                        continue;
                    }
                    float hood0 = di < _job.passHoodSchedule.Length ? _job.passHoodSchedule[di] : _job.passHoodSchedule[^1];
                    var hoods = new[] { hood0, hood0 - 4f, hood0 + 4f }.Select(h => Mathf.Clamp(h, 0f, _job.passHoodMax)).Distinct().ToArray();
                    _log.AppendLine($"PASS d={d:F1}m: to {node.name} from ({spot.x:F2},{spot.z:F2}), {ang:+0;-0;0} deg off straight{FootprintNote(spot)}");
                    FitPoint best = null;
                    foreach (float hood in hoods)
                    {
                        string tag = $"[pass d={d:F1}m hood={hood:F0}]";
                        float rpm = lastRpm;
                        float bestErr = float.PositiveInfinity, bestRpm = rpm;
                        for (int it = 0; it < _job.passIterations; it++)
                        {
                            StatusSummary = $"{tag} {rpm:F0} rpm";
                            yield return PassVolley(spot, rpm, hood, _job.passSweepBalls, false, r => s = r);
                            _log.AppendLine($"  {tag} rpm {rpm,5:F0}: launched {s.launched}/{s.fired} landed {s.crossed} range error {F(s.medianDr)} std {F(s.drStd)} sideways {F(s.avgDLat)} | v0 {s.avgSpeed:F2}+/-{s.speedStd:F2} m/s pitch {s.avgPitch:F1} deg{HopperExtra(s)}");
                            SaveProgress();
                            if (s.launched == 0 || s.crossed == 0) { rpm = Mathf.Min(_job.rpmMax, rpm * 1.25f); continue; }
                            if (Mathf.Abs(s.medianDr) < bestErr) { bestErr = Mathf.Abs(s.medianDr); bestRpm = rpm; }
                            if (Mathf.Abs(s.medianDr) < _job.passTolerance * 0.4f) break;
                            float landed = Mathf.Max(0.5f, s.horizDistance + s.medianDr);
                            float next = rpm * Mathf.Clamp(Mathf.Sqrt(s.horizDistance / landed), 0.75f, 1.35f);
                            if (Mathf.Abs(next - rpm) < 10f) break;
                            rpm = Mathf.Clamp(next, _job.rpmMin, _job.rpmMax);
                        }
                        if (float.IsPositiveInfinity(bestErr)) { _log.AppendLine($"  {tag} nothing landed, skipped"); continue; }
                        StatusSummary = $"{tag} verifying {bestRpm:F0} rpm";
                        yield return PassVolley(spot, bestRpm, hood, _job.passVerifyBalls, false, r => s = r);
                        int inTol = _lastTracked.Count(b => b.crossed && Mathf.Abs(b.dr) < _job.passTolerance && Mathf.Abs(b.dLat) < _job.passLatTolerance);
                        var fp = new FitPoint
                        {
                            horizDistance = s.horizDistance, interpDistance = s.interpDistance, rpm = bestRpm, hood = hood,
                            scored = inTol, fired = s.fired, avgDr = s.avgDr, avgDLat = s.avgDLat, tof = s.avgTof,
                            ok = s.crossed > 0 && !float.IsNaN(s.avgDr) && Mathf.Abs(s.avgDr) < _job.passTolerance && Mathf.Abs(s.avgDLat) < _job.passLatTolerance && inTol >= Mathf.CeilToInt(s.fired * 0.5f)
                        };
                        _log.AppendLine($"  {tag} VERIFY {bestRpm:F0} rpm: landed {s.crossed}/{s.fired}, {inTol} within {_job.passTolerance:F1} m, range error avg {F(s.avgDr)} std {F(s.drStd)}, sideways {F(s.avgDLat)}, " +
                                        $"flight {F(s.avgTof)} s, v0 {s.avgSpeed:F2} pitch {s.avgPitch:F1} (map distance {s.interpDistance:F2}){HopperExtra(s)}{(fp.ok ? "" : " REJECTED")}");
                        SaveProgress();
                        if (fp.ok) { best = fp; lastRpm = bestRpm; break; }
                    }
                    if (best != null)
                    {
                        _fit.points.Add(best);
                        _log.AppendLine($"PASS BEST d={d:F1}m: {best.rpm:F0} rpm, hood {best.hood:F0}, {best.scored}/{best.fired} within tolerance, map distance {best.interpDistance:F2}, flight {F(best.tof)} s");
                    }
                    else _log.AppendLine($"PASS BEST d={d:F1}m: none found");
                    SaveProgress();
                }
                RestoreMaps();   // the pass tables back to what the prefab had
                _fwInterp = hubFw; _hoodInterp = hubHood; _origFwMap = hubFwMap; _origHoodMap = hubHoodMap;
                _tgtPos = _hubPos; _crossY = _hubPos.y;
                _job.postLastBallWait = oldPost;
                _log.AppendLine(verifyOnly ? "PASS VERIFY DONE" : $"PASS MAP DONE: {_fit.points.Count} point(s) in {PassFitPath}");
            }

            // ---------------- auto -> teleop disable window ----------------
            /// <summary>
            /// Reproduces the 3 s disable between auto and teleop (RebuiltTimerManager) and tracks how far the climber
            /// carriage, intake and hood move from where they were holding, for the intake stowed and deployed and the
            /// climber retracted and extended.
            /// </summary>
            private IEnumerator DisableTest()
            {
                var t = typeof(global::Obsidian);
                var climber = t.GetField("climberJoint", Np)?.GetValue(_robot) as GenericJoint;
                var intake = t.GetField("intakeJoint", Np)?.GetValue(_robot) as GenericJoint;
                var hood = t.GetField("hoodJoint", Np)?.GetValue(_robot) as GenericJoint;
                var deployedField = t.GetField("_intakeDeployed", Np);
                var climbField = t.GetField("_deployClimb", Np);
                var tm = BaseGameManager.Instance != null ? BaseGameManager.Instance.GetComponent<BaseTimerManager>() : null;
                var rsProp = typeof(BaseTimerManager).GetProperty("CurrentRobotState");
                if (climber == null || intake == null || tm == null || rsProp == null) { _fit.error = "climber/intake joint or timer manager not found"; yield break; }
                if (!TryPickSpot(3.0f, out Vector3 spot, out _)) spot = new Vector3(6.6f, 0f, 0f);
                Transform R = _robot.transform;
                Vector3 Local(Component c) => R.InverseTransformPoint(c.transform.position);
                float HoodAng() => hood != null ? Quaternion.Angle(Quaternion.identity, Quaternion.Inverse(R.rotation) * hood.transform.rotation) : 0f;
                _log.AppendLine($"Disable test: {_job.disableSeconds:F1} s disabled after holding enabled, like the end of auto");
                var gjT = typeof(GenericJoint);
                foreach (string variant in _job.disableTestVariants ?? new[] { "base" })
                {
                    var undo = new List<Action>();
                    foreach (string part in variant.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0 || !part.Trim().StartsWith("joint:")) continue;
                        string spec = part.Substring(0, eq).Trim().Substring(6), v = part.Substring(eq + 1).Trim();
                        int dot = spec.LastIndexOf('.');
                        string goName = spec.Substring(0, dot), field = spec.Substring(dot + 1);
                        var f = gjT.GetField(field, Np);
                        foreach (var gj in _robot.GetComponentsInChildren<GenericJoint>(true).Where(j => j.name == goName))
                        {
                            object old = f?.GetValue(gj), nv = f != null ? ParseFieldValue(f.FieldType, v) : null;
                            if (nv == null) { _log.AppendLine($"  (variant: can't set {field} on {goName})"); continue; }
                            f.SetValue(gj, nv);
                            undo.Add(() => f.SetValue(gj, old));
                        }
                    }
                    _log.AppendLine($"== {variant}");
                    foreach (bool intakeOut in new[] { false, true })
                    foreach (bool climbUp in new[] { false, true })
                    {
                        CleanupBalls();
                        SetKeys(false, false);
                        KeepMatchEnabled();
                        deployedField?.SetValue(_robot, intakeOut);
                        climbField?.SetValue(_robot, climbUp);
                        Teleport(new Vector3(spot.x, _spawnY, spot.z), 0f);
                        float settleEnd = Time.time + 3f;
                        while (Time.time < settleEnd) { KeepMatchEnabled(); deployedField?.SetValue(_robot, intakeOut); climbField?.SetValue(_robot, climbUp); yield return new WaitForFixedUpdate(); }
                        Vector3 c0 = Local(climber), i0 = Local(intake);
                        float h0 = HoodAng();
                        // disabled, like RebuiltTimerManager.HandleTeleopTransition
                        tm.PauseTimer();
                        rsProp.SetValue(tm, RobotState.Disabled);
                        float dEnd = Time.time + _job.disableSeconds, cMax = 0f, iMax = 0f, hMax = 0f, cLow = 0f;
                        var trace = new List<string>(); float nextT = Time.time;
                        while (Time.time < dEnd)
                        {
                            rsProp.SetValue(tm, RobotState.Disabled);
                            yield return new WaitForFixedUpdate();
                            Vector3 dc = Local(climber) - c0, di = Local(intake) - i0;
                            cMax = Mathf.Max(cMax, dc.magnitude); iMax = Mathf.Max(iMax, di.magnitude); hMax = Mathf.Max(hMax, Mathf.Abs(HoodAng() - h0));
                            cLow = Mathf.Min(cLow, dc.y);
                            if (Time.time >= nextT) { trace.Add($"{dc.y * 1000f:+0;-0;0}"); nextT = Time.time + 0.5f; }
                        }
                        Vector3 cEnd = Local(climber) - c0, iEnd = Local(intake) - i0;
                        // teleop: enabled again
                        float eEnd = Time.time + 2f;
                        while (Time.time < eEnd) { KeepMatchEnabled(); deployedField?.SetValue(_robot, intakeOut); climbField?.SetValue(_robot, climbUp); yield return new WaitForFixedUpdate(); }
                        Vector3 cBack = Local(climber) - c0, iBack = Local(intake) - i0;
                        _log.AppendLine($"  intake {(intakeOut ? "deployed" : "stowed  ")} climber {(climbUp ? "extended " : "retracted")}: while disabled climber moved up to {cMax * 1000f:F1} mm " +
                                        $"(lowest {cLow * 1000f:+0;-0;0} mm, y every 0.5 s: {string.Join(" ", trace)}), intake {iMax * 1000f:F1} mm, hood {hMax:F2} deg | " +
                                        $"at re-enable climber {cEnd.y * 1000f:+0;-0;0} mm, intake {iEnd.magnitude * 1000f:F1} mm | 2 s after: climber {cBack.y * 1000f:+0;-0;0} mm, intake {iBack.magnitude * 1000f:F1} mm");
                        SaveProgress();
                    }
                    for (int k = undo.Count - 1; k >= 0; k--) undo[k]();
                }
                KeepMatchEnabled();
            }

            // ---------------- climb scoring ----------------
            /// <summary>
            /// "climbtest": logs the alliance tower's TowerClimbScoring boxes and the field colliders near them, hangs the
            /// robot on the low rung (drives in on the ground with the climber extended so the hook is over the rung, then
            /// retracts) and reports every 0.25 s what TowerClimbScoring checks: a Robot-layer collider of this robot
            /// inside validClimbCheck, DriveController.IsTouchingGround (and what each wheel touches), and the level scored.
            /// </summary>
            private IEnumerator ClimbTest()
            {
                var climbField = _rt.GetField("_deployClimb", Np);
                var climber = _rt.GetField("climberJoint", Np)?.GetValue(_robot) as GenericJoint;
                var drive = _robot.GetComponent<RobotFramework.Controllers.Drivetrain.DriveController>();
                var scorer = FindObjectsByType<TowerClimbScoring>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .FirstOrDefault(s => s.Alliance == _robot.Alliance);
                if (scorer == null || climbField == null || climber == null || drive == null)
                {
                    _fit.error = $"climb test needs TowerClimbScoring ({scorer != null}), _deployClimb ({climbField != null}), " +
                                 $"climberJoint ({climber != null}) and DriveController ({drive != null})";
                    yield break;
                }
                var tcsT = typeof(TowerClimbScoring);
                BoxCollider ZoneBox(string f) => tcsT.GetField(f, Np)?.GetValue(scorer) as BoxCollider;
                var valid = ZoneBox("validClimbCheck");
                var zones = new[] { ("L1", ZoneBox("l1BumperZone")), ("L2", ZoneBox("l2BumperZone")), ("L3", ZoneBox("l3BumperZone")) };
                var climbedF = tcsT.GetField("robotsClimbed", Np);
                var robotsF = tcsT.GetField("robots", Np);
                var patchesF = typeof(RobotFramework.Controllers.Drivetrain.DriveController).GetField("_contactPatches", Np);
                int robotLayer = LayerMask.NameToLayer("Robot");
                Transform R = _robot.transform;
                var rootRb = _robot.GetComponent<Rigidbody>();
                string PathOf(Transform t)
                {
                    var p = new List<string>();
                    for (; t != null && t != R; t = t.parent) p.Add(t.name);
                    p.Reverse();
                    return string.Join("/", p);
                }
                Vector3 Half(BoxCollider b) => Vector3.Scale(b.size, b.transform.lossyScale) * 0.5f;

                _log.AppendLine($"Climb test | {_robot.Alliance} tower scorer '{scorer.name}' at {Fmt(scorer.transform.position)}");
                foreach (var (n, b) in new[] { ("validClimbCheck", valid) }.Concat(zones))
                {
                    if (b == null) { _log.AppendLine($"  {n}: missing"); continue; }
                    _log.AppendLine($"  {n}: centre {Fmt(b.bounds.center)} half-size {Fmt(Half(b))} yaw {b.transform.eulerAngles.y:F1} | AABB {Fmt(b.bounds.min)} .. {Fmt(b.bounds.max)}");
                }
                if (valid == null) { _fit.error = "validClimbCheck missing"; yield break; }
                var robotCols = _robot.GetComponentsInChildren<Collider>(true);
                var onRobotLayer = robotCols.Where(c => c.gameObject.layer == robotLayer).ToArray();
                _log.AppendLine($"Robot colliders on the Robot layer: {onRobotLayer.Length} of {robotCols.Length} " +
                                $"({string.Join(", ", onRobotLayer.Select(c => PathOf(c.transform) + (c.isTrigger ? " [trigger]" : "")))})");
                if (_robot.BumperCollider != null)
                    _log.AppendLine($"BumperCollider AABB {Fmt(_robot.BumperCollider.bounds.min)} .. {Fmt(_robot.BumperCollider.bounds.max)}");
                _log.AppendLine($"Root centre of mass (local) {Fmt(rootRb.centerOfMass)}, mass {rootRb.mass:F1} kg; all bodies {robotCols.Select(c => c.attachedRigidbody).Where(r => r != null).Distinct().Sum(r => r.mass):F1} kg");

                // field colliders around the scoring box
                Vector3 vc = valid.bounds.center;
                int gp1 = LayerMask.NameToLayer("GamePiece1"), gp2 = LayerMask.NameToLayer("GamePiece2"), gpa = LayerMask.NameToLayer("GamePieceAlt");
                var near = FindObjectsByType<Collider>(FindObjectsSortMode.None)
                    .Where(c => c != null && c.enabled && !c.isTrigger && !c.transform.IsChildOf(R)
                                && c.gameObject.layer != gp1 && c.gameObject.layer != gp2 && c.gameObject.layer != gpa
                                && c.bounds.size.x < 4f && c.bounds.size.z < 4f && c.bounds.max.y > 0.05f
                                && DistXZ(c.bounds, vc) < 2.0f)
                    .OrderBy(c => c.bounds.center.y).ToList();
                string FieldName(Collider c)
                {
                    var t = c.transform; string s = t.name;
                    for (int k = 0; k < 3 && t.parent != null; k++) { t = t.parent; s = t.name + "/" + s; }
                    return s;
                }
                _log.AppendLine($"Field colliders within 2 m of validClimbCheck: {near.Count}");
                foreach (var c in near.Take(80))
                    _log.AppendLine($"  {FieldName(c)} [{LayerMask.LayerToName(c.gameObject.layer)} {c.GetType().Name}] centre {Fmt(c.bounds.center)} size {Fmt(c.bounds.size)}");
                var rungs = near.Where(c =>
                {
                    var s = c.bounds.size;
                    return Mathf.Max(s.x, s.z) > 0.3f && Mathf.Min(s.x, s.z) < 0.12f && s.y < 0.12f && c.bounds.center.y > 0.45f && c.bounds.center.y < 0.95f;
                }).OrderBy(c => DistXZ(c.bounds, vc)).ToList();
                _log.AppendLine($"Low rung candidates: {string.Join(" | ", rungs.Select(c => $"{FieldName(c)} centre {Fmt(c.bounds.center)} size {Fmt(c.bounds.size)}"))}");
                SaveProgress();
                if (rungs.Count == 0) { _fit.error = "no low rung found near validClimbCheck"; yield break; }
                var rung = rungs[0];
                Bounds rb0 = rung.bounds;
                Vector3 axis = rb0.size.x >= rb0.size.z ? Vector3.right : Vector3.forward;
                float rungLen = Vector3.Dot(rb0.size, axis);

                // extend the climber away from the tower and keep that pose for the teleports
                CleanupBalls();
                SetKeys(false, false);
                if (!TryPickSpot(3.0f, out Vector3 freeSpot, out _)) freeSpot = new Vector3(6.6f, 0f, 0f);
                var hookCols = climber.GetComponentsInChildren<Collider>(true)
                    .Where(c => c.transform.parent != null && c.transform.parent.name.Contains("Part 13")).ToArray();
                if (hookCols.Length == 0) hookCols = climber.GetComponentsInChildren<Collider>(true);
                var restCom = rootRb.centerOfMass;

                foreach (string variant in _job.climbVariants ?? new[] { "base" })
                {
                    var undo = new List<Action>();
                    foreach (string raw in variant.Split(';'))
                    {
                        string part = raw.Trim();
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = part.Substring(0, eq).Trim(), v = part.Substring(eq + 1).Trim();
                        if (key == "com")
                        {
                            var f = v.Split('|').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                            Vector3 old = rootRb.centerOfMass;
                            rootRb.centerOfMass = new Vector3(f[0], f[1], f[2]);
                            undo.Add(() => rootRb.centerOfMass = old);
                        }
                        else if (key == "layer")
                        {
                            foreach (var c in robotCols.Where(x => PathOf(x.transform).IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                var go = c.gameObject; int old = go.layer;
                                go.layer = robotLayer;
                                undo.Add(() => go.layer = old);
                            }
                        }
                    }
                    _log.AppendLine($"== {variant} (root centre of mass {Fmt(rootRb.centerOfMass)})");

                    KeepMatchEnabled();
                    climbField.SetValue(_robot, false);
                    Teleport(new Vector3(freeSpot.x, _spawnY, freeSpot.z), 0f);
                    for (float end = Time.time + 1.5f; Time.time < end;) { KeepMatchEnabled(); climbField.SetValue(_robot, false); yield return new WaitForFixedUpdate(); }
                    for (float end = Time.time + 2.5f; Time.time < end;) { KeepMatchEnabled(); climbField.SetValue(_robot, true); yield return new WaitForFixedUpdate(); }
                    for (int i = 0; i < _rbs.Length; i++)
                    {
                        if (_rbs[i] == null) continue;
                        _relPos[i] = R.InverseTransformPoint(_rbs[i].transform.position);
                        _relRot[i] = Quaternion.Inverse(R.rotation) * _rbs[i].transform.rotation;
                    }
                    var hookPts = hookCols.Select(c => R.InverseTransformPoint(c.bounds.center)).ToArray();
                    float hx = hookPts.Average(p => p.x), hz = hookPts.Average(p => p.z);
                    float hTop = hookPts.Max(p => p.y), hHalf = (hookPts.Max(p => p.x) - hookPts.Min(p => p.x)) * 0.5f;
                    float arcCentreY = hTop - hHalf;
                    _log.AppendLine($"  extended hook: arc centre robot-local ({hx:F3}, {arcCentreY:F3}, {hz:F3}), top box {hTop:F3}, half-width {hHalf:F3}; " +
                                    $"on the ground that is {arcCentreY + _spawnY:F3} m world vs rung centre {rb0.center.y:F3} (top {rb0.max.y:F3})");

                    // try positions along the rung, both ways round; keep the first with no robot/field overlap
                    float bestPen = float.MaxValue, bestYaw = 0f, bestS = 0f; string bestWhat = "";
                    var clean = new List<string>();
                    float axisYaw = Mathf.Atan2(axis.x, axis.z) * Mathf.Rad2Deg;
                    var solid = robotCols.Where(c => c.enabled && !c.isTrigger && !(c is WheelCollider) && c.gameObject.activeInHierarchy).ToArray();
                    foreach (float yaw in new[] { axisYaw, axisYaw + 180f })
                    {
                        for (float s = -rungLen * 0.5f + 0.05f; s <= rungLen * 0.5f - 0.05f + 1e-4f; s += 0.05f)
                        {
                            Quaternion q = Quaternion.Euler(0f, yaw, 0f);
                            Vector3 hookW = rb0.center + axis * s;
                            Vector3 root = hookW - q * new Vector3(hx, 0f, hz);
                            Teleport(new Vector3(root.x, _spawnY, root.z), yaw);
                            float worst = 0f; string what = "";
                            foreach (var a in solid)
                            {
                                Bounds ab = a.bounds;
                                foreach (var b in near)
                                {
                                    if (!ab.Intersects(b.bounds)) continue;
                                    if (a is MeshCollider ma && !ma.convex && b is MeshCollider mb && !mb.convex) continue;
                                    if (Physics.ComputePenetration(a, a.transform.position, a.transform.rotation, b, b.transform.position, b.transform.rotation, out _, out float d) && d > worst)
                                    { worst = d; what = $"{PathOf(a.transform)} vs {FieldName(b)}"; }
                                }
                            }
                            if (worst < 0.003f) clean.Add($"yaw {yaw:F0} s {s:+0.00;-0.00}");
                            float score = worst < 0.003f ? Mathf.Abs(s) : 10f + worst;
                            if (score < bestPen) { bestPen = score; bestYaw = yaw; bestS = s; bestWhat = worst < 0.003f ? "clean" : $"{worst * 1000f:F0} mm: {what}"; }
                        }
                    }
                    _log.AppendLine($"  clean spots: {(clean.Count > 0 ? string.Join(", ", clean) : "none")}; using yaw {bestYaw:F0} s {bestS:+0.00;-0.00} ({bestWhat})");
                    {
                        Quaternion q = Quaternion.Euler(0f, bestYaw, 0f);
                        Vector3 root = rb0.center + axis * bestS - q * new Vector3(hx, 0f, hz);
                        Teleport(new Vector3(root.x, _spawnY, root.z), bestYaw);
                        rootRb.constraints = RigidbodyConstraints.None;
                    }

                    Vector3 p0 = R.position;
                    float t0 = Time.time, nextSample = Time.time;
                    var levels = new Dictionary<string, int>();
                    string Sample(string phase)
                    {
                        Collider[] inBox = Physics.OverlapBox(valid.bounds.center, Half(valid), valid.transform.rotation, ~0, QueryTriggerInteraction.Collide)
                            .Where(c => c.attachedRigidbody != null && c.attachedRigidbody.transform.IsChildOf(R)).ToArray();
                        int seen = inBox.Count(c => c.gameObject.layer == robotLayer);
                        string wheels = "";
                        if (patchesF?.GetValue(drive) is Array arr)
                        {
                            var parts = new List<string>();
                            foreach (var p in arr)
                            {
                                if (p == null) continue;
                                var pt = p.GetType();
                                int count = (int)pt.GetField("Count").GetValue(p);
                                if (count == 0) { parts.Add("-"); continue; }
                                var hits = (Array)pt.GetField("Hits").GetValue(p);
                                var names = new HashSet<string>();
                                for (int j = 0; j < count; j++)
                                {
                                    var h = hits.GetValue(j);
                                    var col = h.GetType().GetField("collider").GetValue(h) as Collider;
                                    names.Add(col == null ? "null" : col.transform.IsChildOf(R) ? "SELF:" + PathOf(col.transform) : col.name);
                                }
                                parts.Add($"{p.GetType().GetField("NormalLoad").GetValue(p):0}N[{string.Join(",", names)}]");
                            }
                            wheels = string.Join(" ", parts);
                        }
                        string level = "not scored";
                        if (climbedF?.GetValue(scorer) is System.Collections.IDictionary dict && dict.Contains(_robot)) level = "SCORED " + dict[_robot];
                        else if (robotsF?.GetValue(scorer) is HashSet<RebuiltRobotBase> set && set.Contains(_robot)) level = "tracked, not scored";
                        levels[level] = levels.TryGetValue(level, out int k) ? k + 1 : 1;
                        string bump = _robot.BumperCollider == null ? "?" : string.Join("", zones.Where(z => z.Item2 != null &&
                            Physics.OverlapBox(z.Item2.bounds.center, Half(z.Item2), z.Item2.transform.rotation, 1 << robotLayer, QueryTriggerInteraction.Collide).Contains(_robot.BumperCollider)).Select(z => z.Item1));
                        float hookY = R.TransformPoint(new Vector3(hx, arcCentreY, hz)).y;
                        return $"  {phase} t {Time.time - t0:F2}: lift {(R.position.y - p0.y) * 1000f:+0;-0;0} mm, tilt {Vector3.Angle(R.up, Vector3.up):F1} deg, " +
                               $"climber {climber.transform.localPosition.y * 1000f:F0} mm, hook arc {hookY:F3} m | in validClimbCheck: {inBox.Length} robot colliders, {seen} on Robot layer | " +
                               $"IsTouchingGround {drive.IsTouchingGround} | wheels {wheels} | bumper zone {(bump == "" ? "none" : bump)} | {level}";
                    }
                    for (float end = Time.time + 1.0f; Time.time < end;)
                    {
                        KeepMatchEnabled(); climbField.SetValue(_robot, true);
                        yield return new WaitForFixedUpdate();
                        if (Time.time >= nextSample) { _log.AppendLine(Sample("extended")); nextSample += 0.25f; }
                    }
                    levels.Clear();
                    for (float end = Time.time + Mathf.Max(1f, _job.climbHoldSeconds); Time.time < end;)
                    {
                        KeepMatchEnabled(); climbField.SetValue(_robot, false);
                        yield return new WaitForFixedUpdate();
                        if (Time.time >= nextSample) { _log.AppendLine(Sample("retract")); nextSample += 0.25f; }
                    }
                    _log.AppendLine($"  while retracted: {string.Join(", ", levels.Select(kv => $"{kv.Key} x{kv.Value}"))}");
                    SaveProgress();

                    climbField.SetValue(_robot, false);
                    for (int k = undo.Count - 1; k >= 0; k--) undo[k]();
                }
                rootRb.centerOfMass = restCom;
                KeepMatchEnabled();
            }

            /// <summary>
            /// "jointaudio": moves the intake, climber and turret and reports, per GenericJoint with a movement clip,
            /// whether its AudioSource exists, plays, is virtualized by the voice limit, and at what volume.
            /// </summary>
            private IEnumerator JointAudioTest()
            {
                var t = typeof(global::Obsidian);
                var deployedField = t.GetField("_intakeDeployed", Np);
                var climbField = t.GetField("_deployClimb", Np);
                var gjT = typeof(GenericJoint);
                var srcF = gjT.GetField("_movementAudioSource", Np);
                var useF = gjT.GetField("_useAudio", Np);
                var clipF = gjT.GetField("movementAudioClip", Np);
                var curF = gjT.GetField("CurrentValue", Np);
                var tgtF = gjT.GetField("TargetValue", Np);
                var thrF = gjT.GetField("audioErrorThreshold", Np);
                var joints = _robot.GetComponentsInChildren<GenericJoint>(true);
                if (!TryPickSpot(3.0f, out Vector3 spot, out _)) spot = new Vector3(6.6f, 0f, 0f);
                var cfg = AudioSettings.GetConfiguration();
                _log.AppendLine($"Joint audio test: real voices {cfg.numRealVoices}, virtual voices {cfg.numVirtualVoices}");
                foreach (var gj in joints)
                {
                    var src = srcF?.GetValue(gj) as AudioSource;
                    var clip = clipF?.GetValue(gj) as AudioClip;
                    string s = src == null ? "NO AudioSource" :
                        $"source clip {(src.clip ? src.clip.name : "NULL")}, group {(src.outputAudioMixerGroup ? src.outputAudioMixerGroup.name : "NULL")}, " +
                        $"spatialBlend {src.spatialBlend:0.##}, priority {src.priority}, mute {src.mute}, enabled {src.enabled}, clip load {(src.clip ? src.clip.loadState.ToString() : "-")}";
                    _log.AppendLine($"  {gj.name}: movement clip {(clip ? clip.name : "none")}, _useAudio {useF?.GetValue(gj)}, threshold {thrF?.GetValue(gj)} | {s}");
                }
                var steps = new (string name, bool intake, bool climb, float yaw, bool teleport, float secs)[]
                {
                    ("settle (intake stowed, climber retracted)", false, false, 0f, true, 3f),
                    ("deploy intake", true, false, 0f, false, 2.5f),
                    ("stow intake", false, false, 0f, false, 2.5f),
                    ("extend climber", false, true, 0f, false, 3f),
                    ("retract climber", false, false, 0f, false, 3f),
                    ("turn robot 150 deg (turret re-aims)", false, false, 150f, true, 2.5f),
                    ("turn robot back", false, false, 0f, true, 2.5f),
                };
                CleanupBalls();
                SetKeys(false, false);
                var audible = joints.Where(j => srcF?.GetValue(j) is AudioSource).ToArray();
                foreach (var st in steps)
                {
                    KeepMatchEnabled();
                    if (st.teleport) Teleport(new Vector3(spot.x, _spawnY, spot.z), st.yaw);
                    int n = audible.Length;
                    int[] frames = new int[n], playing = new int[n], virt = new int[n];
                    float[] maxVol = new float[n], maxErr = new float[n], first = new float[n];
                    float[] playSec = new float[n], settledErr = new float[n], tailPlay = new float[n];
                    float[] ths = { 3f, 1f, 0.5f, 0.25f, 0.1f };
                    var above = new float[n, ths.Length];
                    float[] pMin = Enumerable.Repeat(float.MaxValue, n).ToArray(), pMax = new float[n];
                    for (int k = 0; k < n; k++) first[k] = -1f;
                    int samples = 0, scenePlaying = 0, sceneVirtual = 0, robotPlaying = 0, robotVirtual = 0;
                    float t0 = Time.time, end = Time.time + st.secs, nextScan = Time.time;
                    while (Time.time < end)
                    {
                        KeepMatchEnabled();
                        deployedField?.SetValue(_robot, st.intake);
                        climbField?.SetValue(_robot, st.climb);
                        yield return null;
                        for (int k = 0; k < n; k++)
                        {
                            var src = (AudioSource)srcF.GetValue(audible[k]);
                            frames[k]++;
                            float err = Mathf.Abs((float)tgtF.GetValue(audible[k]) - (float)curF.GetValue(audible[k]));
                            maxErr[k] = Mathf.Max(maxErr[k], err);
                            float dt = Time.deltaTime;
                            for (int q = 0; q < ths.Length; q++) if (err > ths[q]) above[k, q] += dt;
                            bool tail = Time.time > end - 0.6f;
                            if (tail) settledErr[k] = Mathf.Max(settledErr[k], err);
                            if (src.isPlaying)
                            {
                                playSec[k] += dt;
                                if (Time.time > end - 0.3f) tailPlay[k] += dt;
                                playing[k]++;
                                if (first[k] < 0f) first[k] = Time.time - t0;
                                maxVol[k] = Mathf.Max(maxVol[k], src.volume);
                                pMin[k] = Mathf.Min(pMin[k], src.pitch); pMax[k] = Mathf.Max(pMax[k], src.pitch);
                                if (src.isVirtual) virt[k]++;
                            }
                        }
                        if (Time.time >= nextScan)
                        {
                            nextScan = Time.time + 0.25f;
                            samples++;
                            foreach (var a in FindObjectsOfType<AudioSource>())
                            {
                                if (!a.isPlaying) continue;
                                bool mine = a.transform.IsChildOf(_robot.transform);
                                scenePlaying++; if (a.isVirtual) sceneVirtual++;
                                if (mine) { robotPlaying++; if (a.isVirtual) robotVirtual++; }
                            }
                        }
                    }
                    _log.AppendLine($"== {st.name} ({st.secs:F1} s): sources playing on average {(float)scenePlaying / Mathf.Max(1, samples):F1} in the scene " +
                                    $"({(float)sceneVirtual / Mathf.Max(1, samples):F1} virtual), {(float)robotPlaying / Mathf.Max(1, samples):F1} on this robot ({(float)robotVirtual / Mathf.Max(1, samples):F1} virtual)");
                    for (int k = 0; k < n; k++)
                    {
                        var ab = string.Join(" ", Enumerable.Range(0, ths.Length).Select(q => $">{ths[q]:0.##}:{above[k, q]:F2}s"));
                        _log.AppendLine($"  {audible[k].name}: max error {maxErr[k]:F1}, settled error (last 0.6 s) up to {settledErr[k]:F2}, time above [{ab}], " +
                                        $"sound {playSec[k]:F2} s ({playing[k]}/{frames[k]} frames, {tailPlay[k]:F2} s in the last 0.3 s)" +
                                        (playing[k] > 0 ? $" from {first[k]:F2} s, virtual {virt[k]}/{playing[k]}, max volume {maxVol[k]:0.###}, pitch {pMin[k]:0.###}-{pMax[k]:0.###}" : ""));
                    }
                    SaveProgress();
                }
                KeepMatchEnabled();
            }

            private IEnumerator RampTest()
            {
                var t = typeof(global::Obsidian);
                var rampT = t.GetField("intakeRampPivot", Np)?.GetValue(_robot) as Transform;
                var hinge = rampT != null ? rampT.GetComponent<HingeJoint>() : null;
                var deployedField = t.GetField("_intakeDeployed", Np);
                var intakeT = (t.GetField("intakeJoint", Np)?.GetValue(_robot) as GenericJoint)?.transform;
                if (hinge == null || deployedField == null || intakeT == null) { _fit.error = "ramp HingeJoint, _intakeDeployed or intake joint not found"; yield break; }
                var rampCols = rampT.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToArray();
                var chassisCols = _robot.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger && !c.transform.IsChildOf(intakeT)
                    && (_turret == null || !c.transform.IsChildOf(_turret.transform))).ToArray();
                var chassisBoxes = chassisCols.OfType<BoxCollider>().ToArray();
                var rampMeshes = rampT.GetComponentsInChildren<MeshFilter>().Where(m => m.sharedMesh != null && m.sharedMesh.isReadable).ToArray();
                var rampVerts = new Dictionary<MeshFilter, Vector3[]>();
                foreach (var mf in rampMeshes)
                {
                    Vector3[] v;
                    try { v = mf.sharedMesh.vertices; } catch { v = Array.Empty<Vector3>(); }
                    int step = Mathf.Max(1, v.Length / 1500);
                    rampVerts[mf] = v.Where((_, i) => i % step == 0).ToArray();
                }
                if (!TryPickSpot(3.0f, out Vector3 spot, out _)) spot = new Vector3(6.6f, 0f, 0f);
                _job.robotYawDeg = 0f;
                Teleport(new Vector3(spot.x, _spawnY, spot.z), 0f);
                Vector3 anchorLocal0 = intakeT.InverseTransformPoint(rampT.position);
                _log.AppendLine($"Ramp test: hinge spring {hinge.spring.spring} damper {hinge.spring.damper} target {hinge.spring.targetPosition}, " +
                                $"limits {(hinge.useLimits ? $"{hinge.limits.min}..{hinge.limits.max}" : "off")}, {rampCols.Length} ramp collider(s)");
                var origSpring = hinge.spring; var origLimits = hinge.limits;
                var origMats = rampCols.Select(c => c.sharedMaterial).ToArray();
                // contact report: everything the intake arm and ramp touch, with the largest impulse per pair
                var contactCols = intakeT.GetComponentsInChildren<Collider>(true);
                foreach (var c in contactCols) c.providesContacts = true;
                var phaseContacts = new Dictionary<(int, int), (float imp, int n)>();
                Physics.ContactEventDelegate onContact = (scene, headers) =>
                {
                    foreach (var h in headers)
                        for (int i = 0; i < h.pairCount; i++)
                        {
                            var cp = h.GetContactPair(i);
                            var key = (cp.colliderInstanceID, cp.otherColliderInstanceID);
                            phaseContacts.TryGetValue(key, out var v);
                            phaseContacts[key] = (Mathf.Max(v.imp, cp.impulseSum.magnitude), v.n + 1);
                        }
                };
                Physics.ContactEvent += onContact;
                string ColName(int id) { var c = EditorUtility.InstanceIDToObject(id) as Collider; return c == null ? id.ToString() : RelPath(_robot.transform, c.transform) is string rp && rp.Length > 0 && c.transform.IsChildOf(_robot.transform) ? rp : "FIELD:" + c.name; }
                foreach (string variant in _job.rampTestVariants ?? new[] { "base" })
                {
                hinge.spring = origSpring; hinge.limits = origLimits;
                for (int i = 0; i < rampCols.Length; i++) rampCols[i].sharedMaterial = origMats[i];
                var ignored = new List<(Collider, Collider)>();
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                foreach (string part in variant.Split(';'))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = part.Substring(0, eq).Trim(), v = part.Substring(eq + 1).Trim();
                    if (k == "rampFriction")
                    {
                        float f = float.Parse(v, inv);
                        var m = new PhysicMaterial("Ramp test") { dynamicFriction = f, staticFriction = f, bounciness = 0f, frictionCombine = PhysicMaterialCombine.Minimum, bounceCombine = PhysicMaterialCombine.Minimum };
                        foreach (var c in rampCols) c.sharedMaterial = m;
                    }
                    else if (k == "rampSpring") { var sp = hinge.spring; sp.spring = float.Parse(v, inv); hinge.spring = sp; }
                    else if (k == "rampDamper") { var sp = hinge.spring; sp.damper = float.Parse(v, inv); hinge.spring = sp; }
                    else if (k == "rampLimitMin") { var l = hinge.limits; l.min = float.Parse(v, inv); hinge.limits = l; }
                    else if (k == "rampLimitMax") { var l = hinge.limits; l.max = float.Parse(v, inv); hinge.limits = l; }
                    else if (k == "rehinge")
                    {
                        // re-assigning the connected body rebuilds the joint frames from the current pose (hinge zero = now)
                        _log.AppendLine($"  rehinge: before hinge.angle {hinge.angle:F1}, ramp local x {Mathf.DeltaAngle(0f, rampT.localEulerAngles.x):F1}");
                        var cb = hinge.connectedBody; hinge.connectedBody = null; hinge.connectedBody = cb;
                    }
                    else if (k == "ignore")
                    {
                        var keys = v.Split('|').Select(x => x.Trim()).ToList();
                        foreach (var cc in chassisCols)
                        {
                            string full = RelPath(_robot.transform, cc.transform);
                            if (!keys.Any(x => full == x || full.EndsWith("/" + x))) continue;
                            foreach (var rc in rampCols) { Physics.IgnoreCollision(rc, cc, true); ignored.Add((rc, cc)); }
                        }
                    }
                }
                _log.AppendLine($"\n== {variant}");
                var phases = new (string name, bool deploy, bool shoot, float secs)[]
                {
                    ("stowed", false, false, 1.5f), ("deploy", true, false, 2.0f), ("stow", false, false, 2.5f),
                    ("deploy", true, false, 2.0f), ("shoot+agitate", true, true, 5.0f), ("stow", false, false, 2.5f),
                };
                foreach (var ph in phases)
                {
                    deployedField.SetValue(_robot, ph.deploy);
                    SetKeys(ph.shoot, false);
                    phaseContacts.Clear();
                    float end = Time.time + ph.secs, nextLog = 0f;
                    float aMin = float.MaxValue, aMax = float.MinValue, wMax = 0f, penMax = 0f, drift = 0f, meshPen = 0f, lowOverBumper = float.PositiveInfinity;
                    string penWith = "", meshPenWith = "";
                    Vector3 meshPenAt = Vector3.zero;
                    var samples = new List<string>();
                    while (Time.time < end)
                    {
                        KeepMatchEnabled();
                        PumpKeys();
                        deployedField.SetValue(_robot, ph.deploy);
                        yield return new WaitForFixedUpdate();
                        float ang = hinge.angle;
                        aMin = Mathf.Min(aMin, ang); aMax = Mathf.Max(aMax, ang);
                        var rrb = rampT.GetComponent<Rigidbody>();
                        if (rrb != null) wMax = Mathf.Max(wMax, rrb.angularVelocity.magnitude);
                        drift = Mathf.Max(drift, (intakeT.InverseTransformPoint(rampT.position) - anchorLocal0).magnitude);
                        foreach (var rc in rampCols)
                            foreach (var cc in chassisCols)
                            {
                                if (!rc.bounds.Intersects(cc.bounds) || Physics.GetIgnoreCollision(rc, cc)) continue;
                                if (Physics.ComputePenetration(rc, rc.transform.position, rc.transform.rotation, cc, cc.transform.position, cc.transform.rotation, out _, out float dist)
                                    && dist > penMax) { penMax = dist; penWith = (cc.transform.parent != null ? cc.transform.parent.name + "/" : "") + cc.name; }
                            }
                        // lowest ramp collider corner over the front bumper (visible bumper top is y 0.140)
                        foreach (var rc in rampCols)
                        {
                            if (!(rc is BoxCollider rb3)) continue;
                            for (int k = 0; k < 8; k++)
                            {
                                var o = new Vector3((k & 1) == 0 ? -0.5f : 0.5f, (k & 2) == 0 ? -0.5f : 0.5f, (k & 4) == 0 ? -0.5f : 0.5f);
                                var lp = _robot.transform.InverseTransformPoint(rb3.transform.TransformPoint(rb3.center + Vector3.Scale(o, rb3.size)));
                                if (lp.z > 0.372f && lp.z < 0.432f && Mathf.Abs(lp.x) < 0.42f) lowOverBumper = Mathf.Min(lowOverBumper, lp.y);
                            }
                        }
                        if (Time.time >= nextLog)
                        {
                            samples.Add($"{ang:+0;-0;0}");
                            nextLog = Time.time + 0.25f;
                            // how deep the ramp's visible mesh sits inside chassis box colliders (what you see as clipping)
                            foreach (var mf in rampMeshes)
                            {
                                var verts = rampVerts[mf];
                                for (int vi = 0; vi < verts.Length; vi++)
                                {
                                    Vector3 w = mf.transform.TransformPoint(verts[vi]);
                                    foreach (var bc in chassisBoxes)
                                    {
                                        if (!bc.bounds.Contains(w)) continue;
                                        Vector3 d = bc.transform.InverseTransformPoint(w) - bc.center;
                                        Vector3 s = bc.transform.lossyScale;
                                        float depth = Mathf.Min((bc.size.x * 0.5f - Mathf.Abs(d.x)) * Mathf.Abs(s.x),
                                                      Mathf.Min((bc.size.y * 0.5f - Mathf.Abs(d.y)) * Mathf.Abs(s.y), (bc.size.z * 0.5f - Mathf.Abs(d.z)) * Mathf.Abs(s.z)));
                                        if (depth > meshPen) { meshPen = depth; meshPenWith = RelPath(_robot.transform, bc.transform); meshPenAt = _robot.transform.InverseTransformPoint(w); }
                                    }
                                }
                            }
                        }
                    }
                    _log.AppendLine($"  {ph.name,-14} hinge angle {aMin:+0.0;-0.0}..{aMax:+0.0;-0.0} deg (every 0.25 s: {string.Join(" ", samples)}) | " +
                                    $"max spin {wMax:F1} rad/s | anchor drift {drift * 1000f:F1} mm | worst overlap with chassis {penMax * 1000f:F1} mm{(penMax > 0f ? " (" + penWith + ")" : "")}" +
                                    (float.IsPositiveInfinity(lowOverBumper) ? " | ramp never over the bumper" : $" | lowest ramp point over the bumper y {lowOverBumper:F3} ({(0.140f - lowOverBumper) * 1000f:+0;-0;0} mm into the visible bumper)"));
                    {
                        Vector3 ip = _robot.transform.InverseTransformPoint(intakeT.position);
                        _log.AppendLine($"      intake body robot-local ({ip.x:F4},{ip.y:F4},{ip.z:F4}) | ramp pivot local rot {rampT.localRotation.ToString("F4")} (x {Mathf.DeltaAngle(0f, rampT.localEulerAngles.x):F1} deg) vs hinge.angle {hinge.angle:F1}");
                        var gj =intakeT.GetComponent<GenericJoint>();
                        var cj = intakeT.GetComponent<ConfigurableJoint>();
                        object Gv(string n) => typeof(GenericJoint).GetField(n, Np)?.GetValue(gj);
                        _log.AppendLine($"      intake joint current {Gv("CurrentValue")} in, target {Gv("TargetValue")} in, start z {intakeT.localPosition.z - (float)(Gv("CurrentValue") ?? 0f) * 0.0254f:F4} | " +
                                        $"localPos {intakeT.localPosition.ToString("F4")} | zMotion {cj.zMotion} limit {cj.linearLimit.limit:F3} | auto {cj.autoConfigureConnectedAnchor} connectedAnchor {cj.connectedAnchor.ToString("F4")} | " +
                                        $"zDrive damper {cj.zDrive.positionDamper} maxF {cj.zDrive.maximumForce} | targetVel {cj.targetVelocity.ToString("F3")} | state {BaseGameManager.Instance?.RobotState} | locked {Gv("locked")}");
                        var arb = intakeT.GetComponent<Rigidbody>();
                        _log.AppendLine($"      arm rb sleeping {arb.IsSleeping()} vel {arb.velocity.ToString("F3")} kinematic {arb.isKinematic} constraints {arb.constraints} | joint currentForce {cj.currentForce.ToString("F1")}");
                        foreach (var kv in phaseContacts.OrderByDescending(x => x.Value.imp).Take(10))
                            _log.AppendLine($"      contact {ColName(kv.Key.Item1)}  <->  {ColName(kv.Key.Item2)} | max impulse {kv.Value.imp:F3} N*s over {kv.Value.n} steps");
                    }
                    if (ph.name == "stowed" || ph.name == "stow")
                    {
                        Vector3 pl = _robot.transform.InverseTransformPoint(rampT.position);
                        Quaternion ql = Quaternion.Inverse(_robot.transform.rotation) * rampT.rotation;
                        File.WriteAllText("Logs/ObsidianRampPose.txt", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "{0} {1} {2} {3} {4} {5} {6}", pl.x, pl.y, pl.z, ql.x, ql.y, ql.z, ql.w));
                        foreach (var rc in rampCols)
                        {
                            var bb = rc.bounds;
                            Vector3 lo = _robot.transform.InverseTransformPoint(bb.min), hi = _robot.transform.InverseTransformPoint(bb.max);
                            _log.AppendLine($"      ramp collider {rc.name}: robot-local bounds ({Mathf.Min(lo.x, hi.x):F3},{Mathf.Min(lo.y, hi.y):F3},{Mathf.Min(lo.z, hi.z):F3})..({Mathf.Max(lo.x, hi.x):F3},{Mathf.Max(lo.y, hi.y):F3},{Mathf.Max(lo.z, hi.z):F3})");
                        }
                    }
                    SaveProgress();
                }
                foreach (var (a, b) in ignored) Physics.IgnoreCollision(a, b, false);
                }
                Physics.ContactEvent -= onContact;
                foreach (var c in contactCols) if (c != null) c.providesContacts = false;
                hinge.spring = origSpring; hinge.limits = origLimits;
                for (int i = 0; i < rampCols.Length; i++) rampCols[i].sharedMaterial = origMats[i];
            }

            // ---------------- hood arc bake capture ----------------
            private void CaptureHoodArc()
            {
                Transform root = _robot.transform;
                Transform hood = _hood.transform;
                Transform arc = hood.Find("Generated Hood Arc");
                if (arc == null) { _fit.error = "the spawned robot has no 'Generated Hood Arc' (arc code removed or generateHoodArc off)"; return; }
                var fric = typeof(global::Obsidian).GetField("hoodArcFriction", Np);
                var bake = new ArcBake
                {
                    hoodPath = RelPath(root, hood), hoodIndexPath = IndexPath(root, hood), layer = arc.gameObject.layer,
                    friction = fric != null ? (float)fric.GetValue(_robot) : 0.6f,
                    arcPos = arc.localPosition, arcRot = arc.localRotation, arcScale = arc.localScale,
                };
                foreach (Transform sg in arc)
                {
                    var col = sg.GetComponent<Collider>();
                    if (col == null || !sg.gameObject.activeSelf) continue;
                    var rec = new ArcSeg { name = sg.name, layer = sg.gameObject.layer, pos = sg.localPosition, rot = sg.localRotation, scale = sg.localScale, excludeLayers = col.excludeLayers.value };
                    if (col is CapsuleCollider cap) { rec.type = "Capsule"; rec.radius = cap.radius; rec.height = cap.height; rec.direction = cap.direction; rec.center = cap.center; }
                    else if (col is BoxCollider box) { rec.size = box.size; rec.center = box.center; }
                    else continue;
                    var pm = col.sharedMaterial;
                    if (pm != null)
                    {
                        rec.mat = pm.name.Replace(" (Instance)", "");
                        rec.friction = pm.dynamicFriction;
                        rec.frictionCombine = (int)pm.frictionCombine;
                    }
                    bake.segs.Add(rec);
                }

                // colliders the arc code switched off = off on the spawned turret but on in the prefab asset
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
                Transform assetRoot = asset.GetComponentInChildren<global::Obsidian>(true)?.transform ?? asset.transform;
                var names = new List<string>();
                foreach (var c in _robot.GetComponentsInChildren<Collider>(true))
                {
                    if (c.enabled || c.isTrigger || c.transform.IsChildOf(arc)) continue;
                    string path = RelPath(root, c.transform);
                    int[] ip = IndexPath(root, c.transform);
                    Transform at = ResolvePath(assetRoot, ip, path);
                    if (at == null) continue;
                    int idx = Array.IndexOf(c.GetComponents<Collider>(), c);
                    var acs = at.GetComponents<Collider>();
                    if (idx < 0 || idx >= acs.Length || acs[idx].GetType() != c.GetType() || !acs[idx].enabled) continue;
                    bake.disabled.Add(new ColliderRef { path = path, indexPath = ip, type = c.GetType().Name, index = idx });
                    names.Add((c.transform.parent != null ? c.transform.parent.name + "/" : "") + c.name);
                }
                File.WriteAllText(ArcBakePath, JsonUtility.ToJson(bake, true));
                _log.AppendLine($"Hood arc bake: {bake.segs.Count} collider(s) under {bake.hoodPath} ({string.Join(", ", bake.segs.Select(x => x.name))}), " +
                                $"{bake.disabled.Count} collider(s) switched off: {string.Join(", ", names)}");
                SaveProgress();
            }

            // ---------------- hood accessories: heading rails and cope hood ----------------
            // (MoSim docs, Turret Tuning) Heading rails: two rows of capsules along the hood that the ball rides on, so it
            // is centred sideways while the flywheel keeps the final say. Cope hood: a plate that carries on past the end
            // of the hood, so balls settle onto it before release and leave with a more repeatable arc and speed.
            private class AccSpec
            {
                public bool rails; public float railSpacing = 0.128f, railRadius = 0.026f, railGap = 0.003f, railStart = float.NaN, railEnd = float.NaN, railFriction;
                public int railCount = 6;
                public bool cope; public float copeLen = 0.08f, copeFriction, copeTilt; public bool copeExcludeField = true;
                public bool Any => rails || cope;

                public bool TrySet(string key, string val)
                {
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    float Fv() => float.Parse(val, inv);
                    bool Bv() => val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    switch (key)
                    {
                        case "rails": rails = Bv(); return true;
                        case "railSpacing": railSpacing = Fv(); return true;
                        case "railRadius": railRadius = Fv(); return true;
                        case "railGap": railGap = Fv(); return true;
                        case "railStart": railStart = Fv(); return true;
                        case "railEnd": railEnd = Fv(); return true;
                        case "railFriction": railFriction = Fv(); return true;
                        case "railCount": railCount = Mathf.Max(1, int.Parse(val, inv)); return true;
                        case "cope": cope = Bv(); return true;
                        case "copeLen": copeLen = Fv(); return true;
                        case "copeFriction": copeFriction = Fv(); return true;
                        case "copeTilt": copeTilt = Fv(); return true;
                        case "copeExcludeField": copeExcludeField = Bv(); return true;
                    }
                    return false;
                }
            }

            /// <summary>Removes earlier accessories from the hood arc and builds the ones <paramref name="spec"/> asks for,
            /// laid out on the same circle and angles as the generated arc. Returns a short description.</summary>
            private string BuildAccessories(AccSpec spec)
            {
                var t = typeof(global::Obsidian);
                Transform hood = _hood.transform;
                Transform arc = hood.Find("Generated Hood Arc") ?? hood.Find(BakedArcName);
                if (arc == null) return "no hood arc to build on";
                bool removed = false;
                for (int i = arc.childCount - 1; i >= 0; i--)
                {
                    var ch = arc.GetChild(i);
                    if (!ch.name.StartsWith(AccPrefix)) continue;
                    ch.gameObject.SetActive(false);
                    Destroy(ch.gameObject);
                    removed = true;
                }
                if (!spec.Any) return "";

                float Fld(string n, float d) { var f = t.GetField(n, Np); return f != null ? Convert.ToSingle(f.GetValue(_robot)) : d; }
                float start = Fld("hoodArcStartAngle", -40f), end = Fld("hoodArcEndAngle", 15f), flareEnd = Fld("hoodArcFlareEndAngle", 0f);
                float radius = Fld("hoodArcRadius", 0.20f), entry = Fld("hoodArcEntryRadius", 0.24f), width = Fld("hoodArcWidth", 0.17f), thick = Fld("hoodArcThickness", 0.01f);
                int segs = Mathf.RoundToInt(Fld("hoodArcSegments", 10f));
                Vector3 center = hood.position, axis = hood.right;
                Transform s0 = arc.Find("Hood Arc 0"), sN = arc.Find("Hood Arc " + (segs - 1));
                if (s0 == null || sN == null) return "arc segments not found";
                // recover the arc's in-plane basis from its first and last segment (each sits on its bisector angle)
                float step = (end - start) / segs;
                float a = (start + step * 0.5f) * Mathf.Deg2Rad, b = (start + step * (segs - 0.5f)) * Mathf.Deg2Rad;
                Vector3 da = Vector3.ProjectOnPlane(s0.position - center, axis).normalized;
                Vector3 db = Vector3.ProjectOnPlane(sN.position - center, axis).normalized;
                float sab = Mathf.Sin(b - a);
                Vector3 outDir = ((da * Mathf.Sin(b) - db * Mathf.Sin(a)) / sab).normalized;
                Vector3 upDir = ((db * Mathf.Cos(a) - da * Mathf.Cos(b)) / sab).normalized;
                float R(float deg) => deg >= flareEnd || flareEnd <= start ? radius : Mathf.Lerp(entry, radius, Mathf.InverseLerp(start, flareEnd, deg));
                Vector3 D(float deg) { float r = deg * Mathf.Deg2Rad; return Mathf.Cos(r) * outDir + Mathf.Sin(r) * upDir; }
                PhysicMaterial Mat(string n, float f) => new PhysicMaterial(n)
                {
                    dynamicFriction = f, staticFriction = f, bounciness = 0f,
                    frictionCombine = f <= 0f ? PhysicMaterialCombine.Minimum : PhysicMaterialCombine.Maximum,
                    bounceCombine = PhysicMaterialCombine.Minimum,
                };
                var parts = new List<string>();

                if (spec.rails)
                {
                    float half = spec.railSpacing * 0.5f, reach = 0.075f + spec.railRadius;
                    float lift = half < reach ? Mathf.Sqrt(reach * reach - half * half) : 0f;
                    float off = spec.railGap + lift - 0.075f;   // rail axis radius minus hood face radius
                    float a0 = float.IsNaN(spec.railStart) ? start : spec.railStart, a1 = float.IsNaN(spec.railEnd) ? end : spec.railEnd;
                    var mat = Mat("Obsidian Hood Rails", spec.railFriction);
                    foreach (int side in new[] { -1, 1 })
                        for (int k = 0; k < spec.railCount; k++)
                        {
                            float t0 = a0 + (a1 - a0) * k / spec.railCount, t1 = a0 + (a1 - a0) * (k + 1) / spec.railCount;
                            Vector3 lat = axis * (side * half);
                            Vector3 A = center + lat + (R(t0) + off) * D(t0), B = center + lat + (R(t1) + off) * D(t1);
                            var go = new GameObject($"{AccPrefix}Rail {(side < 0 ? "L" : "R")} {k}") { layer = arc.gameObject.layer };
                            go.transform.SetParent(arc, true);
                            go.transform.SetPositionAndRotation((A + B) * 0.5f, Quaternion.LookRotation((B - A).normalized, -D(0.5f * (t0 + t1))));
                            var cap = go.AddComponent<CapsuleCollider>();
                            cap.direction = 2;
                            cap.radius = spec.railRadius;
                            cap.height = (B - A).magnitude + 2f * spec.railRadius;
                            cap.sharedMaterial = mat;
                        }
                    parts.Add($"rails {spec.railCount}x2 r {spec.railRadius:F3} spacing {spec.railSpacing:F3} gap {spec.railGap:+0.000;-0.000} {a0:F0}..{a1:F0} deg friction {spec.railFriction:F2}");
                }
                if (spec.cope)
                {
                    float te = end;
                    Vector3 P = center + R(te) * D(te);
                    // tangent = d/dangle of D (the way the ball travels); +tilt bends the plate on toward the wheel
                    float ter = te * Mathf.Deg2Rad, tl = spec.copeTilt * Mathf.Deg2Rad;
                    Vector3 tan0 = -Mathf.Sin(ter) * outDir + Mathf.Cos(ter) * upDir, in0 = -D(te);
                    Vector3 tan = Mathf.Cos(tl) * tan0 + Mathf.Sin(tl) * in0;
                    Vector3 inN = Mathf.Cos(tl) * in0 - Mathf.Sin(tl) * tan0;
                    float L = spec.copeLen;
                    var go = new GameObject($"{AccPrefix}Cope Hood") { layer = arc.gameObject.layer };
                    go.transform.SetParent(arc, true);
                    go.transform.SetPositionAndRotation(P + tan * (L * 0.5f - 0.005f) - inN * (thick * 0.5f), Quaternion.LookRotation(tan, inN));
                    var box = go.AddComponent<BoxCollider>();
                    box.size = new Vector3(width, thick, L + 0.01f);
                    box.sharedMaterial = Mat("Obsidian Cope Hood", spec.copeFriction);
                    if (spec.copeExcludeField) box.excludeLayers = (1 << 0) | (1 << LayerMask.NameToLayer("Field"));
                    parts.Add($"cope hood {L:F3} m tilt {spec.copeTilt:+0;-0;0} deg friction {spec.copeFriction:F2}{(spec.copeExcludeField ? " (ignores Default/Field)" : "")}");
                }
                if (spec.Any || removed) t.GetMethod("IgnoreSelfCollisions", Np)?.Invoke(_robot, null);
                return string.Join("; ", parts);
            }

            // ---------------- handoff probe ----------------
            /// <summary>Turret yaw relative to the chassis, degrees in (-180, 180]; 0 = the prefab's turret pose.</summary>
            private float TurretRelYaw()
            {
                Quaternion rel = Quaternion.Inverse(_robot.transform.rotation) * _turret.transform.rotation;
                return Mathf.DeltaAngle(0f, rel.eulerAngles.y);
            }

            private static object ParseFieldValue(Type type, string val)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                if (type == typeof(float)) return float.Parse(val, inv);
                if (type == typeof(int)) return int.Parse(val, inv);
                if (type == typeof(bool)) return val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                if (type.IsEnum) return Enum.Parse(type, val, true);
                return null;
            }

            private IEnumerator HandoffProbe()
            {
                var t = typeof(global::Obsidian);
                _wheelIr = FirstShooterRoller();
                _logContacts = true;
                float d = _job.handoffDistance, rpm = _job.handoffRpm, hood = _job.handoffHood;
                if (!TryPickSpot(d, out Vector3 spot, out float line))
                {
                    _log.AppendLine($"Handoff probe: no clear spot at {d:F1} m");
                    yield break;
                }
                float origYaw = _job.robotYawDeg;
                _log.AppendLine($"Handoff probe: {d:F1} m spot ({spot.x:F2},{spot.z:F2}) line {line:+0;-0;0}deg, {rpm:F0} rpm, hood {hood:F0}, " +
                                $"{_job.handoffBalls} balls per heading. Turret frame: x = shaft side, y = up, z = turret forward. " +
                                "Contact = first frame the ball is within reach of the shooter wheel.");

                // Variants: ';'-separated assignments. "field=value" sets an Obsidian field; "kicker.field=value" or
                // "kickerTop.field=value" sets an InteractionRoller field on every kicker roller (or only the top pair,
                // the two above robot-local y 0.28); "despin=1" zeroes the ball's spin when it reaches the shooter wheel.
                var rollerSets = new Dictionary<string, List<InteractionRoller>>
                {
                    ["kicker"] = GroupRollers("kickerRollers"),
                    ["shooter"] = GroupRollers("shooterWheels"),
                    ["spindexer"] = GroupRollers("spindexerRollers"),
                    ["intake"] = GroupRollers("intakeRollers"),
                };
                Vector3 Loc(InteractionRoller r) => _robot.transform.InverseTransformPoint(r.transform.position);
                rollerSets["kickerTop"] = rollerSets["kicker"].Where(r => Loc(r).y > 0.28f).ToList();
                // top pinch sides (robot-local x either side of the turret axis at -0.14) and the single-sided middle stage
                rollerSets["kickerTopL"] = rollerSets["kicker"].Where(r => Loc(r).y > 0.28f && Loc(r).x < -0.14f).ToList();
                rollerSets["kickerTopR"] = rollerSets["kicker"].Where(r => Loc(r).y > 0.28f && Loc(r).x > -0.14f).ToList();
                rollerSets["kickerMid"] = rollerSets["kicker"].Where(r => Loc(r).y > 0.18f && Loc(r).y <= 0.28f).ToList();
                var allRollers = rollerSets.Values.SelectMany(x => x).Distinct().ToList();
                var rollerSnap = allRollers.Select(SnapshotRoller).ToList();
                var touched = new Dictionary<string, object>();
                foreach (string v in _job.handoffVariants)
                    foreach (string part in v.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        string name = part.Substring(0, eq).Trim();
                        var f = t.GetField(name, Np);
                        if (f != null && !touched.ContainsKey(name)) touched[name] = f.GetValue(_robot);
                    }
                var rebuild = t.GetMethod("RebuildHandoff", Np);
                var disabledByVariant = new List<Collider>();
                var enabledByVariant = new List<Collider>();

                foreach (string variant in _job.handoffVariants)
                {
                    foreach (var kv in touched) t.GetField(kv.Key, Np).SetValue(_robot, kv.Value);
                    for (int i = 0; i < allRollers.Count; i++) RestoreRoller(allRollers[i], rollerSnap[i]);
                    _despinAtWheel = false;
                    float vRpm = rpm, vHood = hood;
                    var acc = new AccSpec();
                    foreach (var c in disabledByVariant) if (c != null) c.enabled = true;
                    disabledByVariant.Clear();
                    foreach (var c in enabledByVariant) if (c != null) c.enabled = false;
                    enabledByVariant.Clear();
                    bool ok = true;
                    foreach (string part in variant.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        string name = part.Substring(0, eq).Trim();
                        string sval = part.Substring(eq + 1).Trim();
                        if (name == "despin") { _despinAtWheel = sval == "1" || sval == "true"; continue; }
                        if (name == "probeRpm") { vRpm = float.Parse(sval, System.Globalization.CultureInfo.InvariantCulture); continue; }
                        if (name == "probeHood") { vHood = float.Parse(sval, System.Globalization.CultureInfo.InvariantCulture); continue; }
                        if (acc.TrySet(name, sval)) continue;
                        if (name == "enable")
                        {
                            // '|'-separated "parent/name" keys of disabled chassis colliders to switch on for this variant
                            var keys = sval.Split('|').Select(k => k.Trim()).Where(k => k.Length > 0).ToList();
                            foreach (var c in _robot.GetComponentsInChildren<Collider>(true))
                            {
                                if (c.enabled || c.isTrigger) continue;
                                string full = RelPath(_robot.transform, c.transform);
                                if (!keys.Any(k => full == k || full.EndsWith("/" + k))) continue;
                                c.enabled = true;
                                enabledByVariant.Add(c);
                            }
                            if (enabledByVariant.Count == 0) ok = false;
                            continue;
                        }
                        if (name == "disable")
                        {
                            // '|'-separated "parent/name" keys of chassis colliders to switch off for this variant
                            var keys = sval.Split('|').Select(k => k.Trim()).Where(k => k.Length > 0).ToList();
                            foreach (var c in _robot.GetComponentsInChildren<Collider>(true))
                            {
                                if (!c.enabled || c.isTrigger) continue;
                                string full = RelPath(_robot.transform, c.transform);
                                if (!keys.Any(k => full == k || full.EndsWith("/" + k))) continue;
                                c.enabled = false;
                                disabledByVariant.Add(c);
                            }
                            if (disabledByVariant.Count == 0) ok = false;
                            continue;
                        }
                        int dot = name.IndexOf('.');
                        if (dot > 0 && rollerSets.TryGetValue(name.Substring(0, dot), out var targets))
                        {
                            string field = name.Substring(dot + 1);
                            if (targets.Count == 0 || !targets.All(r => SetRollerField(r, field, sval))) ok = false;
                            continue;
                        }
                        var f = t.GetField(name, Np);
                        object val = f != null ? ParseFieldValue(f.FieldType, sval) : null;
                        if (val != null) f.SetValue(_robot, val);
                        else ok = false;
                    }
                    if (!ok) { _log.AppendLine($"Handoff probe: can't apply '{variant}', skipped"); continue; }
                    rebuild?.Invoke(_robot, null);
                    string accInfo = BuildAccessories(acc);
                    _log.AppendLine($"\n== {variant}" + (accInfo.Length > 0 ? $"   [{accInfo}]" : ""));

                    var allV0 = new List<float>();
                    var allPitch = new List<float>();
                    var allDLat = new List<float>();
                    var allDr = new List<float>();
                    var shotV0 = new List<float>();
                    int popped = 0, lost = 0, stuck = 0;
                    int scoredTotal = 0, firedTotal = 0;
                    foreach (float yaw in _job.handoffYaws)
                    {
                        _job.robotYawDeg = yaw;
                        StatusSummary = $"Handoff probe {variant}: robot yaw {yaw:F0}";
                        ShotStats s = null;
                        yield return Volley(spot, vRpm, vHood, _job.handoffBalls, _job.ballInterval, _job.handoffFromHopper, false, r => s = r);
                        var balls = _lastTracked ?? new List<Tracked>();
                        var meas = balls.Where(b => b.measured).ToList();
                        var tch = balls.Where(b => b.touched).ToList();
                        allV0.AddRange(meas.Select(b => b.launchSpeed));
                        allPitch.AddRange(meas.Select(b => b.launchPitch));
                        allDLat.AddRange(balls.Where(b => b.crossed).Select(b => b.dLat));
                        allDr.AddRange(balls.Where(b => b.crossed).Select(b => b.dr));
                        // shot = went through the shooter wheel; popped = left the robot fast without touching the wheel;
                        // lost = ended outside the robot without launching; stuck = still inside the robot at the end
                        foreach (var b in balls)
                        {
                            if (b.launched && b.touched) { if (b.measured) shotV0.Add(b.launchSpeed); }
                            else if (b.launched) popped++;
                            else if (Mathf.Abs(b.endLocal.x) > 0.45f || Mathf.Abs(b.endLocal.z) > 0.45f || b.endLocal.y < 0.08f) lost++;
                            else stuck++;
                        }
                        scoredTotal += s.scored;
                        firedTotal += s.fired;

                        Vector3 Avg(Func<Tracked, Vector3> sel) => tch.Count == 0 ? Vector3.zero : tch.Aggregate(Vector3.zero, (a, b) => a + sel(b)) / tch.Count;
                        string V(Vector3 x) => $"({x.x:+0.00;-0.00},{x.y:+0.00;-0.00},{x.z:+0.00;-0.00})";
                        float rel = tch.Count > 0 ? tch.Average(b => b.touchRelYaw) : TurretRelYaw();
                        string v0 = meas.Count > 0 ? $"{meas.Average(b => b.launchSpeed):F2}±{Std(meas.Select(b => b.launchSpeed)):F2} ({meas.Min(b => b.launchSpeed):F2}..{meas.Max(b => b.launchSpeed):F2})" : "-";
                        _log.AppendLine($"  yaw {yaw,4:F0} | turret {rel,5:+0;-0;0} deg | v0 {v0} pitch {s.avgPitch:F1} spin {s.spinAvg:F0} | dr {F(s.avgDr)} dLat {F(s.avgDLat)} scored {s.scored}/{s.fired} launched {s.launched}");
                        _log.AppendLine($"      at wheel ({tch.Count} balls): turret-frame vel {V(Avg(b => b.touchVelT))} spin {V(Avg(b => b.touchSpinT))} pos {V(Avg(b => b.touchPosT))} | chassis-frame vel {V(Avg(b => b.touchVelC))}");
                        var contacts = new Dictionary<string, float>();
                        foreach (var b in balls)
                            if (b.contactLog != null)
                                foreach (var kv in b.contactLog.impulse)
                                {
                                    contacts.TryGetValue(kv.Key, out float sum);
                                    contacts[kv.Key] = sum + kv.Value / Mathf.Max(1, balls.Count);
                                }
                        _log.AppendLine("      contact impulse per ball (N*s): " + (contacts.Count == 0 ? "none" :
                            string.Join(", ", contacts.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key} {kv.Value:F3}"))));
                        if (s.launched < s.fired) _log.AppendLine("      " + s.FeedSummary);
                        if (s.launched < s.fired || meas.Any(b => b.launchSpeed < 4f))
                            for (int bi = 0; bi < balls.Count; bi++)
                            {
                                var b = balls[bi];
                                string pb = bi < s.perBall.Count ? s.perBall[bi] : "";
                                bool dud = !b.launched || (b.measured && b.launchSpeed < 4f);
                                string ct = dud && b.contactLog != null
                                    ? " | touched " + string.Join(", ", b.contactLog.impulse.OrderByDescending(kv => kv.Value).Take(5).Select(kv => $"{kv.Key} {kv.Value:F2}"))
                                    : "";
                                string wheel = b.touched ? $" | at wheel vel {b.touchVelT.y:F2} up" : " | never reached wheel";
                                _log.AppendLine($"        #{bi} {pb}{(dud ? wheel + ct : "")}");
                            }
                        SaveProgress();
                    }
                    if (allV0.Count > 0)
                        _log.AppendLine($"  {variant}: v0 {allV0.Average():F2} avg, spread {allV0.Min():F2}..{allV0.Max():F2} (std {Std(allV0):F2}), " +
                                        $"pitch std {Std(allPitch):F2} deg, sideways miss avg {(allDLat.Count > 0 ? allDLat.Average() : float.NaN):+0.00;-0.00} std {Std(allDLat):F2} m, " +
                                        $"range miss std {Std(allDr):F2} m, scored {scoredTotal}/{firedTotal}");
                    float shotAvg = shotV0.Count > 0 ? shotV0.Average() : float.NaN;
                    _log.AppendLine($"  {variant}: feed: {shotV0.Count} shot (v0 {shotAvg:F2}±{Std(shotV0):F2}, {shotV0.Count(v => v < shotAvg - 1.5f)} slow, {shotV0.Count(v => v > shotAvg + 1.5f)} fast), " +
                                    $"{popped} popped out of the hopper, {lost} lost from the robot, {stuck} stuck, of {firedTotal}");
                }
                foreach (var kv in touched) t.GetField(kv.Key, Np).SetValue(_robot, kv.Value);
                for (int i = 0; i < allRollers.Count; i++) RestoreRoller(allRollers[i], rollerSnap[i]);
                foreach (var c in disabledByVariant) if (c != null) c.enabled = true;
                foreach (var c in enabledByVariant) if (c != null) c.enabled = false;
                rebuild?.Invoke(_robot, null);
                BuildAccessories(new AccSpec());
                _despinAtWheel = false;
                _job.robotYawDeg = origYaw;
                _logContacts = false;
            }

            private bool _despinAtWheel;

            private List<InteractionRoller> GroupRollers(string groupField)
            {
                var group = typeof(global::Obsidian).GetField(groupField, Np)?.GetValue(_robot) as RollerGroup;
                var f = typeof(RollerGroup).GetField("rollers", Np);
                var inst = group != null ? f?.GetValue(group) as RollerGroup.RollerInstance[] : null;
                return (inst ?? Array.Empty<RollerGroup.RollerInstance>())
                    .Select(i => i?.GetInteractionRoller()).Where(r => r != null).ToList();
            }

            private static readonly string[] RollerFields =
                { "radius", "length", "maxSquish", "compressionStiffness", "compressionDamping", "frictionCoefficient", "coreFriction", "rpm",
                  "motorSlipResponse", "scrubForces", "frictionCoupledToNormal", "motor" };

            private static Dictionary<string, object> SnapshotRoller(InteractionRoller r)
            {
                var d = new Dictionary<string, object>();
                foreach (string n in RollerFields)
                {
                    var f = typeof(InteractionRoller).GetField(n, Np);
                    if (f != null) d[n] = f.GetValue(r);
                }
                return d;
            }

            private static void RestoreRoller(InteractionRoller r, Dictionary<string, object> snap)
            {
                foreach (var kv in snap) typeof(InteractionRoller).GetField(kv.Key, Np).SetValue(r, kv.Value);
                RefreshRollerGeometry(r);
            }

            private static bool SetRollerField(InteractionRoller r, string field, string val)
            {
                var f = typeof(InteractionRoller).GetField(field, Np);
                object v = f != null ? ParseFieldValue(f.FieldType, val) : null;
                if (v == null) return false;
                f.SetValue(r, v);
                RefreshRollerGeometry(r);
                return true;
            }

            /// <summary>Pushes radius / squish / core friction changes into the values and colliders Start() built.</summary>
            private static void RefreshRollerGeometry(InteractionRoller r)
            {
                var T = typeof(InteractionRoller);
                float radius = (float)T.GetField("radius", Np).GetValue(r);
                float squish = (float)T.GetField("maxSquish", Np).GetValue(r);
                float length = (float)T.GetField("length", Np).GetValue(r);
                float coreFriction = (float)T.GetField("coreFriction", Np).GetValue(r);
                float mRadius = radius * 0.0254f;
                T.GetField("_mRadius", Np)?.SetValue(r, mRadius);
                var half = (Vector3)T.GetField("_halfExtents", Np).GetValue(r);
                T.GetField("_halfExtents", Np)?.SetValue(r, new Vector3(half.x, mRadius, half.z));
                T.GetField("_mLength", Np)?.SetValue(r, length * 0.0254f);
                half = (Vector3)T.GetField("_halfExtents", Np).GetValue(r);
                T.GetField("_halfExtents", Np)?.SetValue(r, new Vector3(length * 0.0254f * 0.5f, half.y, half.z));
                if (T.GetField("_triggerCollider", Np)?.GetValue(r) is CapsuleCollider cap) { cap.radius = mRadius; cap.height = length * 0.0254f; }
                T.GetMethod("ChangeMotorV1", Np)?.Invoke(r, new[] { T.GetField("motor", Np).GetValue(r) });
                var core = r.transform.Find("Wheel_InternalCore");
                if (core != null && core.TryGetComponent(out CapsuleCollider cc))
                {
                    cc.radius = Mathf.Max(0.001f, (radius - squish) * 0.0254f);
                    cc.height = length * 0.0254f;
                    if (cc.sharedMaterial != null)
                    {
                        cc.sharedMaterial.dynamicFriction = coreFriction;
                        cc.sharedMaterial.staticFriction = coreFriction;
                    }
                }
            }

            // ---------------- helpers ----------------
            private void SetOverride(float rpm, float hood)
            {
                var fw = new[] { new DistanceValue { distance = 0f, value = rpm } };
                var hd = new[] { new DistanceValue { distance = 0f, value = hood } };
                _fwInterp.interpolationMap = fw;
                _hoodInterp.interpolationMap = hd;
                _sortedCacheField?.SetValue(_fwInterp, fw);
                _sortedCacheField?.SetValue(_hoodInterp, hd);
            }

            private void RestoreMaps()
            {
                if (_fwInterp == null || _origFwMap == null) return;
                _fwInterp.interpolationMap = _origFwMap;
                _hoodInterp.interpolationMap = _origHoodMap;
                var init = typeof(Interpolation).GetMethod("InitializeCache", BindingFlags.Instance | BindingFlags.NonPublic);
                init?.Invoke(_fwInterp, null);
                init?.Invoke(_hoodInterp, null);
            }

            /// <summary>Robot heading for a shot from <paramref name="spot"/>: the job yaw with a turret, otherwise facing
            /// the shooter (shooterYawOffset from the robot's front) at the target, like the drivetrain auto-aim.</summary>
            private float SpotYaw(Vector3 spot)
            {
                if (_turret != null) return _job.robotYawDeg;
                var f = _rt.GetField("shooterYawOffset", BindingFlags.Instance | BindingFlags.NonPublic);
                float off = f != null ? (float)f.GetValue(_robot) : 0f;
                return Mathf.Atan2(_tgtPos.x - spot.x, _tgtPos.z - spot.z) * Mathf.Rad2Deg + off;
            }

            /// <summary>Map runs fit raw table values, so shot trims (flywheelScale / flywheelOffsetRpm /
            /// hoodOffsetDegrees, where the robot has them) are set neutral for the run; ApplyFit resets them in the prefab.</summary>
            private void NeutralTrims()
            {
                foreach (var (name, neutral) in new[] { ("flywheelScale", 1f), ("flywheelOffsetRpm", 0f), ("hoodOffsetDegrees", 0f) })
                {
                    var f = _rt.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                    if (f == null || f.FieldType != typeof(float)) continue;
                    float was = (float)f.GetValue(_robot);
                    if (!Mathf.Approximately(was, neutral)) _log.AppendLine($"Map run: {name} {was:0.###} -> {neutral:0.###} (neutral while fitting; apply resets it in the prefab)");
                    f.SetValue(_robot, neutral);
                }
            }

            private void Teleport(Vector3 pos, float yawDeg)
            {
                Quaternion rot = Quaternion.Euler(0f, yawDeg, 0f);
                _robot.transform.SetPositionAndRotation(pos, rot);
                for (int i = 0; i < _rbs.Length; i++)
                {
                    var rb = _rbs[i];
                    if (rb == null) continue;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    if (rb.gameObject != _robot.gameObject)
                    {
                        Vector3 wp = pos + rot * _relPos[i];
                        Quaternion wr = rot * _relRot[i];
                        rb.transform.SetPositionAndRotation(wp, wr);
                        rb.position = wp;
                        rb.rotation = wr;
                    }
                    else
                    {
                        rb.position = pos;
                        rb.rotation = rot;
                        rb.constraints = RigidbodyConstraints.FreezeAll;
                    }
                }
                Physics.SyncTransforms();
            }

            private IEnumerator Hold(float seconds)
            {
                float end = Time.time + seconds;
                while (Time.time < end)
                {
                    KeepMatchEnabled();
                    PumpKeys();
                    yield return new WaitForFixedUpdate();
                }
            }

            private void CleanupBalls()
            {
                foreach (var b in _spawnedBalls) if (b != null) Destroy(b);
                _spawnedBalls.Clear();
            }

            private static void KeepMatchEnabled()
            {
                if (BaseGameManager.Instance == null) return;
                var tm = BaseGameManager.Instance.GetComponent<BaseTimerManager>();
                if (tm != null)
                {
                    tm.PauseTimer();
                    typeof(BaseTimerManager).GetProperty("Timer")?.SetValue(tm, 155f);
                    typeof(BaseTimerManager).GetProperty("CurrentGameState")?.SetValue(tm, GameState.Auto);
                    typeof(BaseTimerManager).GetProperty("CurrentRobotState")?.SetValue(tm, RobotState.Enabled);
                }
                RebuiltShifts.ActiveHub = ActiveHub.Both;
            }

            private IEnumerator EnsureSpawned(Alliance alliance)
            {
                StatusSummary = "Waiting for managers...";
                float deadline = Time.realtimeSinceStartup + 20f;
                while ((BaseGameManager.Instance == null || FindFirstObjectByType<RobotSpawnController>() == null) && Time.realtimeSinceStartup < deadline)
                    yield return null;
                if (BaseGameManager.Instance == null) { _fit.error = "BaseGameManager not found"; yield break; }

                var rsc = FindFirstObjectByType<RobotSpawnController>();
                if (MatchManager.Instance != null)
                    MatchManager.Instance.GetOrCreatePlayerSettings(0).alliance = alliance;

                var meta = AssetDatabase.LoadAssetAtPath<RobotMetadataSO>(RobotAssetPath);
                if (meta == null) { _fit.error = RobotAssetPath + " not found"; yield break; }

                while (!rsc.EditorWaitingForInitialSpawn && !rsc.EditorInitialSpawnComplete && Time.realtimeSinceStartup < deadline)
                    yield return null;

                var existing = FindRobot();
                if (existing == null || existing.Alliance != alliance || rsc.EditorRobotOverride != meta)
                {
                    StatusSummary = $"Switching robot to {ActiveRobot}...";
                    if (!rsc.EditorTrySwitchRobot(meta, 0, out string err))
                    {
                        _fit.error = "EditorTrySwitchRobot failed: " + err;
                        yield break;
                    }
                    yield return null;
                    while (BaseGameManager.Instance.IsResetting && Time.realtimeSinceStartup < deadline + 20f)
                        yield return null;
                }
                while ((FindRobot() == null || !rsc.EditorInitialSpawnComplete) && Time.realtimeSinceStartup < deadline + 20f)
                    yield return null;

                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForSeconds(0.25f);
            }

            private void SetupVirtualInput()
            {
                if (!_inputSaved)
                {
                    _origBg = InputSystem.settings.backgroundBehavior;
                    _origEditorInput = InputSystem.settings.editorInputBehaviorInPlayMode;
                    _inputSaved = true;
                }
                InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
                InputSystem.settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;

                foreach (var dev in InputSystem.devices.ToArray())
                    if (dev is Keyboard kb && kb.name.StartsWith("ObsidianMapperVKB")) InputSystem.RemoveDevice(kb);
                _vkb = InputSystem.AddDevice<Keyboard>("ObsidianMapperVKB");
                string prefix = $"/{_vkb.name}/";
                _actShoot = new InputAction("OM_Shoot", InputActionType.Button, prefix + "f9");
                _actIntake = new InputAction("OM_Intake", InputActionType.Button, prefix + "f10");
                _actManual = new InputAction("OM_Manual", InputActionType.Button, prefix + "f11");
                _actPass = new InputAction("OM_Pass", InputActionType.Button, prefix + "f12");
                _actShoot.Enable();
                _actIntake.Enable();
                _actManual.Enable();
                _actPass.Enable();

                var actionField = typeof(MoSimInput).GetField("action", BindingFlags.Instance | BindingFlags.NonPublic);
                actionField.SetValue(_robot.OuttakeAction, _actShoot);
                actionField.SetValue(_robot.IntakeAction, _actIntake);
                actionField.SetValue(_robot.ManualShoot, _actManual);
                actionField.SetValue(_robot.AutoPass, _actPass);
            }

            private void SetKeys(bool shoot, bool intake)
            {
                _holdShoot = shoot;
                _holdIntake = intake;
                if (_vkb == null) return;
                var keys = new List<Key>();
                if (shoot) keys.Add(Key.F9);
                if (intake) keys.Add(Key.F10);
                InputSystem.QueueStateEvent(_vkb, new KeyboardState(keys.ToArray()));
                InputSystem.Update();
            }

            private void PumpKeys()
            {
                if (_vkb == null) return;
                bool ok = _actShoot != null && _actShoot.IsPressed() == _holdShoot &&
                          _actIntake != null && _actIntake.IsPressed() == _holdIntake;
                if (!ok) SetKeys(_holdShoot, _holdIntake);
            }

            // test modes that must not overwrite the map fit file
            private static readonly HashSet<string> NoFitModes = new HashSet<string>
            { "verify", "passverify", "hopperverify", "hopperfill", "hoppertest", "bps", "jamseed", "ramptest", "disabletest", "jointaudio", "climbtest", "hoodtest", "speedtest", "probe", "handoff", "study" };

            private void SaveProgress()
            {
                Directory.CreateDirectory("Logs");
                File.WriteAllText(LogPath, _log.ToString());
                if (_mode == "passmap")
                    File.WriteAllText(PassFitPath, JsonUtility.ToJson(_fit, true));
                else if (!NoFitModes.Contains(_mode))
                    File.WriteAllText(FitPath, JsonUtility.ToJson(_fit, true));
            }

            private void Finish()
            {
                _fit.done = true;
                if (!string.IsNullOrEmpty(_fit.error)) _log.AppendLine("ERROR: " + _fit.error);
                SaveProgress();
                Time.timeScale = 1f;
                StatusSummary = string.IsNullOrEmpty(_fit.error)
                    ? $"DONE: {_fit.points.Count} distance(s) mapped. Exit Play mode, then Tools > Obsidian Shot Mapper > Apply Fitted Map To Prefab."
                    : "ERROR: " + _fit.error;
                Debug.Log("[ObsidianShotMapper] " + StatusSummary + "\n" + _log);
            }

            /// <summary>
            /// Launch speed (m/s) that lands a ball launched at <paramref name="pitchDeg"/> on a point
            /// <paramref name="horiz"/> m away and <paramref name="rise"/> m higher, ignoring drag. NaN when the
            /// angle is too flat to get there at any speed.
            /// </summary>
            private static float RequiredSpeed(float horiz, float rise, float pitchDeg)
            {
                if (float.IsNaN(pitchDeg) || float.IsNaN(rise) || horiz <= 0.01f) return float.NaN;
                float th = pitchDeg * Mathf.Deg2Rad;
                float c = Mathf.Cos(th);
                float denom = 2f * c * c * (horiz * Mathf.Tan(th) - rise);
                if (denom <= 1e-4f) return float.NaN;
                return Mathf.Sqrt(Physics.gravity.magnitude * horiz * horiz / denom);
            }

            private static string F(float v) => float.IsNaN(v) ? "-" : v.ToString("+0.00;-0.00;0.00");
        }

        private static string Fmt(Vector3 v) => $"({v.x:F3}, {v.y:F3}, {v.z:F3})";
    }
}
