using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MoSimLib;
using RobotFramework;
using RobotFramework.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoSim.EditorTools
{
    /// <summary>
    /// Arkansas Modpack setup:
    /// - Adds 8 preload fuel to Bomb Squad (16). The positions come from a physics drop in a preview scene (robot
    ///   frozen, interaction rollers given solid stand-ins, intake stowed as it is right after spawn), so each fuel
    ///   rests where it would settle in the hopper and nothing starts overlapping the robot.
    /// - Stows Bomb Squad's and Breakaway's intakes in the robot prefabs themselves (intakePrefabAngle records the
    ///   pose for the robot script; Breakaway's pivot plates turn with its arm) and gives the main-menu and
    ///   spawn-select models the same pose.
    /// - Repairs Bomb Squad's SpawnSelect prefab to match the working base-game spawn prefabs (root tag BlueRobot,
    ///   Robot layer, root Rigidbody, SpawnpointSelectionSettings with the bumper meshes, Bumpers-tagged bumper
    ///   colliders, a floor plate to stand on) and points BombSquad.asset at it.
    /// Results are logged to the Console and written to Temp/ArkansasPreloads.log (in the project folder).
    /// </summary>
    internal static class ArkansasPreloadsAndSpawnSelect
    {
        private const string ModDir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/";
        private const string FuelPath = "Assets/Prefabs/Games/Rebuilt/Fuel.prefab";
        private const string ReportPath = "Temp/ArkansasPreloads.log";

        private const string BombSquadPrefab = ModDir + "BombSquad/BombSquad.prefab";
        private const string BombSquadMetadata = ModDir + "BombSquad/BombSquad.asset";
        private const string BombSquadSpawn = ModDir + "BombSquad/BombSquadSpawnSelect.prefab";
        private const string BombSquadSpawnTypo = ModDir + "BombSquad/BombSquadSpawnSlection.prefab";
        private const string BombSquadMainMenu = ModDir + "BombSquad/BombSquadMainMenu.prefab";
        private const string BreakawayPrefab = ModDir + "Breakaway/Breakaway.prefab";
        private const string BreakawayMainMenu = ModDir + "Breakaway/BreakawayMainMenu.prefab";
        private const string BreakawaySpawn = ModDir + "Breakaway/BreakawaySpawnSelect.prefab";

        private const int PreloadCount = 8;
        private const float FuelRadius = 0.075f;
        private const float Dt = 0.01f;

        private readonly struct PreloadTarget
        {
            public readonly string PrefabPath;
            public readonly string FloorRollersField;   // RollerGroup field on the robot script that forms the hopper floor
            // Pose of the intake while the preloads are dropped in: the pose it has right after spawn. Bomb Squad
            // and Breakaway both turn the arm to stowed on the first physics step (startIntakeStowed), so the fuel
            // must clear the stowed arm: a solid collider teleported into a fuel would launch it.
            public readonly bool StowIntakeForDrop;
            // How far (0..1 of the squish depth) fuel may start inside the soft zone of the rollers on the intake
            // arm. The soft zone is a spring (stiffness x depth), not a solid, so a little overlap only presses the
            // fuel onto the hopper floor; solid parts of the arm are never overlapped.
            public readonly float ArmRollerSquish;
            // Optional RollerGroup field the fuel should be staged next to (drop spots nearest it are tried first).
            public readonly string NearRollersField;

            public PreloadTarget(string prefabPath, string floorRollersField, bool stowIntakeForDrop,
                float armRollerSquish = 0f, string nearRollersField = null)
            {
                PrefabPath = prefabPath;
                FloorRollersField = floorRollersField;
                StowIntakeForDrop = stowIntakeForDrop;
                ArmRollerSquish = armRollerSquish;
                NearRollersField = nearRollersField;
            }
        }

        private static readonly PreloadTarget[] PreloadTargets =
        {
            // staged at the kicker rollers (shooter throat), clear of the intake folded inside the frame
            new PreloadTarget(BombSquadPrefab, "rollerBed", stowIntakeForDrop: true, armRollerSquish: 1f, nearRollersField: "kicker"),
            // Breakaway (3937) has no preloads: it folds its intake back over the retracted hopper at spawn, which
            // leaves room for only 2 fuel below trench height. To try it again, add:
            // new PreloadTarget(ModDir + "Breakaway/Breakaway.prefab", "hopperRollers", stowIntakeForDrop: true),
        };

        private const float HopperWallMargin = 0.06f;   // drop spots may sit this far outside the floor rollers
        private const float HopperDepth = 0.5f;          // diagnostics: height of the volume above the floor rollers
        private const float MaxFuelTop = 0.55f;          // m above the wheels' contact; under the 22.25" trench
        private const float GridStep = 0.04f;            // drop-spot spacing (spots that overlap placed fuel are skipped)

        [MenuItem("Tools/Modding/Arkansas/Add Preloads (16)")]
        private static void AddPreloadsMenu() => RunAndReport(AddPreloads);

        [MenuItem("Tools/Modding/Arkansas/Fix Bomb Squad SpawnSelect")]
        private static void FixSpawnMenu() => RunAndReport(FixBombSquadSpawnSelect);

        [MenuItem("Tools/Modding/Arkansas/Diagnose Hopper Colliders (no save)")]
        private static void DiagnoseMenu() => RunAndReport(sb =>
        {
            foreach (var target in PreloadTargets)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(target.PrefabPath);
                foreach (bool stowed in new[] { false, true })
                {
                    Scene scene = EditorSceneManager.NewPreviewScene();
                    try
                    {
                        GameObject robot = SpawnUnpacked(prefab, scene);
                        var so = new SerializedObject(FindComponentWithProperty(robot, "preloads"));
                        sb.AppendLine($"== {prefab.name}, intake {(stowed ? "stowed" : "as posed in the prefab")}");
                        if (stowed) sb.AppendLine("   " + StowIntake(so, out _));
                        AddRollerColliders(robot);
                        Physics.SyncTransforms();
                        Bounds floor = FloorBounds(so, target.FloorRollersField);
                        var volume = new Bounds(
                            new Vector3(floor.center.x, floor.max.y + HopperDepth * 0.5f, floor.center.z),
                            new Vector3(floor.size.x + 2f * HopperWallMargin, HopperDepth, floor.size.z + 2f * HopperWallMargin));
                        sb.AppendLine($"   hopper volume center {F(volume.center)} size {F(volume.size)}");
                        foreach (var c in robot.GetComponentsInChildren<Collider>(true))
                        {
                            if (c.isTrigger || !c.enabled || c.name == "Preload Sim Roller") continue;
                            if (!c.bounds.Intersects(volume)) continue;
                            sb.AppendLine($"   {c.GetType().Name,-15} {RelativePath(robot.transform, c.transform)}  center {F(c.bounds.center)} size {F(c.bounds.size)} layer {LayerMask.LayerToName(c.gameObject.layer)}");
                        }
                    }
                    finally
                    {
                        EditorSceneManager.ClosePreviewScene(scene);
                    }
                }
            }
        });

        [MenuItem("Tools/Modding/Arkansas/Stow Bomb Squad Intake (all models)")]
        private static void StowBombSquadMenu() => RunAndReport(sb => StowModelIntakes(BombSquadPrefab, new[] { BombSquadMainMenu, BombSquadSpawn }, sb));

        [MenuItem("Tools/Modding/Arkansas/Stow Breakaway Intake (all models)")]
        private static void StowBreakawayMenu() => RunAndReport(sb => StowModelIntakes(BreakawayPrefab, new[] { BreakawayMainMenu, BreakawaySpawn }, sb));

        [MenuItem("Tools/Modding/Arkansas/Fix Intake Nets (16 & 3937)")]
        private static void FixNetsMenu() => RunAndReport(sb =>
        {
            SetUpIntakeNets(BombSquadPrefab, new[] { BombSquadPrefab, BombSquadMainMenu, BombSquadSpawn }, sb);
            sb.AppendLine();
            SetUpIntakeNets(BreakawayPrefab, new[] { BreakawayPrefab, BreakawayMainMenu, BreakawaySpawn }, sb);
        });

        [MenuItem("Tools/Modding/Arkansas/Register Breakaway Fuel As Preloads")]
        private static void RegisterBreakawayPreloadsMenu() => RunAndReport(sb => RegisterLoosePreloads(BreakawayPrefab, sb));

        /// <summary>
        /// Fuel placed in a robot prefab by hand only becomes a preload when it is in the robot script's preloads
        /// list: RebuiltSpawnInitializer then hands it to the field at spawn. Fuel left under a Robot-layer object
        /// instead thinks the robot is carrying it and throws every frame (no gamePieceData). This moves every Fuel
        /// instance in the prefab under a Preloads object and fills the list, keeping at most 8 (the game's limit);
        /// extras are removed from the closest-together pair first.
        /// </summary>
        private static void RegisterLoosePreloads(string prefabPath, StringBuilder sb)
        {
            sb.AppendLine($"== {Path.GetFileNameWithoutExtension(prefabPath)}: fuel registered as preloads");
            var fuel = AssetDatabase.LoadAssetAtPath<GameObject>(FuelPath);
            if (fuel == null) throw new FileNotFoundException("Missing fuel prefab: " + FuelPath);

            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                Component script = FindComponentWithProperty(root, "preloads");
                if (script == null) throw new InvalidOperationException("Robot script has no preloads list.");

                var pieces = root.GetComponentsInChildren<Transform>(true)
                    .Select(t => t.gameObject)
                    .Where(g => PrefabUtility.GetNearestPrefabInstanceRoot(g) == g &&
                                PrefabUtility.GetCorrespondingObjectFromOriginalSource(g) == fuel)
                    .ToList();
                sb.AppendLine($"   fuel instances found: {pieces.Count}");
                foreach (var p in pieces)
                    sb.AppendLine($"     {RelativePath(root.transform, p.transform)} at {F(root.transform.InverseTransformPoint(p.transform.position))}");

                while (pieces.Count > PreloadCount)
                {
                    // drop one of the closest pair (the later one in the hierarchy)
                    float best = float.PositiveInfinity;
                    int drop = pieces.Count - 1;
                    for (int i = 0; i < pieces.Count; i++)
                    for (int j = i + 1; j < pieces.Count; j++)
                    {
                        float d = Vector3.Distance(pieces[i].transform.position, pieces[j].transform.position);
                        if (d < best)
                        {
                            best = d;
                            drop = j;
                        }
                    }
                    var gone = pieces[drop];
                    sb.AppendLine($"   removed {gone.name} at {F(root.transform.InverseTransformPoint(gone.transform.position))} " +
                                  $"({best:F3} m from its neighbour; the limit is {PreloadCount})");
                    pieces.RemoveAt(drop);
                    Object.DestroyImmediate(gone);
                }

                Transform holder = root.transform.Find("Preloads");
                if (holder == null)
                {
                    holder = new GameObject("Preloads") { layer = root.layer }.transform;
                    holder.SetParent(root.transform, false);
                }
                foreach (var p in pieces)
                {
                    p.transform.SetParent(holder, true);
                    p.name = "Fuel";
                }

                var so = new SerializedObject(script);
                var list = so.FindProperty("preloads");
                list.arraySize = pieces.Count;
                for (int i = 0; i < pieces.Count; i++) list.GetArrayElementAtIndex(i).objectReferenceValue = pieces[i];
                so.ApplyModifiedPropertiesWithoutUndo();

                if (PrefabUtility.SaveAsPrefabAsset(root, prefabPath) == null)
                    throw new InvalidOperationException("Failed to save " + prefabPath);
                sb.AppendLine($"   {pieces.Count} fuel moved under Preloads and set in the preloads list");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>Runs a step by name; used by <see cref="ArkansasToolRequests"/> (a request file in Temp/).</summary>
        internal static void RunRequest(string action)
        {
            switch (action)
            {
                case "register-breakaway-preloads": RegisterBreakawayPreloadsMenu(); break;
                case "fix-nets": FixNetsMenu(); break;
                case "stow-breakaway": StowBreakawayMenu(); break;
                case "stow-bombsquad": StowBombSquadMenu(); break;
                case "add-preloads": AddPreloadsMenu(); break;
                case "fix-spawn": FixSpawnMenu(); break;
                case "run-all": RunAllMenu(); break;
                default: Debug.LogWarning($"[ArkansasPreloadsAndSpawnSelect] unknown request '{action}'"); break;
            }
        }

        [MenuItem("Tools/Modding/Arkansas/Run All")]
        private static void RunAllMenu() => RunAndReport(sb =>
        {
            FixBombSquadSpawnSelect(sb);
            sb.AppendLine();
            StowModelIntakes(BombSquadPrefab, new[] { BombSquadMainMenu, BombSquadSpawn }, sb);
            sb.AppendLine();
            StowModelIntakes(BreakawayPrefab, new[] { BreakawayMainMenu, BreakawaySpawn }, sb);
            sb.AppendLine();
            SetUpIntakeNets(BombSquadPrefab, new[] { BombSquadPrefab, BombSquadMainMenu, BombSquadSpawn }, sb);
            sb.AppendLine();
            SetUpIntakeNets(BreakawayPrefab, new[] { BreakawayPrefab, BreakawayMainMenu, BreakawaySpawn }, sb);
            sb.AppendLine();
            AddPreloads(sb);
        });

        /// <summary>
        /// Nets (NetSolver) take their rest shape from their pins' positions when they build. Where a net is pinned
        /// to the intake arm (or a part resting on it) and the prefab holds the arm stowed, this adds an
        /// IntakeNetRestPose to the net so it builds in the deployed pose it was authored in.
        /// </summary>
        private static void SetUpIntakeNets(string robotPath, string[] modelPaths, StringBuilder sb)
        {
            sb.AppendLine($"== {Path.GetFileNameWithoutExtension(robotPath)} intake nets");
            var robotPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(robotPath);
            if (robotPrefab == null) throw new FileNotFoundException("Missing " + robotPath);
            Type restPoseType = TypeCache.GetTypesDerivedFrom<MonoBehaviour>().FirstOrDefault(t => t.Name == "IntakeNetRestPose");
            if (restPoseType == null) throw new InvalidOperationException("IntakeNetRestPose component not found (not compiled yet?).");

            // from the robot: arm path, its joint anchor, the turn back to the authored (deployed) pose, rider paths
            string armPath;
            Vector3 armPivot;
            float restAngle;
            var riderPaths = new List<string>();
            Scene scene = EditorSceneManager.NewPreviewScene();
            try
            {
                GameObject robot = SpawnUnpacked(robotPrefab, scene);
                Component script = FindComponentWithProperty(robot, "intakePrefabAngle");
                if (script == null) throw new InvalidOperationException($"{robotPrefab.name}: robot script has no intakePrefabAngle field.");
                var so = new SerializedObject(script);
                var joint = so.FindProperty("intakeJoint")?.objectReferenceValue as Component;
                if (joint == null) throw new InvalidOperationException($"{robotPrefab.name} has no intake joint assigned.");
                Transform arm = joint.transform;
                armPath = RelativePath(robot.transform, arm);
                var cj = arm.GetComponent<ConfigurableJoint>();
                armPivot = cj != null ? cj.anchor : Vector3.zero;
                restAngle = so.FindProperty("intakeDeployedAngle").floatValue - so.FindProperty("intakePrefabAngle").floatValue;
                riderPaths.AddRange(FindRiders(robot, so, arm).Select(r => RelativePath(robot.transform, r)));
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
            sb.AppendLine($"   arm '{armPath}', turn to the authored pose {restAngle:F0} deg, {riderPaths.Count} rider(s)");

            foreach (string prefabPath in modelPaths)
            {
                if (AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) == null)
                {
                    sb.AppendLine($"   {Path.GetFileName(prefabPath)}: not found, skipped");
                    continue;
                }
                GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
                try
                {
                    var nets = root.GetComponentsInChildren<NetSolver>(true);
                    if (nets.Length == 0)
                    {
                        sb.AppendLine($"   {Path.GetFileName(prefabPath)}: no nets");
                        continue;
                    }
                    Transform arm = FindByPathSuffix(root.transform, armPath);
                    if (arm == null)
                    {
                        sb.AppendLine($"   {Path.GetFileName(prefabPath)}: WARNING arm '{armPath}' not found, nets left as they are");
                        continue;
                    }
                    var riders = riderPaths.Select(p => FindByPathSuffix(root.transform, p)).Where(r => r != null).ToArray();

                    bool changed = false;
                    foreach (var group in nets.GroupBy(n => n.gameObject))
                    {
                        var pinned = new List<NetSolver>();
                        int onArm = 0;
                        foreach (var net in group)
                        {
                            int count = NetPins(net).Count(p => p != null && (p.IsChildOf(arm) || riders.Any(r => p.IsChildOf(r))));
                            if (count > 0) pinned.Add(net);
                            onArm += count;
                        }
                        if (pinned.Count == 0)
                        {
                            sb.AppendLine($"   {Path.GetFileName(prefabPath)}: net '{group.Key.name}' has no pins on the arm, left as it is");
                            continue;
                        }

                        var comp = group.Key.GetComponent(restPoseType);
                        if (comp == null) comp = group.Key.AddComponent(restPoseType);
                        var cso = new SerializedObject(comp);
                        var netsProp = cso.FindProperty("nets");
                        netsProp.arraySize = pinned.Count;
                        for (int i = 0; i < pinned.Count; i++) netsProp.GetArrayElementAtIndex(i).objectReferenceValue = pinned[i];
                        cso.FindProperty("arm").objectReferenceValue = arm;
                        cso.FindProperty("armPivot").vector3Value = armPivot;
                        cso.FindProperty("restAngle").floatValue = restAngle;
                        var ridersProp = cso.FindProperty("riders");
                        ridersProp.arraySize = riders.Length;
                        for (int i = 0; i < riders.Length; i++) ridersProp.GetArrayElementAtIndex(i).objectReferenceValue = riders[i];
                        cso.ApplyModifiedPropertiesWithoutUndo();
                        changed = true;
                        sb.AppendLine($"   {Path.GetFileName(prefabPath)}: net '{group.Key.name}' has {onArm} pin(s) on the arm -> IntakeNetRestPose set ({restAngle:F0} deg)");
                    }

                    if (changed && PrefabUtility.SaveAsPrefabAsset(root, prefabPath) == null)
                        throw new InvalidOperationException("Failed to save " + prefabPath);
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }
        }

        /// <summary>A net's four corners plus its custom anchor targets.</summary>
        private static IEnumerable<Transform> NetPins(NetSolver net)
        {
            yield return net.corner00;
            yield return net.corner10;
            yield return net.corner01;
            yield return net.corner11;
            if (net.customAnchors == null) yield break;
            foreach (var a in net.customAnchors) yield return a.targetTransform;
        }

        /// <summary>
        /// Stows the intake in the robot prefab itself (and records that pose in intakePrefabAngle, which the robot
        /// script sends its joint targets relative to), then gives the main-menu and spawn-select models the same
        /// pose so all three match. Parts that rest on the arm without being its children (Breakaway's pivot
        /// plates, named in pivotPlateNames) are turned with it.
        /// </summary>
        private static void StowModelIntakes(string robotPath, string[] modelPaths, StringBuilder sb)
        {
            sb.AppendLine($"== {Path.GetFileNameWithoutExtension(robotPath)} intake stowed in all models");
            StowIntakeInRobotPrefab(robotPath, sb);
            var robotPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(robotPath);
            if (robotPrefab == null) throw new FileNotFoundException("Missing " + robotPath);

            // local poses (by path) of the arm and its riders, read from the now-stowed robot prefab
            var poses = new List<(string path, Vector3 pos, Quaternion rot)>();
            Scene scene = EditorSceneManager.NewPreviewScene();
            try
            {
                GameObject robot = SpawnUnpacked(robotPrefab, scene);
                Component script = FindComponentWithProperty(robot, "intakePrefabAngle");
                if (script == null) throw new InvalidOperationException($"{robotPrefab.name}: robot script has no intakePrefabAngle field.");
                var so = new SerializedObject(script);
                sb.AppendLine("   " + StowIntake(so, out Transform arm));
                if (arm == null) throw new InvalidOperationException($"{robotPrefab.name} has no intake joint assigned.");
                foreach (Transform t in new[] { arm }.Concat(FindRiders(robot, so, arm)))
                    poses.Add((RelativePath(robot.transform, t), t.localPosition, t.localRotation));
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }

            foreach (string prefabPath in modelPaths)
            {
                if (AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) == null)
                {
                    sb.AppendLine($"   {Path.GetFileName(prefabPath)}: not found, skipped");
                    continue;
                }
                GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
                try
                {
                    int set = 0, already = 0;
                    var missing = new List<string>();
                    foreach (var (path, pos, rot) in poses)
                    {
                        // models may nest the robot one level deeper (e.g. BreakawayMainMenu/Breakaway/Intake Arm)
                        Transform t = FindByPathSuffix(root.transform, path);
                        if (t == null)
                        {
                            missing.Add(path);
                            continue;
                        }
                        if ((t.localPosition - pos).sqrMagnitude < 1e-8f && Quaternion.Angle(t.localRotation, rot) < 0.01f) already++;
                        else set++;
                        t.localPosition = pos;
                        t.localRotation = rot;
                    }
                    if (missing.Count == poses.Count)
                        throw new InvalidOperationException($"Intake '{poses[0].path}' not found in {prefabPath}.");
                    if (PrefabUtility.SaveAsPrefabAsset(root, prefabPath) == null)
                        throw new InvalidOperationException("Failed to save " + prefabPath);
                    sb.AppendLine($"   {Path.GetFileName(prefabPath)}: {set} part(s) set to the stowed pose, {already} already there" +
                                  (missing.Count > 0 ? $"; NOT FOUND: {string.Join(", ", missing)}" : ""));
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }
        }

        /// <summary>Parts named in the robot script's pivotPlateNames that rest on the arm but are not its children.</summary>
        private static List<Transform> FindRiders(GameObject root, SerializedObject script, Transform arm)
        {
            var riders = new List<Transform>();
            var namesProp = script.FindProperty("pivotPlateNames");
            if (namesProp == null || !namesProp.isArray || arm == null) return riders;
            var names = new HashSet<string>();
            for (int i = 0; i < namesProp.arraySize; i++) names.Add(namesProp.GetArrayElementAtIndex(i).stringValue);
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (names.Contains(t.name) && t.parent != null && !t.IsChildOf(arm)) riders.Add(t);
            return riders;
        }

        private static void RunAndReport(Action<StringBuilder> action)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[ArkansasPreloadsAndSpawnSelect] {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            bool ok = true;
            try
            {
                action(sb);
                AssetDatabase.SaveAssets();
            }
            catch (Exception e)
            {
                ok = false;
                sb.AppendLine("FAILED: " + e);
            }

            sb.AppendLine(ok ? "DONE" : "STOPPED WITH AN ERROR");
            string report = sb.ToString();
            try
            {
                File.WriteAllText(ReportPath, report);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Could not write " + ReportPath + ": " + e.Message);
            }

            if (ok) Debug.Log(report);
            else Debug.LogError(report);
        }

        // ---------------------------------------------------------------- preloads

        private static void AddPreloads(StringBuilder sb)
        {
            var fuel = AssetDatabase.LoadAssetAtPath<GameObject>(FuelPath);
            if (fuel == null) throw new FileNotFoundException("Missing fuel prefab: " + FuelPath);

            var failed = new List<string>();
            foreach (var target in PreloadTargets)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(target.PrefabPath);
                if (prefab == null) throw new FileNotFoundException("Missing robot prefab: " + target.PrefabPath);

                sb.AppendLine($"== Preloads: {prefab.name}");
                try
                {
                    List<Vector3> positions = SimulatePreloads(prefab, fuel, target, sb);
                    ApplyPreloads(target.PrefabPath, fuel, positions);
                    sb.AppendLine($"   saved {positions.Count} preload fuel to {target.PrefabPath}");
                }
                catch (InvalidOperationException e)
                {
                    // one robot not fitting should not stop the other; nothing is saved for this one
                    failed.Add(prefab.name);
                    sb.AppendLine($"   NOT SAVED: {e.Message}");
                }
            }
            if (failed.Count > 0) throw new InvalidOperationException("Preloads not saved for: " + string.Join(", ", failed));
        }

        /// <summary>Drops fuel into the frozen robot one at a time and returns the settled root-local positions.</summary>
        private static List<Vector3> SimulatePreloads(GameObject prefab, GameObject fuel, PreloadTarget target, StringBuilder sb)
        {
            Scene scene = EditorSceneManager.NewPreviewScene();
            try
            {
                GameObject robot = SpawnUnpacked(prefab, scene);

                // start from an empty hopper on a re-run
                var oldPreloads = robot.transform.Find("Preloads");
                if (oldPreloads != null) Object.DestroyImmediate(oldPreloads.gameObject);

                foreach (var rb in robot.GetComponentsInChildren<Rigidbody>(true))
                {
                    rb.isKinematic = true;
                }

                Component script = FindComponentWithProperty(robot, "preloads");
                if (script == null)
                    throw new InvalidOperationException($"{prefab.name} has no script with a 'preloads' list (RebuiltRobotBase).");
                var so = new SerializedObject(script);

                Bounds frame = FrameBounds(robot);
                Transform arm = null;
                sb.AppendLine("   " + (target.StowIntakeForDrop ? StowIntake(so, out arm) : "intake: left in the prefab (deployed) pose, as at spawn"));
                sb.AppendLine($"   interaction rollers given solid stand-in colliders: {AddRollerColliders(robot, arm, target.ArmRollerSquish)}" +
                              (arm != null && target.ArmRollerSquish > 0f ? $" (intake-arm rollers at {target.ArmRollerSquish:P0} of their squish depth)" : ""));
                Physics.SyncTransforms();

                Bounds floor = FloorBounds(so, target.FloorRollersField);
                float topLimit = LowestPoint(robot) + MaxFuelTop;
                sb.AppendLine($"   hopper floor ({target.FloorRollersField}): center {F(floor.center)} size {F(floor.size)}");
                sb.AppendLine($"   frame (root box collider): center {F(frame.center)} size {F(frame.size)}");
                sb.AppendLine($"   fuel tops kept below y {topLimit:F3} ({MaxFuelTop} m above the wheels)");

                // region the fuel may rest in, and the point drop spots are ordered by
                Bounds region = floor;
                Vector3 focus = floor.center;
                Bounds near = default;
                bool hasNear = !string.IsNullOrEmpty(target.NearRollersField);
                if (hasNear)
                {
                    near = FloorBounds(so, target.NearRollersField);
                    // reach back (or forward) to the staging rollers, but stay between the hopper walls (floor width)
                    float zMin = Mathf.Min(floor.min.z, near.min.z), zMax = Mathf.Max(floor.max.z, near.max.z);
                    region = new Bounds(new Vector3(floor.center.x, floor.center.y, (zMin + zMax) * 0.5f),
                                        new Vector3(floor.size.x, floor.size.y, zMax - zMin));
                    focus = near.center;
                    sb.AppendLine($"   staging next to {target.NearRollersField}: center {F(near.center)} size {F(near.size)}");
                }

                PhysicsScene physics = scene.GetPhysicsScene();
                int mask = FuelCollisionMask(fuel);
                var hits = new Collider[32];
                var placed = new List<Rigidbody>();
                int tried = 0, blocked = 0, fellOut = 0;
                var blockers = new Dictionary<string, int>();

                var detail = new StringBuilder();
                foreach (Vector3 candidate in DropCandidates(region, floor.max.y, topLimit, focus, hasNear))
                {
                    if (placed.Count >= PreloadCount) break;
                    tried++;
                    Physics.SyncTransforms();
                    int hitCount = physics.OverlapSphere(candidate, FuelRadius + 0.003f, hits, mask, QueryTriggerInteraction.Ignore);
                    if (hitCount > 0)
                    {
                        blocked++;
                        string key = RelativePath(robot.transform, hits[0].transform);
                        blockers[key] = blockers.TryGetValue(key, out int n) ? n + 1 : 1;
                        continue;
                    }

                    var piece = (GameObject)PrefabUtility.InstantiatePrefab(fuel, scene);
                    piece.transform.SetPositionAndRotation(candidate, Quaternion.identity);
                    var body = piece.GetComponentInChildren<Rigidbody>();
                    if (body == null) throw new InvalidOperationException("Fuel prefab has no Rigidbody.");
                    body.velocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                    placed.Add(body);

                    Settle(physics, 1.0f);
                    if (!InHopper(body.position, region, frame, topLimit))
                    {
                        fellOut++;
                        detail.AppendLine($"     spot {F(candidate)} rolled out to {F(body.position)}");
                        placed.Remove(body);
                        Object.DestroyImmediate(piece);
                        Settle(physics, 0.3f);
                    }
                    else
                    {
                        detail.AppendLine($"     spot {F(candidate)} kept, resting at {F(body.position)}");
                    }
                }

                sb.AppendLine($"   drop spots tried {tried}, blocked by the robot or other fuel {blocked}, rolled out {fellOut}");
                foreach (var b in blockers.OrderByDescending(b => b.Value).Take(6))
                    sb.AppendLine($"     blocked {b.Value}x by {b.Key}");
                sb.Append(detail);
                if (placed.Count < PreloadCount)
                    throw new InvalidOperationException($"{prefab.name}: only {placed.Count} fuel stayed in the hopper (need {PreloadCount}).");

                Settle(physics, 3.0f);

                var result = new List<Vector3>();
                float maxSpeed = 0f;
                foreach (var body in placed)
                {
                    if (!InHopper(body.position, region, frame, topLimit))
                        throw new InvalidOperationException($"{prefab.name}: a fuel left the hopper while settling ({F(body.position)}).");
                    maxSpeed = Mathf.Max(maxSpeed, body.velocity.magnitude);
                    // 2 mm up so nothing starts in contact-offset penetration
                    result.Add(robot.transform.InverseTransformPoint(body.position) + Vector3.up * 0.002f);
                }

                sb.AppendLine($"   settled: max fuel speed at the end {maxSpeed:F3} m/s");
                for (int i = 0; i < result.Count; i++)
                {
                    string gap = hasNear ? $"  ({Vector3.Distance(near.ClosestPoint(result[i]), result[i]) - FuelRadius:F3} m from the {target.NearRollersField} rollers' bounds)" : "";
                    sb.AppendLine($"   fuel {i + 1}: {F(result[i])}{gap}");
                }
                return result;
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        private static void ApplyPreloads(string prefabPath, GameObject fuel, List<Vector3> localPositions)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                var existing = root.transform.Find("Preloads");
                if (existing != null)
                {
                    foreach (Transform child in existing)
                    {
                        if (PrefabUtility.GetCorrespondingObjectFromOriginalSource(child.gameObject) != fuel)
                            throw new InvalidOperationException(
                                $"{root.name}/Preloads holds '{child.name}', which is not a Fuel prefab instance. Not replacing it.");
                    }
                    Object.DestroyImmediate(existing.gameObject);
                }

                var holder = new GameObject("Preloads") { layer = root.layer };
                holder.transform.SetParent(root.transform, false);

                var pieces = new List<GameObject>();
                foreach (Vector3 local in localPositions)
                {
                    var piece = (GameObject)PrefabUtility.InstantiatePrefab(fuel, holder.transform);
                    piece.name = "Fuel";
                    piece.transform.SetPositionAndRotation(root.transform.TransformPoint(local), root.transform.rotation);
                    pieces.Add(piece);
                }

                Component script = FindComponentWithProperty(root, "preloads");
                var so = new SerializedObject(script);
                var list = so.FindProperty("preloads");
                list.arraySize = pieces.Count;
                for (int i = 0; i < pieces.Count; i++) list.GetArrayElementAtIndex(i).objectReferenceValue = pieces[i];
                so.ApplyModifiedPropertiesWithoutUndo();

                if (PrefabUtility.SaveAsPrefabAsset(root, prefabPath) == null)
                    throw new InvalidOperationException("Failed to save " + prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        /// <summary>
        /// A fine grid of spots over the hopper floor, lowest first (starting just above the roller tops), then
        /// centre outwards. Spots that overlap the robot or fuel already placed are skipped by the caller.
        /// </summary>
        private static IEnumerable<Vector3> DropCandidates(Bounds region, float floorTop, float topLimit, Vector3 focus, bool nearestFirst)
        {
            float inset = FuelRadius + 0.005f - HopperWallMargin;
            List<float> xs = Axis(region.min.x + inset, region.max.x - inset, region.center.x, GridStep);
            List<float> zs = Axis(region.min.z + inset, region.max.z - inset, region.center.z, GridStep);
            var ys = new List<float>();
            for (float y = floorTop + FuelRadius + 0.002f; y + FuelRadius <= topLimit; y += 0.03f) ys.Add(y);

            var spots = xs.SelectMany(x => zs.SelectMany(z => ys.Select(y => new Vector3(x, y, z))));
            // staging: closest to the focus rollers first; otherwise lowest layer first, centre outwards
            return nearestFirst
                ? spots.OrderBy(p => (p - focus).sqrMagnitude).ToList()
                : spots.OrderBy(p => p.y).ThenBy(p => (p.x - focus.x) * (p.x - focus.x) + (p.z - focus.z) * (p.z - focus.z)).ToList();
        }

        private static List<float> Axis(float min, float max, float center, float spacing)
        {
            if (max < min) return new List<float> { center };
            int n = Mathf.FloorToInt((max - min) / spacing) + 1;
            float start = center - (n - 1) * spacing * 0.5f;
            return Enumerable.Range(0, n).Select(i => start + i * spacing).ToList();
        }

        private static bool InHopper(Vector3 p, Bounds floor, Bounds frame, float topLimit)
        {
            // hopper walls sit just outside the floor rollers' ends; front/back can run a little further
            const float sideSlack = 0.05f, endSlack = 0.12f;
            bool overFloor = p.x > floor.min.x - sideSlack && p.x < floor.max.x + sideSlack &&
                             p.z > floor.min.z - endSlack && p.z < floor.max.z + endSlack;
            bool inFrame = p.x > frame.min.x && p.x < frame.max.x && p.z > frame.min.z && p.z < frame.max.z;
            return overFloor && inFrame && p.y > floor.min.y - 0.03f && p.y + FuelRadius <= topLimit;
        }

        private static void Settle(PhysicsScene physics, float seconds)
        {
            int steps = Mathf.CeilToInt(seconds / Dt);
            for (int i = 0; i < steps; i++) physics.Simulate(Dt);
        }

        /// <summary>
        /// InteractionRollers build their colliders in Start(), so in the Editor they have none and fuel would fall
        /// straight through a roller bed. Give each one a solid stand-in at its outer (uncompressed) surface on the
        /// Robot layer: fuel then rests where the roller's squish zone begins, so nothing starts compressed.
        /// </summary>
        private static int AddRollerColliders(GameObject robot, Transform softUnder = null, float softSquish = 0f)
        {
            int robotLayer = LayerMask.NameToLayer("Robot");
            int count = 0;
            foreach (var roller in robot.GetComponentsInChildren<InteractionRoller>(true))
            {
                var stand = new GameObject("Preload Sim Roller") { layer = robotLayer };
                stand.transform.SetParent(roller.transform, false);
                Vector3 s = roller.transform.lossyScale;   // rollers run at world scale 1 in play mode
                stand.transform.localScale = new Vector3(1f / s.x, 1f / s.y, 1f / s.z);
                bool soft = softUnder != null && softSquish > 0f && roller.transform.IsChildOf(softUnder);
                if (roller.EditorUsesBeltMode)
                {
                    var box = stand.AddComponent<BoxCollider>();
                    box.size = new Vector3(roller.EditorLength, roller.EditorRadius * 2f, roller.EditorBeltLength);
                }
                else
                {
                    var cap = stand.AddComponent<CapsuleCollider>();
                    cap.direction = 0;
                    cap.radius = soft
                        ? Mathf.Lerp(roller.EditorRadius, roller.EditorCoreRadius, Mathf.Clamp01(softSquish))
                        : roller.EditorRadius;
                    cap.height = Mathf.Max(roller.EditorLength, 2f * cap.radius);
                }
                count++;
            }
            return count;
        }

        private static int FuelCollisionMask(GameObject fuel)
        {
            var fuelLayers = fuel.GetComponentsInChildren<Collider>(true)
                .Where(c => !c.isTrigger).Select(c => c.gameObject.layer).Distinct().ToArray();
            int mask = 0;
            for (int layer = 0; layer < 32; layer++)
            {
                if (fuelLayers.Any(f => !Physics.GetIgnoreLayerCollision(f, layer))) mask |= 1 << layer;
            }
            return mask;
        }

        private static Bounds FloorBounds(SerializedObject robotScript, string field)
        {
            var group = robotScript.FindProperty(field)?.objectReferenceValue as Component;
            if (group == null) throw new InvalidOperationException($"Robot script field '{field}' is not assigned.");

            var rollers = new SerializedObject(group).FindProperty("rollers");
            var objects = new List<GameObject>();
            for (int i = 0; rollers != null && i < rollers.arraySize; i++)
            {
                var element = rollers.GetArrayElementAtIndex(i);
                foreach (string name in new[] { "IntRoller", "GenRoller", "PvffController", "Flywheel" })
                {
                    var c = element.FindPropertyRelative(name)?.objectReferenceValue as Component;
                    if (c != null) objects.Add(c.gameObject);
                }
            }
            if (objects.Count == 0) throw new InvalidOperationException($"RollerGroup '{group.name}' ({field}) has no rollers.");

            Bounds? bounds = null;
            foreach (var go in objects)
            {
                if (go.GetComponentsInChildren<MeshFilter>(true).Length > 0) bounds = Grow(bounds, MeshBounds(go));
                foreach (var c in go.GetComponentsInChildren<Collider>(true))
                    if (!c.isTrigger && c.enabled) bounds = Grow(bounds, c.bounds);
            }
            if (bounds == null) throw new InvalidOperationException($"RollerGroup '{group.name}' has no meshes or colliders.");
            return bounds.Value;
        }

        // ---------------------------------------------------------------- spawn select

        private static void FixBombSquadSpawnSelect(StringBuilder sb)
        {
            sb.AppendLine("== Bomb Squad SpawnSelect");

            if (AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadSpawn) == null)
            {
                if (AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadSpawnTypo) == null)
                    throw new FileNotFoundException($"Neither {BombSquadSpawn} nor {BombSquadSpawnTypo} exists.");
                string error = AssetDatabase.MoveAsset(BombSquadSpawnTypo, BombSquadSpawn);
                if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException("Rename failed: " + error);
                sb.AppendLine($"   renamed {Path.GetFileName(BombSquadSpawnTypo)} -> {Path.GetFileName(BombSquadSpawn)} (GUID kept)");
            }

            // Read what the spawn copy needs from the real robot: bumper meshes, bumper material slot, frame box,
            // and the intake's stowed pose (computed on a frozen preview instance).
            var robotPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadPrefab);
            if (robotPrefab == null) throw new FileNotFoundException("Missing " + BombSquadPrefab);

            string[] bumperNames;
            int materialIndex;
            Bounds frame;
            string intakePath = null;
            Vector3 intakeLocalPos = default;
            Quaternion intakeLocalRot = default;

            Scene scene = EditorSceneManager.NewPreviewScene();
            try
            {
                GameObject robot = SpawnUnpacked(robotPrefab, scene);

                var robotBase = robot.GetComponent<RobotBase>();
                if (robotBase == null) throw new InvalidOperationException("BombSquad.prefab has no RobotBase.");
                var baseSo = new SerializedObject(robotBase);
                var meshes = baseSo.FindProperty("bumpers.bumperMeshes");
                var names = new List<string>();
                for (int i = 0; meshes != null && i < meshes.arraySize; i++)
                {
                    var r = meshes.GetArrayElementAtIndex(i).objectReferenceValue as MeshRenderer;
                    if (r != null) names.Add(r.gameObject.name);
                }
                bumperNames = names.ToArray();
                if (bumperNames.Length == 0) throw new InvalidOperationException("BombSquad.prefab has no bumper meshes assigned.");
                var matIndexProp = baseSo.FindProperty("bumpers.materialIndex");
                materialIndex = matIndexProp != null ? matIndexProp.intValue : 0;

                frame = FrameBounds(robot);

                sb.AppendLine("   " + StowIntake(baseSo, out Transform arm));
                if (arm != null)
                {
                    intakePath = RelativePath(robot.transform, arm);
                    intakeLocalPos = arm.localPosition;
                    intakeLocalRot = arm.localRotation;
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }

            GameObject spawn = PrefabUtility.LoadPrefabContents(BombSquadSpawn);
            try
            {
                spawn.tag = "BlueRobot";
                int robotLayer = LayerMask.NameToLayer("Robot");
                if (robotLayer < 0) throw new InvalidOperationException("No 'Robot' layer in this project.");
                foreach (var t in spawn.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = robotLayer;

                // intake folded inside the frame, as the robot starts a match
                if (intakePath != null)
                {
                    Transform arm = spawn.transform.Find(intakePath);
                    if (arm == null) arm = FindUniqueByName(spawn.transform, Path.GetFileName(intakePath));
                    if (arm != null)
                    {
                        arm.localPosition = intakeLocalPos;
                        arm.localRotation = intakeLocalRot;
                        sb.AppendLine($"   intake '{intakePath}' set to its stowed pose");
                    }
                    else
                    {
                        sb.AppendLine($"   WARNING: intake '{intakePath}' not found in the spawn prefab, left as is");
                    }
                }

                // bumpers: Bumpers tag + a box collider fitted to the mesh, like the working spawn prefabs
                var renderers = spawn.GetComponentsInChildren<MeshRenderer>(true);
                var bumpers = new List<MeshRenderer>();
                foreach (string name in bumperNames)
                {
                    var matches = renderers.Where(r => r.gameObject.name == name).ToArray();
                    if (matches.Length == 0) throw new InvalidOperationException($"Bumper mesh '{name}' not found in the spawn prefab.");
                    bumpers.AddRange(matches);
                }
                foreach (var mr in bumpers)
                {
                    mr.gameObject.tag = "Bumpers";
                    var box = GetOrAdd<BoxCollider>(mr.gameObject);
                    var filter = mr.GetComponent<MeshFilter>();
                    Mesh mesh = filter != null ? filter.sharedMesh : null;
                    if (mesh != null)
                    {
                        box.center = mesh.bounds.center;
                        box.size = mesh.bounds.size;
                    }
                }
                sb.AppendLine($"   bumpers: {string.Join(", ", bumpers.Select(b => b.name))} (material slot {materialIndex})");

                // floor plate at the bottom of the wheels so the robot stands at its real height
                float floorY = LowestPoint(spawn);
                Transform plateTransform = spawn.transform.Find("Spawn Floor Plate");
                GameObject plate = plateTransform != null ? plateTransform.gameObject : new GameObject("Spawn Floor Plate");
                plate.layer = robotLayer;
                plate.transform.SetParent(spawn.transform, false);
                plate.transform.localPosition = Vector3.zero;
                plate.transform.localRotation = Quaternion.identity;
                plate.transform.localScale = Vector3.one;
                var plateBox = GetOrAdd<BoxCollider>(plate);
                plateBox.center = new Vector3(frame.center.x, floorY + 0.005f, frame.center.z);
                plateBox.size = new Vector3(frame.size.x * 0.9f, 0.01f, frame.size.z * 0.9f);
                sb.AppendLine($"   floor plate at y {floorY:F3}, {plateBox.size.x:F2} x {plateBox.size.z:F2} m");

                var rb = GetOrAdd<Rigidbody>(spawn);
                rb.mass = 98f;
                rb.drag = 4f;
                rb.angularDrag = 5f;
                rb.useGravity = true;
                rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;

                var settings = GetOrAdd<SpawnpointSelectionSettings>(spawn);
                settings.bumperMeshes = bumpers.ToArray();
                settings.materialIndex = materialIndex;

                if (PrefabUtility.SaveAsPrefabAsset(spawn, BombSquadSpawn) == null)
                    throw new InvalidOperationException("Failed to save " + BombSquadSpawn);
                sb.AppendLine("   root: tag BlueRobot, Robot layer, Rigidbody 98 kg, SpawnpointSelectionSettings");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(spawn);
            }

            var metadata = AssetDatabase.LoadAssetAtPath<RobotMetadataSO>(BombSquadMetadata);
            if (metadata == null) throw new FileNotFoundException("Missing " + BombSquadMetadata);
            var metaSo = new SerializedObject(metadata);
            metaSo.FindProperty("mainRobot.spawnSelectionPrefab").objectReferenceValue =
                AssetDatabase.LoadAssetAtPath<GameObject>(BombSquadSpawn);
            metaSo.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(metadata);
            sb.AppendLine("   BombSquad.asset spawnSelectionPrefab -> " + Path.GetFileName(BombSquadSpawn));
        }

        /// <summary>
        /// Turns the intake arm in the robot prefab to intakeStowedAngle about its pivot and sets intakePrefabAngle
        /// to match, so the joint (which reads the prefab pose as 0) still gets the same deployed/stowed targets.
        /// Does nothing when the prefab is already stowed.
        /// </summary>
        private static void StowIntakeInRobotPrefab(string prefabPath, StringBuilder sb)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                Component script = FindComponentWithProperty(root, "intakePrefabAngle");
                if (script == null)
                    throw new InvalidOperationException($"{Path.GetFileName(prefabPath)}: the robot script has no intakePrefabAngle field.");
                var so = new SerializedObject(script);
                var armBefore = so.FindProperty("intakeJoint")?.objectReferenceValue as Component;
                if (armBefore == null) throw new InvalidOperationException("No intake joint assigned.");
                List<Transform> riders = FindRiders(root, so, armBefore.transform);

                // anything jointed to the arm would be left behind by a transform-only turn: report it
                var armBody = armBefore.GetComponent<Rigidbody>();
                var linked = root.GetComponentsInChildren<Joint>(true)
                    .Where(j => armBody != null && j.connectedBody == armBody && !j.transform.IsChildOf(armBefore.transform))
                    .Select(j => j.name).ToArray();
                if (linked.Length > 0) sb.AppendLine($"   WARNING: joints connected to the arm (not moved): {string.Join(", ", linked)}");

                string log = StowIntake(so, out Transform arm, riders);
                sb.AppendLine($"   {Path.GetFileName(prefabPath)}: {log}");

                so.Update();
                so.FindProperty("intakePrefabAngle").floatValue = so.FindProperty("intakeStowedAngle").floatValue;
                so.ApplyModifiedPropertiesWithoutUndo();
                if (PrefabUtility.SaveAsPrefabAsset(root, prefabPath) == null)
                    throw new InvalidOperationException("Failed to save " + prefabPath);
                sb.AppendLine($"   {Path.GetFileName(prefabPath)}: intakePrefabAngle = {so.FindProperty("intakePrefabAngle").floatValue:F0}");
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        // ---------------------------------------------------------------- shared helpers

        private static GameObject SpawnUnpacked(GameObject prefab, Scene scene)
        {
            var robot = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            PrefabUtility.UnpackPrefabInstance(robot, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            robot.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            return robot;
        }

        /// <summary>
        /// Turns the intake arm about its joint pivot to intakeStowedAngle (relative to intakeDeployedAngle, the CAD
        /// pose), the same way Breakaway stows its arm at spawn. Which way is "stowed" depends on the joint setup, so
        /// both directions are tried and the one that lifts the arm (folds it up into the frame) is kept.
        /// </summary>
        private static string StowIntake(SerializedObject script, out Transform arm, IList<Transform> riders = null)
        {
            arm = null;
            var joint = script.FindProperty("intakeJoint")?.objectReferenceValue as Component;
            var stowedProp = script.FindProperty("intakeStowedAngle");
            if (joint == null || stowedProp == null) return "intake: none found, left in the prefab pose";

            arm = joint.transform;
            // the angle the prefab holds the arm at: intakePrefabAngle where the script has it (Bomb Squad's prefab
            // is stowed), otherwise the CAD pose = intakeDeployedAngle
            var prefabAngleProp = script.FindProperty("intakePrefabAngle") ?? script.FindProperty("intakeDeployedAngle");
            float prefabAngle = prefabAngleProp != null ? prefabAngleProp.floatValue : 0f;
            float delta = stowedProp.floatValue - prefabAngle;
            if (Mathf.Abs(delta) < 0.01f) return $"intake '{arm.name}': already stowed in the prefab ({stowedProp.floatValue:F0} deg)";
            var cj = arm.GetComponent<ConfigurableJoint>();
            Vector3 anchor = cj != null ? cj.anchor : Vector3.zero;

            Vector3 startPos = arm.localPosition;
            Quaternion startRot = arm.localRotation;
            float startY = MeshBounds(arm.gameObject).center.y;

            float bestY = float.NegativeInfinity;
            float bestAngle = 0f;
            foreach (float angle in new[] { delta, -delta })
            {
                arm.localPosition = startPos;
                arm.localRotation = startRot;
                RotateAboutPivot(arm, angle, anchor);
                float y = MeshBounds(arm.gameObject).center.y;
                if (y > bestY)
                {
                    bestY = y;
                    bestAngle = angle;
                }
            }

            arm.localPosition = startPos;
            arm.localRotation = startRot;
            Vector3 pivot = arm.TransformPoint(anchor);
            Quaternion before = arm.rotation;
            RotateAboutPivot(arm, bestAngle, anchor);

            // parts resting on the arm (not its children) get the same turn about the same pivot
            Quaternion turn = arm.rotation * Quaternion.Inverse(before);
            int riderCount = 0;
            if (riders != null)
            {
                foreach (var r in riders)
                {
                    if (r == null) continue;
                    r.SetPositionAndRotation(pivot + turn * (r.position - pivot), turn * r.rotation);
                    riderCount++;
                }
            }
            return $"intake '{arm.name}': turned {bestAngle:F0} deg about its pivot to the stowed pose (arm centre y {startY:F2} -> {bestY:F2} m)" +
                   (riderCount > 0 ? $", {riderCount} pivot plate(s) turned with it" : "");
        }

        private static void RotateAboutPivot(Transform arm, float angle, Vector3 localAnchor)
        {
            if (arm.parent == null) return;
            Vector3 pivot = arm.TransformPoint(localAnchor);
            Quaternion newLocal = Quaternion.AngleAxis(angle, Vector3.right) * arm.localRotation;
            Quaternion newWorld = arm.parent.rotation * newLocal;
            Quaternion turn = newWorld * Quaternion.Inverse(arm.rotation);
            arm.SetPositionAndRotation(pivot + turn * (arm.position - pivot), newWorld);
        }

        private static Bounds FrameBounds(GameObject robot)
        {
            var box = robot.GetComponent<BoxCollider>();
            if (box != null)
            {
                Vector3 scale = robot.transform.lossyScale;
                return new Bounds(robot.transform.TransformPoint(box.center), Vector3.Scale(box.size, scale));
            }
            return MeshBounds(robot);
        }

        /// <summary>World bounds of every mesh under go, from the meshes and current transforms (never stale).</summary>
        private static Bounds MeshBounds(GameObject go)
        {
            Bounds? bounds = null;
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
            {
                Mesh mesh = mf.sharedMesh;
                if (mesh == null) continue;
                Bounds mb = mesh.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3(
                        (i & 1) == 0 ? mb.min.x : mb.max.x,
                        (i & 2) == 0 ? mb.min.y : mb.max.y,
                        (i & 4) == 0 ? mb.min.z : mb.max.z);
                    bounds = Grow(bounds, new Bounds(mf.transform.TransformPoint(corner), Vector3.zero));
                }
            }
            return bounds ?? new Bounds(go.transform.position, Vector3.zero);
        }

        /// <summary>Lowest mesh vertex under root, in root space (the bottom of the wheels).</summary>
        private static float LowestPoint(GameObject root)
        {
            Matrix4x4 toRoot = root.transform.worldToLocalMatrix;
            var boxMins = new List<(MeshFilter mf, Matrix4x4 m, float min)>();
            float lowestBox = float.PositiveInfinity;
            foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
            {
                Mesh mesh = mf.sharedMesh;
                if (mesh == null) continue;
                Matrix4x4 m = toRoot * mf.transform.localToWorldMatrix;
                Bounds mb = mesh.bounds;
                float min = float.PositiveInfinity;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3(
                        (i & 1) == 0 ? mb.min.x : mb.max.x,
                        (i & 2) == 0 ? mb.min.y : mb.max.y,
                        (i & 4) == 0 ? mb.min.z : mb.max.z);
                    min = Mathf.Min(min, m.MultiplyPoint3x4(corner).y);
                }
                boxMins.Add((mf, m, min));
                lowestBox = Mathf.Min(lowestBox, min);
            }
            if (float.IsInfinity(lowestBox)) return 0f;

            // box corners of a rotated round wheel dip below the tyre, so check real vertices near the bottom
            float lowest = float.PositiveInfinity;
            foreach (var (mf, m, min) in boxMins.Where(b => b.min < lowestBox + 0.05f))
            {
                try
                {
                    foreach (Vector3 v in mf.sharedMesh.vertices) lowest = Mathf.Min(lowest, m.MultiplyPoint3x4(v).y);
                }
                catch (Exception)
                {
                    lowest = Mathf.Min(lowest, min);
                }
            }
            return float.IsInfinity(lowest) ? lowestBox : lowest;
        }

        private static Bounds Grow(Bounds? bounds, Bounds add)
        {
            if (bounds == null) return add;
            var b = bounds.Value;
            b.Encapsulate(add);
            return b;
        }

        private static T GetOrAdd<T>(GameObject go) where T : Component
        {
            // GetComponent returns a fake-null object in the Editor, so no ?? here
            T existing = go.GetComponent<T>();
            return existing != null ? existing : go.AddComponent<T>();
        }

        private static Component FindComponentWithProperty(GameObject go, string property)
        {
            return go.GetComponents<MonoBehaviour>()
                .FirstOrDefault(c => c != null && new SerializedObject(c).FindProperty(property) != null);
        }

        /// <summary>
        /// The transform whose path below root is exactly path, or else ends with "/" + path; when several end
        /// with it, the shallowest one if it is the only one at that depth.
        /// </summary>
        private static Transform FindByPathSuffix(Transform root, string path)
        {
            Transform exact = root.Find(path);
            if (exact != null) return exact;
            var matches = root.GetComponentsInChildren<Transform>(true)
                .Select(t => (t, rel: RelativePath(root, t)))
                .Where(m => m.rel.EndsWith("/" + path, StringComparison.Ordinal))
                .OrderBy(m => m.rel.Count(c => c == '/'))
                .ToList();
            if (matches.Count == 0) return null;
            int depth = matches[0].rel.Count(c => c == '/');
            return matches.Count(m => m.rel.Count(c => c == '/') == depth) == 1 ? matches[0].t : null;
        }

        private static Transform FindUniqueByName(Transform root, string name)
        {
            var matches = root.GetComponentsInChildren<Transform>(true).Where(t => t.name == name).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        private static string RelativePath(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (var cur = t; cur != null && cur != root; cur = cur.parent) parts.Add(cur.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string F(Vector3 v) => $"({v.x:F3}, {v.y:F3}, {v.z:F3})";
    }

    /// <summary>
    /// Lets a step run without clicking the menu: write its name (e.g. "stow-breakaway") to
    /// Temp/ArkansasPreloads.request in the project folder. It is picked up after the next script reload, or
    /// within a couple of seconds while the Editor is running, then the file is deleted. Temp/ is not in git.
    /// </summary>
    [InitializeOnLoad]
    internal static class ArkansasToolRequests
    {
        private const string RequestPath = "Temp/ArkansasPreloads.request";
        private static double _nextCheck;

        static ArkansasToolRequests()
        {
            EditorApplication.delayCall += Check;
            EditorApplication.update += Poll;
        }

        private static void Poll()
        {
            if (EditorApplication.timeSinceStartup < _nextCheck) return;
            _nextCheck = EditorApplication.timeSinceStartup + 2.0;
            Check();
        }

        private static void Check()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || !File.Exists(RequestPath)) return;
            string action;
            try
            {
                action = File.ReadAllText(RequestPath).Trim();
                File.Delete(RequestPath);
            }
            catch (IOException)
            {
                return;   // still being written; try again next poll
            }
            ArkansasPreloadsAndSpawnSelect.RunRequest(action);
        }
    }
}
