using System.Collections.Generic;
using System;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoSim.EditorTools
{
    /// <summary>
    /// Offscreen test of the Obsidian L3 climber: the ObsidianClimb prefab and a stand-in tower (3 rungs, uprights,
    /// carpet) in a preview scene with its own physics, stepped by hand in Edit Mode. Nothing touches the open scene and
    /// Play Mode is not needed. The robot's own scripts do not run, so it sits on its frame (no drive); only the climber
    /// code is driven, through reflection. Run MoSim.EditorTools.ObsidianClimbSim.Run (bridge) or the menu item.
    /// </summary>
    internal static class ObsidianClimbSim
    {
        const string Prefab = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/ObsidianClimb/ObsidianClimb.prefab";
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly float[] RungHeights = { 0.6855f, 1.1435f, 1.6005f };
        const string TowerPrefab = "Assets/Prefabs/Games/Rebuilt/Field/Red/RedTower.prefab";
        const float BumperGapX = 0.063f, FrameBackZ = -0.343f;
        static float rungX;

        [MenuItem("Tools/Modding/Obsidian Climb: Simulate Climb (offscreen)")]
        static void Menu() => Debug.Log("[ObsidianClimbSim]\n" + Run());

        /// <summary>Robot square to the tower, frame against the upright (in the bumper gap).</summary>
        public static string Run() => Simulate(0.0f, 0f, 45f);
        public static string RunSkewed() => Simulate(0.0f, 5f, 45f);
        public static string RunOffset() => Simulate(0.0f, 0f, 45f, lateral: 0.04f);
        public static string RunShort() => Simulate(0.0f, 0f, 8f);
        public static string RunNoTower() => Simulate(3f, 0f, 2f);

        /// <summary>Like a driver: deploys clear of the tower, backs in with a push until the upright stops it, presses.</summary>
        public static string Drive() => Simulate(0.25f, 0f, 45f, driveIn: true);
        public static string DriveSkewed() => Simulate(0.25f, 6f, 45f, driveIn: true);
        public static string DriveOffset() => Simulate(0.25f, 0f, 45f, driveIn: true, lateral: -0.05f);
        public static string DriveFar() => Simulate(3f, 0f, 3f, driveIn: true);
        public static string DriveFarStowed() => Simulate(3f, 0f, 3f, driveIn: true, stowedPush: true);
        public static string DriveHard() => Simulate(0.25f, 0f, 45f, driveIn: true, pushN: 400f);
        public static string DriveAuto() => Simulate(0.25f, 0f, 10f, driveIn: true, auto: true);
        public static string TraceRun() => Simulate(0.0f, 0f, 16f, trace: true);

        /// <summary>Red tower colliders (tower-local) and the robot's back: bumpers and frame near the climber.</summary>
        public static string ProbeTowerAndBack()
        {
            var sb = new StringBuilder();
            Scene scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var twg = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Games/Rebuilt/Field/Red/RedTower.prefab"), scene);
                var rg = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Prefab), scene);
                rg.transform.position = new Vector3(0f, 0f, 10f);
                scene.GetPhysicsScene().Simulate(0.0001f);
                Physics.SyncTransforms();
                var tw = twg.transform;
                sb.AppendLine($"tower root rot {tw.rotation.eulerAngles} scale {tw.lossyScale}");
                foreach (var c in tw.GetComponentsInChildren<Collider>(true))
                {
                    if (c.isTrigger) continue;
                    Bounds b = c.bounds;
                    sb.AppendLine($"T {c.name} {c.GetType().Name} {b.min:F3} .. {b.max:F3} layer {LayerMask.LayerToName(c.gameObject.layer)} hitsRobot {!Physics.GetIgnoreLayerCollision(c.gameObject.layer, rg.layer)} enabled {c.enabled && c.gameObject.activeInHierarchy}");
                }
                var root = rg.transform;
                var seen = new HashSet<string>();
                foreach (var c in root.GetComponentsInChildren<Collider>(true))
                {
                    if (c.isTrigger) continue;
                    Bounds b = c.bounds;
                    Vector3 lo = root.InverseTransformPoint(b.min), hi = root.InverseTransformPoint(b.max);
                    Vector3 mn = Vector3.Min(lo, hi), mx = Vector3.Max(lo, hi);
                    if (mn.z > -0.28f) continue;
                    string path = c.transform.parent ? c.transform.parent.name + "/" + c.name : c.name;
                    if (path.Contains("Hook Frame") || !seen.Add(path + mn.ToString("F2"))) continue;
                    sb.AppendLine($"R {path} {c.GetType().Name} {mn:F3} .. {mx:F3}");
                }
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
            return sb.ToString();
        }

        static string Simulate(float frameGap, float yawDeg, float climbSeconds, bool noFuel = false, bool unitMassScale = false, bool trace = false, bool driveIn = false, float pushN = 150f, float lateral = 0f, bool stowedPush = false, bool auto = false)
        {
            var log = new StringBuilder();
            void OnLog(string msg, string stack, LogType type)
            {
                if (msg.StartsWith("[ObsidianClimb]") || type == LogType.Exception || type == LogType.Error)
                    log.AppendLine($"    log: {msg}" + (type == LogType.Exception ? "\n" + stack : ""));
            }
            Scene scene = EditorSceneManager.NewPreviewScene();
            Application.logMessageReceived += OnLog;
            try
            {
                PhysicsScene ps = scene.GetPhysicsScene();
                var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
                ground.name = "Carpet";
                SceneManager.MoveGameObjectToScene(ground, scene);
                ground.transform.localScale = new Vector3(20f, 0.1f, 20f);
                ground.transform.position = new Vector3(0f, -0.05f, 0f);

                // the real red tower; the robot's back faces its front, the bumper gap centred on the right upright
                var tower = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(TowerPrefab), scene);
                foreach (var c in tower.GetComponentsInChildren<Collider>(true))
                    if (c.name.EndsWith("Box")) c.isTrigger = true;   // TowerClimbScoring does this at runtime
                ps.Simulate(0.0001f);
                Bounds up = default, rung0 = default;
                foreach (var c in tower.GetComponentsInChildren<Collider>(true))
                {
                    if (c.name == "Right Upright") up = c.bounds;
                    if (c.name.Contains("Tower Rung") && (rung0.size == Vector3.zero || c.bounds.center.y < rung0.center.y)) rung0 = c.bounds;
                }
                rungX = rung0.center.x;
                // robot faces +x; robot-local x maps to world -z. frameGap: frame's back (z -0.343) to the upright's face
                var robot = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Prefab), scene);
                float yaw = 90f + yawDeg;
                Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
                Vector3 gapCentre = new Vector3(up.max.x + frameGap, 0f, up.center.z);           // world point the frame gap should touch
                Vector3 local = new Vector3(BumperGapX + lateral, 0f, FrameBackZ);                 // that point on the robot
                robot.transform.SetPositionAndRotation(gapCentre - rot * local, rot);
                float minY = float.MaxValue;
                foreach (var rr in robot.GetComponentsInChildren<Renderer>()) minY = Mathf.Min(minY, rr.bounds.min.y);
                robot.transform.position += Vector3.up * (0.01f - minY);

                if (noFuel)
                    foreach (var frb in robot.GetComponentsInChildren<Rigidbody>())
                        if (frb.gameObject != robot && frb.GetComponent<Joint>() == null) Object.DestroyImmediate(frb.gameObject);
                var climb = robot.GetComponent("ObsidianClimb") as MonoBehaviour;
                if (climb == null) return "no ObsidianClimb on the prefab";
                Type t = climb.GetType();
                object Call(string m) => t.GetMethod(m, Flags)?.Invoke(climb, null);
                t.GetField("debugClimb", Flags)?.SetValue(climb, true);
                t.GetField("simAuto", Flags)?.SetValue(climb, auto);
                Call("IgnoreSelfCollisions");
                Call("InitClimber");
                Call("SetupClimberCollisions");
                var rb = robot.GetComponent<Rigidbody>();
                MethodInfo update = t.GetMethod("UpdateClimberPhysics", Flags);
                float dt = Time.fixedDeltaTime;
                float time = 0f;

                string Trace()
                {
                    // where the low rung sits relative to each hook's claw: (in from the tip, up from the bottom) inches
                    var sb = new StringBuilder();
                    foreach (Transform h in robot.GetComponentsInChildren<Transform>())
                    {
                        if (!h.name.StartsWith("Hook ") || h.Find("Hook Frame") == null) continue;
                        var f = h.Find("Hook Frame");
                        var lp = f.InverseTransformPoint(new Vector3(rungX, RungHeights[0], f.position.z));
                        var lp2 = f.InverseTransformPoint(new Vector3(rungX, RungHeights[1], f.position.z));
                        sb.Append($" {h.name.Replace("Hook ", "").Replace("Carriage", "C").Replace("Fixed", "F").Replace(" ", "")}:r1({-lp.z / 0.0254f:F1},{lp.y / 0.0254f:F1}) r2v{lp2.y / 0.0254f:F1}");
                    }
                    return sb.ToString();
                }
                string Pose()
                {
                    Vector3 e = robot.transform.eulerAngles;
                    float pitch = Mathf.DeltaAngle(0f, e.x), roll = Mathf.DeltaAngle(0f, e.z);
                    float tilt = Vector3.Angle(robot.transform.up, Vector3.up);
                    return $"t {time,5:F2} pos {robot.transform.position:F3} tilt {tilt,5:F1} (pitch {pitch:F1} roll {roll:F1}) v {rb.velocity.magnitude:F2} | {Call("ClimbStatus")}";
                }
                void Step(float seconds, float every)
                {
                    float next = time + every;
                    for (float s = 0f; s < seconds; s += dt)
                    {
                        update.Invoke(climb, null);
                        ps.Simulate(dt);
                        time += dt;
                        if (every > 0f && time >= next) { log.AppendLine("  " + Pose() + (trace ? "\n      " + Trace() : "")); next += every; }
                    }
                }

                log.AppendLine($"frame gap {frameGap:F3} m, lateral {lateral:F3}, yaw {yawDeg} deg, dt {dt}");
                log.AppendLine($"robot rb mass {rb.mass} drag {rb.drag} angDrag {rb.angularDrag} kinematic {rb.isKinematic} constraints {rb.constraints} gravity {rb.useGravity}");
                foreach (var j in robot.GetComponents<Joint>()) log.AppendLine($"  root joint {j.GetType().Name} connected {(j.connectedBody ? j.connectedBody.name : "world")}");
                Physics.SyncTransforms();
                foreach (var c in robot.GetComponentsInChildren<Collider>())
                    if (c.bounds.min.y < 0.03f)
                        log.AppendLine($"  low collider {c.name} ({c.GetType().Name}) parent {c.transform.parent?.name} rb {c.attachedRigidbody?.name} minY {c.bounds.min.y:F3} mat {(c.sharedMaterial ? c.sharedMaterial.name + " f" + c.sharedMaterial.staticFriction + " " + c.sharedMaterial.frictionCombine : "none")}");
                Step(1f, 0f);
                log.AppendLine("settled: " + Pose());
                string IgnoreReport()
                {
                    var cl = (System.Collections.Generic.List<Collider>)t.GetField("_climberColliders", Flags).GetValue(climb);
                    var bo = (System.Collections.Generic.List<Collider>)t.GetField("_bodyColliders", Flags).GetValue(climb);
                    int lost = 0, total = 0, lostCl = 0;
                    foreach (var a in cl) { foreach (var b in bo) { total++; if (!Physics.GetIgnoreCollision(a, b)) lost++; }
                                            foreach (var b in cl) if (a != b && !Physics.GetIgnoreCollision(a, b)) lostCl++; }
                    return $"climber {cl.Count} body {bo.Count}: climber-body pairs colliding {lost}/{total}, climber-climber colliding {lostCl}";
                }
                log.AppendLine("before deploy: " + IgnoreReport());
                if (!stowedPush) Call("PressClimb");
                log.AppendLine("press 1 (deploy); after: " + IgnoreReport());
                if (unitMassScale)
                    foreach (var j in robot.GetComponentsInChildren<ConfigurableJoint>()) { j.massScale = 1f; j.connectedMassScale = 1f; }
                Step(1.5f, 0.1f);
                if (driveIn)
                {
                    // the wheels don't run here, so the carpet is made slippery and the robot is pushed back like a
                    // drivetrain backing up at the deployed half speed, then let go before the 2nd press
                    var slick = new PhysicMaterial("Sim Carpet") { dynamicFriction = 0.02f, staticFriction = 0.02f, frictionCombine = PhysicMaterialCombine.Minimum };
                    ground.GetComponent<Collider>().sharedMaterial = slick;
                    var saved = new System.Collections.Generic.Dictionary<Collider, PhysicMaterial>();
                    foreach (var c in robot.GetComponentsInChildren<Collider>())
                        if (!(c is WheelCollider)) { saved[c] = c.sharedMaterial; c.sharedMaterial = slick; }
                    float pushEnd = time + 2.5f;
                    string stopHit = null;
                    var bodyCols = new List<Collider>();
                    foreach (var c in robot.GetComponentsInChildren<Collider>())
                        if (!c.isTrigger && c.enabled && c.gameObject.activeInHierarchy && !(c is WheelCollider) && c.attachedRigidbody == rb) bodyCols.Add(c);
                    var towerCols = new List<Collider>();
                    foreach (var c in tower.GetComponentsInChildren<Collider>())
                        if (!c.isTrigger && c.enabled && !c.name.Contains("Base")) towerCols.Add(c);
                    float next = time + 0.25f;
                    while (time < pushEnd)
                    {
                        Vector3 back = -robot.transform.forward;
                        back.y = 0f;
                        // the robot's drivetrain doesn't run here and holds it in place, so it is backed in by a swept
                        // move at the deployed half speed (~0.3 m/s) that stops at the first solid thing behind it
                        float stepLen = 0.3f * dt;
                        if (stopHit == null)
                        {
                            Vector3 was = robot.transform.position;
                            robot.transform.position = was + back.normalized * stepLen;
                            Physics.SyncTransforms();
                            foreach (var c in bodyCols)
                            {
                                foreach (var o in towerCols)
                                    if (!Physics.GetIgnoreCollision(c, o) && Physics.ComputePenetration(c, c.transform.position, c.transform.rotation, o, o.transform.position, o.transform.rotation, out _, out _))
                                    { stopHit = $"{c.transform.parent?.name}/{c.name} on {o.name}"; break; }
                                if (stopHit != null) break;
                            }
                            robot.transform.position = stopHit == null ? was + back.normalized * stepLen : was;
                            rb.position = robot.transform.position;
                            Physics.SyncTransforms();
                            if (stopHit != null) log.AppendLine($"    backing stopped: {stopHit}");
                        }
                        update.Invoke(climb, null);
                        ps.Simulate(dt);
                        time += dt;
                        if (time >= next) { log.AppendLine("  drive " + Pose() + $" kin {rb.isKinematic} sleep {rb.IsSleeping()} acc {rb.GetAccumulatedForce()} ctr {rb.constraints} joints {robot.GetComponents<Joint>().Length}"); next += 0.5f; }
                    }
                    var sticky = new PhysicMaterial("Sim Carpet Brake") { dynamicFriction = 1f, staticFriction = 1f };
                    ground.GetComponent<Collider>().sharedMaterial = sticky;
                    foreach (var kv in saved) kv.Key.sharedMaterial = kv.Value;
                    Step(0.5f, 0f);
                    log.AppendLine("stopped: " + Pose() + (trace ? "\n      " + Trace() : ""));
                    Collider upC = null;
                    foreach (var c in tower.GetComponentsInChildren<Collider>()) if (c.name == "Right Upright") upC = c;
                    var near = new List<(float, string)>();
                    foreach (var c in robot.GetComponentsInChildren<Collider>())
                    {
                        if (c.isTrigger || !c.enabled || !c.gameObject.activeInHierarchy || c.attachedRigidbody != rb || (c is MeshCollider mc && !mc.convex)) continue;
                        Vector3 pp = c.ClosestPoint(upC.bounds.center);
                        for (int k = 0; k < 4; k++) { Vector3 q = upC.ClosestPoint(pp); pp = c.ClosestPoint(q); }
                        float dd = Vector3.Distance(pp, upC.ClosestPoint(pp));
                        near.Add((dd, $"{c.GetType().Name} {(c is SphereCollider sc ? "r " + sc.radius * c.transform.lossyScale.x : "")} b {c.bounds.min:F3}..{c.bounds.max:F3} {c.transform.parent?.name}/{c.name} rb {c.attachedRigidbody?.name} ignored {Physics.GetIgnoreCollision(c, upC)}"));
                    }
                    // which robot colliders would overlap the upright 7 cm further back
                    Vector3 savedPos = robot.transform.position;
                    Vector3 bk = -robot.transform.forward; bk.y = 0f;
                    robot.transform.position = savedPos + bk.normalized * 0.07f;
                    Physics.SyncTransforms();
                    foreach (var c in robot.GetComponentsInChildren<Collider>())
                        if (!c.isTrigger && c.enabled && c.gameObject.activeInHierarchy && !(c is WheelCollider) &&
                            Physics.ComputePenetration(c, c.transform.position, c.transform.rotation, upC, upC.transform.position, upC.transform.rotation, out _, out float pd))
                            log.AppendLine($"    7cm on: {c.GetType().Name} {c.transform.parent?.name}/{c.name} rb {c.attachedRigidbody?.name} pen {pd * 1000f:F0} mm b {c.bounds.min:F3}..{c.bounds.max:F3} ignored {Physics.GetIgnoreCollision(c, upC)}");
                    robot.transform.position = savedPos;
                    Physics.SyncTransforms();
                    near.Sort((x, y) => x.Item1.CompareTo(y.Item1));
                    for (int k = 0; k < Mathf.Min(6, near.Count); k++) log.AppendLine($"    near upright {near[k].Item1 * 1000f:F1} mm {near[k].Item2}");
                    var others = new System.Collections.Generic.List<Collider>(tower.GetComponentsInChildren<Collider>());
                    others.Add(ground.GetComponent<Collider>());
                    foreach (var c in robot.GetComponentsInChildren<Collider>())
                        foreach (var o in others)
                            if (!c.isTrigger && Physics.ComputePenetration(c, c.transform.position, c.transform.rotation, o, o.transform.position, o.transform.rotation, out Vector3 dir, out float dist))
                                log.AppendLine($"    contact {c.name} ({c.GetType().Name}, parent {c.transform.parent?.name}, rb {c.attachedRigidbody?.name}) with {o.name}: {dist * 1000f:F1} mm along {dir:F2}");
                }
                Call("PressClimb");
                log.AppendLine("press 2 (climb)");
                Step(climbSeconds, 0.5f);
                log.AppendLine((auto ? "auto hang: " : "end: ") + Pose() + "\n      " + Trace());
                if (auto)
                {
                    Call("PressClimb");
                    log.AppendLine("press 3 (unclimb)");
                    Step(6f, 0.5f);
                    log.AppendLine("end: " + Pose());
                }
                return log.ToString();
            }
            catch (Exception ex)
            {
                return log + "\nEXCEPTION " + ex;
            }
            finally
            {
                Application.logMessageReceived -= OnLog;
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }
    }
}
