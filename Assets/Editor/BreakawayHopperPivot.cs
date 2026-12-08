// Breakaway (3937) hopper extension as a pivot. The side walls (Part 15 / 15.001) turn on the intake shaft IN-09
// through their 1.28" hub hole (six-bolt printed hubs IN-39 / IN-40 / Part 57 / Part 58); the arm's IN-37 spacers ride
// in an arc slot in each wall (113-129 mm from the shaft), so the arm moves ~49 deg between pushing and pulling them.
// Driven through UnityLiveBridge (output in Logs/BreakawayHopperPivot/):
//   MoSim.EditorTools.BreakawayHopperPivot.Apply         - one-time conversion of the old linear slide (in the open prefab stage)
//   MoSim.EditorTools.BreakawayHopperPivot.RenderPrefab  - side views of the saved prefab, stowed and deployed (PNG)
//   MoSim.EditorTools.BreakawayHopperPivot.WallBalance   - where the walls' weight balances over the shaft; trench heights
//   MoSim.EditorTools.BreakawayHopperPivot.StowSweep     - height and self-overlaps for stowed wall angles
//   MoSim.EditorTools.BreakawayHopperPivot.Drives        - every ConfigurableJoint's drives in the prefab
//   MoSim.EditorTools.BreakawayHopperPivot.PlayTest      - Play mode on clear floor: deploy then re-stow the intake, log arm and walls
//   MoSim.EditorTools.BreakawayHopperPivot.TestStatus
//   MoSim.EditorTools.BreakawayHopperPivot.CompareDisplayModels - spawn-select / main-menu models vs the robot prefab
//   MoSim.EditorTools.BreakawayHopperPivot.SyncDisplayModels    - give those models the robot prefab's hopper (backups first)
//   MoSim.EditorTools.BreakawayHopperPivot.RenderDisplayModels  - side views of those models (PNG)
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using GameSystems.Management;
using MoSimCore.BaseClasses.GameManagement;
using MoSimCore.BaseClasses.GameManagement.TimerManagement;
using MoSimCore.Enums;
using RobotFramework;
using RobotFramework.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoSim.EditorTools
{
    [InitializeOnLoad]
    internal static class BreakawayHopperPivot
    {
        const string PrefabPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/Breakaway.prefab";
        const string AssetPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/Breakaway.asset";
        const string ScenePath = "Assets/Scenes/Rebuilt/Rebuilt.unity";
        const string OutDir = "Logs/BreakawayHopperPivot/";
        const string PendingKey = "BreakawayHopperPivot.PendingTest";
        // The slide's CAD (extended) travel as measured by BreakawaySetup.AddHoodAndHopper (the old hopperExtendedDistance):
        // with it the walls' six-bolt hub pattern is centred on the intake shaft.
        const float SlideCadInches = 12.024173f;
        static readonly string[] HubNames = { "IN-40 3d Printed", "IN-39 3d Printed", "Part 57", "Part 58" };

        static BreakawayHopperPivot()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetString(PendingKey, "") == "1")
                {
                    SessionState.SetString(PendingKey, "");
                    StartRunner();
                }
                else if (state == PlayModeStateChange.ExitingPlayMode && _runner != null)
                {
                    Object.DestroyImmediate(_runner.gameObject);
                    _runner = null;
                }
            };
        }

        static string PathOf(Transform t, Transform root)
        {
            var parts = new List<string>();
            for (var c = t; c != null && c != root; c = c.parent) parts.Add(c.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        static string V(Vector3 v) => $"({v.x:F4},{v.y:F4},{v.z:F4})";

        // editor-only: reads a mesh whether or not it is CPU-readable
        static bool ReadMesh(Mesh mesh, out Vector3[] v, out int[] tri)
        {
            v = null; tri = null;
            if (mesh == null) return false;
            if (mesh.isReadable) { v = mesh.vertices; tri = mesh.triangles; }
            else
            {
                using (var data = Mesh.AcquireReadOnlyMeshData(mesh))
                {
                    var md = data[0];
                    var nv = new Unity.Collections.NativeArray<Vector3>(md.vertexCount, Unity.Collections.Allocator.Temp);
                    md.GetVertices(nv);
                    v = nv.ToArray(); nv.Dispose();
                    var idx = new List<int>();
                    for (int s = 0; s < md.subMeshCount; s++)
                    {
                        var sm = md.GetSubMesh(s);
                        var ni = new Unity.Collections.NativeArray<int>(sm.indexCount, Unity.Collections.Allocator.Temp);
                        md.GetIndices(ni, s);
                        if (sm.topology == MeshTopology.Triangles) idx.AddRange(ni);
                        ni.Dispose();
                    }
                    tri = idx.ToArray();
                }
            }
            return v.Length > 0 && tri.Length > 0;
        }

        // Inner walls of a flat part grouped into loops (welded by position): robot-local points of each loop, CAD-shifted
        static List<List<Vector3>> WallLoops(MeshFilter mf, Transform R, Vector3 shiftL)
        {
            var loops = new List<List<Vector3>>();
            if (!ReadMesh(mf ? mf.sharedMesh : null, out var wv, out var wt)) return loops;
            Matrix4x4 m = R.worldToLocalMatrix * mf.transform.localToWorldMatrix;
            var w = wv.Select(q => m.MultiplyPoint3x4(q) + shiftL).ToArray();
            var key = new Dictionary<Vector3Int, int>(); var weld = new int[w.Length];
            for (int i = 0; i < w.Length; i++)
            {
                var k = new Vector3Int(Mathf.RoundToInt(w[i].x * 2e4f), Mathf.RoundToInt(w[i].y * 2e4f), Mathf.RoundToInt(w[i].z * 2e4f));
                if (!key.TryGetValue(k, out int id)) key[k] = id = key.Count;
                weld[i] = id;
            }
            var par = Enumerable.Range(0, key.Count).ToArray();
            int Find(int x) { while (par[x] != x) x = par[x] = par[par[x]]; return x; }
            var tris = new List<int>();
            for (int f = 0; f + 2 < wt.Length; f += 3)
            {
                Vector3 n = Vector3.Cross(w[wt[f + 1]] - w[wt[f]], w[wt[f + 2]] - w[wt[f]]);
                if (n.sqrMagnitude < 1e-14f || Mathf.Abs(n.normalized.x) > 0.3f) continue;   // walls face across the robot's X
                tris.Add(f);
                int a = Find(weld[wt[f]]);
                par[Find(weld[wt[f + 1]])] = a; par[Find(weld[wt[f + 2]])] = a;
            }
            foreach (var g in tris.GroupBy(f => Find(weld[wt[f]])))
                loops.Add(g.SelectMany(f => new[] { w[wt[f]], w[wt[f + 1]], w[wt[f + 2]] }).ToList());
            return loops;
        }

        static Vector2 Polar(Vector3 p, Vector3 pivotL)   // (radius, angle deg) in the side view: 0 = +Z, 90 = +Y
        {
            var d = new Vector2(p.z - pivotL.z, p.y - pivotL.y);
            return new Vector2(d.magnitude, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
        }

        // robot-local shift that takes the slide's parts from where they are now to its CAD (extended) pose
        static Vector3 CadShift(Transform R, Transform hop, float ext) =>
            R.InverseTransformDirection(hop.parent.TransformDirection(new Vector3(-hop.localPosition.x, -hop.localPosition.y, ext - hop.localPosition.z)));

        // Converts the Hopper Extension from the linear slide into a pivot on the intake shaft (in the open prefab stage,
        // like BreakawaySetup): backs the prefab up to Logs/BreakawayHopperPivot, puts the walls back at the CAD pose (hub on
        // the shaft), moves the printed hubs onto the extension, poses it stowed (resting on the stowed arm's IN-37
        // spacers) and makes its ConfigurableJoint turn about X. Needs the pivot version of Breakaway.cs.
        public static string Apply()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.assetPath != PrefabPath) stage = PrefabStageUtility.OpenPrefab(PrefabPath);
            if (stage == null) return "ERROR could not open " + PrefabPath;
            if (stage.scene.isDirty) return "ERROR the Breakaway prefab has unsaved changes in Prefab Mode: save or discard them first";
            GameObject root = stage.prefabContentsRoot;
            Transform R = root.transform;
            var log = new StringBuilder();
            Transform off = R.Find("Hopper Extension Offset");
            Transform hop = off ? off.Find("Hopper Extension") : null;
            if (hop == null) return "ERROR Hopper Extension Offset/Hopper Extension not found";
            var cj = hop.GetComponent<ConfigurableJoint>();
            if (cj.angularXMotion == ConfigurableJointMotion.Free && cj.zMotion == ConfigurableJointMotion.Locked)
                return "Hopper Extension already turns about X: nothing changed";
            var robot = root.GetComponents<MonoBehaviour>().FirstOrDefault(m => m && m.GetType().Name == "Breakaway");
            var so = robot ? new SerializedObject(robot) : null;
            if (so == null || so.FindProperty("hopperPrefabAngle") == null) return "ERROR Breakaway script missing or not recompiled";
            Transform arm = root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "Intake Arm" && t.GetComponent<ConfigurableJoint>());
            if (arm == null) return "ERROR Intake Arm joint not found";

            Directory.CreateDirectory(OutDir);
            string bak = OutDir + "Breakaway.prefab.before_hopper_pivot.bak";
            File.Copy(Path.GetFullPath(PrefabPath), bak, true);
            log.AppendLine("backup " + bak);

            // pivot = the intake arm's joint anchor (the IN-09 shaft); arm prefab -> CAD turn, as Breakaway.CacheArmPrefabToCad
            var armCj = arm.GetComponent<ConfigurableJoint>();
            Vector3 pivotW = arm.TransformPoint(armCj.anchor);
            Vector3 pivotL = R.InverseTransformPoint(pivotW);
            Vector3 axisW = arm.parent ? arm.parent.TransformDirection(Vector3.right) : arm.right;
            float deployed = so.FindProperty("intakeDeployedAngle").floatValue, stowed = so.FindProperty("intakeStowedAngle").floatValue;
            float armPrefab = so.FindProperty("intakePrefabAngle").floatValue;
            float s = Mathf.Sign(deployed - stowed);
            Quaternion armToCad = Quaternion.AngleAxis(deployed - armPrefab, axisW);

            // walls: CAD pose = slide fully out
            Vector3 shiftL = CadShift(R, hop, SlideCadInches * 0.0254f);
            Vector3 shiftW = R.TransformDirection(shiftL);
            log.AppendLine($"pivot (intake shaft) robot-local {V(pivotL)}; walls moved {V(shiftL)} to the CAD pose (Hopper Extension was at local {V(hop.localPosition)})");

            // six-bolt hub pattern (holes 15-30 mm from the shaft) must be centred on the shaft
            var wall = hop.Find("Part 15").GetComponent<MeshFilter>();
            var loops = WallLoops(wall, R, shiftL);
            var bolts = loops.Where(l => l.Count <= 40 && l.All(p => Polar(p, pivotL).x > 0.015f && Polar(p, pivotL).x < 0.03f))
                             .Select(l => l.Aggregate(Vector3.zero, (a, p) => a + p) / l.Count).ToList();
            if (bolts.Count >= 3)
            {
                Vector3 c = bolts.Aggregate(Vector3.zero, (a, p) => a + p) / bolts.Count;
                log.AppendLine($"hub bolt holes found: {bolts.Count}, pattern centre {new Vector2(c.z - pivotL.z, c.y - pivotL.y).magnitude * 1000f:F1}mm from the shaft" +
                               (bolts.Count < 6 ? " (a missing hole biases this toward the gap)" : ""));
            }

            // slot travel: the arm's IN-37 spacer sits at the low end of the wall's arc slot in the CAD pose
            var slot = loops.Select(l => l.Select(p => Polar(p, pivotL)).ToList()).FirstOrDefault(l => l.Min(p => p.x) > 0.09f && l.Max(p => p.x) < 0.15f);
            var spacer = arm.GetComponentsInChildren<Renderer>(true).FirstOrDefault(r => r.name == "IN-37 Spacer.001");
            if (slot == null || spacer == null) return "ERROR wall slot or arm spacer IN-37 Spacer.001 not found\n" + log;
            float rmin = slot.Min(p => p.x), rmax = slot.Max(p => p.x);
            float cap = Mathf.Asin((rmax - rmin) * 0.5f / ((rmax + rmin) * 0.5f)) * Mathf.Rad2Deg;
            float lowEnd = slot.Min(p => p.y) + cap, highEnd = slot.Max(p => p.y) - cap;
            Vector2 pin = Polar(R.InverseTransformPoint(pivotW + armToCad * (spacer.bounds.center - pivotW)), pivotL);
            float travel = Mathf.Round((highEnd - pin.y) * 10f) / 10f;
            float hopPrefab = Mathf.Round((armPrefab + s * travel) * 10f) / 10f;
            log.AppendLine($"slot r {rmin * 1000f:F0}-{rmax * 1000f:F0}mm, ends at {lowEnd:F1} / {highEnd:F1} deg; spacer at r {pin.x * 1000f:F0}mm {pin.y:F1} deg " +
                           $"({pin.y - lowEnd:F1} from the low end) -> travel {travel} deg, stowed hopper {hopPrefab} deg (arm {armPrefab})");

            // record CAD world poses: walls etc. shifted, hubs turned from their stowed (arm prefab) pose to the CAD pose
            var poses = new List<(Transform t, Vector3 p, Quaternion r)>();
            foreach (Transform c in hop) poses.Add((c, c.position + shiftW, c.rotation));
            var hubs = root.GetComponentsInChildren<Transform>(true)
                .Where(t => HubNames.Contains(t.name) && !t.IsChildOf(arm) && !t.IsChildOf(hop)).ToList();
            foreach (var h in hubs) poses.Add((h, pivotW + armToCad * (h.position - pivotW), armToCad * h.rotation));
            log.AppendLine($"hubs moved onto the extension: {string.Join(", ", hubs.Select(h => PathOf(h, R)))}");

            off.SetPositionAndRotation(pivotW, R.rotation);
            hop.localPosition = Vector3.zero;
            hop.localRotation = Quaternion.identity;
            foreach (var (t, p, r) in poses)
            {
                if (t.parent != hop) t.SetParent(hop, true);
                t.SetPositionAndRotation(p, r);
            }
            hop.localRotation = Quaternion.AngleAxis(hopPrefab, Vector3.right);

            cj.anchor = Vector3.zero; cj.axis = Vector3.right; cj.secondaryAxis = Vector3.up;
            cj.xMotion = cj.yMotion = cj.zMotion = ConfigurableJointMotion.Locked;
            cj.angularXMotion = ConfigurableJointMotion.Free;
            cj.angularYMotion = cj.angularZMotion = ConfigurableJointMotion.Locked;
            if (cj.connectedBody) cj.connectedAnchor = cj.connectedBody.transform.InverseTransformPoint(hop.position);

            so.FindProperty("hopperDeployedAngle").floatValue = 0f;
            so.FindProperty("hopperPrefabAngle").floatValue = hopPrefab;
            so.FindProperty("hopperSlotTravel").floatValue = travel;
            so.FindProperty("pivotPlateNames").arraySize = 0;
            var pid = so.FindProperty("hopperPid");
            pid.FindPropertyRelative("kP").floatValue = 1f;
            pid.FindPropertyRelative("kI").floatValue = 0f;
            pid.FindPropertyRelative("kD").floatValue = 0.1f;
            pid.FindPropertyRelative("Max").floatValue = 6f;
            so.ApplyModifiedPropertiesWithoutUndo();
            log.AppendLine($"joint: angular X free about the shaft; hopperPrefabAngle {hopPrefab}, hopperSlotTravel {travel}, hopperPid kP 1 kD 0.1 Max 6, pivotPlateNames cleared");

            PrefabUtility.SaveAsPrefabAsset(root, PrefabPath, out bool saved);
            if (saved) stage.ClearDirtiness();
            return log + (saved ? "SAVED " + PrefabPath : "ERROR save failed");
        }

        // read-only: the drives of every ConfigurableJoint on the robot (GenericJoint drives targetAngularVelocity /
        // targetVelocity through them, so a free axis needs a damper and a maximum force)
        public static string Drives()
        {
            var sb = new StringBuilder();
            GameObject root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                string D(JointDrive d) => $"spring {d.positionSpring} damper {d.positionDamper} max {d.maximumForce}";
                foreach (var cj in root.GetComponentsInChildren<ConfigurableJoint>(true))
                    sb.AppendLine($"{PathOf(cj.transform, root.transform)}: angX {cj.angularXMotion} [{D(cj.angularXDrive)}] angYZ [{D(cj.angularYZDrive)}] " +
                                  $"z {cj.zMotion} [{D(cj.zDrive)}] mode {cj.rotationDriveMode} mass {cj.GetComponent<Rigidbody>()?.mass}");
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            return sb.ToString();
        }

        // ---- side-view renderer: robot-local Z to the right, Y up, grid every 0.1 m. Layers: 0 grey (stacked), 1 blue, 2 orange
        static void RenderSide(Transform R, IEnumerable<(MeshFilter mf, int layer)> items, string file,
                               float z0 = -0.55f, float z1 = 0.85f, float y0 = -0.02f, float y1 = 0.85f, float ppm = 800f)
        {
            int W = Mathf.CeilToInt((z1 - z0) * ppm), H = Mathf.CeilToInt((y1 - y0) * ppm);
            var grey = new float[W * H]; var blue = new bool[W * H]; var orange = new bool[W * H];
            foreach (var (mf, layer) in items)
            {
                if (!ReadMesh(mf ? mf.sharedMesh : null, out var v, out var tri)) continue;
                Matrix4x4 m = R.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                var p = v.Select(q => { Vector3 l = m.MultiplyPoint3x4(q); return new Vector2((l.z - z0) * ppm, (y1 - l.y) * ppm); }).ToArray();
                var seen = layer == 0 ? new HashSet<int>() : null;
                for (int f = 0; f + 2 < tri.Length; f += 3)
                {
                    Vector2 a = p[tri[f]], b = p[tri[f + 1]], c = p[tri[f + 2]];
                    int xa = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, b.x, c.x))), xb = Mathf.Min(W - 1, Mathf.CeilToInt(Mathf.Max(a.x, b.x, c.x)));
                    int ya = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, b.y, c.y))), yb = Mathf.Min(H - 1, Mathf.CeilToInt(Mathf.Max(a.y, b.y, c.y)));
                    float d = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
                    if (Mathf.Abs(d) < 1e-6f) continue;
                    for (int y = ya; y <= yb; y++)
                    for (int x = xa; x <= xb; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float l1 = ((b.y - c.y) * (px - c.x) + (c.x - b.x) * (py - c.y)) / d;
                        float l2 = ((c.y - a.y) * (px - c.x) + (a.x - c.x) * (py - c.y)) / d;
                        if (l1 < 0 || l2 < 0 || l1 + l2 > 1) continue;
                        int i = y * W + x;
                        if (layer == 1) blue[i] = true;
                        else if (layer == 2) orange[i] = true;
                        else if (seen.Add(i)) grey[i] += 1f;
                    }
                }
            }
            var px32 = new Color32[W * H];
            for (int i = 0; i < px32.Length; i++)
            {
                Color c = Color.Lerp(Color.white, new Color(0.2f, 0.2f, 0.2f), Mathf.Clamp01(grey[i] * 0.12f));
                if (blue[i]) c = Color.Lerp(c, new Color(0.1f, 0.35f, 1f), 0.5f);
                if (orange[i]) c = Color.Lerp(c, new Color(1f, 0.5f, 0f), 0.7f);
                px32[i] = c;
            }
            for (float zz = Mathf.Ceil(z0 * 10) / 10; zz <= z1; zz += 0.1f)
            {
                int x = Mathf.RoundToInt((zz - z0) * ppm);
                for (int y = 0; y < H; y += 2) if (x >= 0 && x < W) px32[y * W + x] = new Color32(120, 200, 120, 255);
            }
            for (float yy = Mathf.Ceil(y0 * 10) / 10; yy <= y1; yy += 0.1f)
            {
                int y = Mathf.RoundToInt((y1 - yy) * ppm);
                for (int x = 0; x < W; x += 2) if (y >= 0 && y < H) px32[y * W + x] = new Color32(120, 200, 120, 255);
            }
            var flipped = new Color32[px32.Length];   // PNG rows go bottom-up
            for (int y = 0; y < H; y++) System.Array.Copy(px32, y * W, flipped, (H - 1 - y) * W, W);
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            tex.SetPixels32(flipped); tex.Apply();
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllBytes(file, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
        }

        // walls blue, the rest of the extension orange, everything else grey
        static IEnumerable<(MeshFilter, int)> Layers(Transform R, Transform hop) =>
            R.GetComponentsInChildren<MeshFilter>(true)
             .Where(mf => mf.GetComponent<MeshRenderer>() && mf.GetComponent<MeshRenderer>().enabled && mf.gameObject.activeInHierarchy)
             .Select(mf => (mf, !mf.transform.IsChildOf(hop) ? 0 : mf.name.StartsWith("Part 15") ? 1 : 2));

        // where the walls' weight sits: area-weighted centroid of the extension's meshes (thin plates) and the
        // volume-weighted centroid of its colliders, relative to the shaft, and the angle at which it is straight above
        // the shaft (past it, toward deployed, the walls fall out by themselves). Also the trench overhead's underside.
        public static string WallBalance()
        {
            var log = new StringBuilder();
            GameObject root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Transform R = root.transform;
                Transform hop = R.Find("Hopper Extension Offset/Hopper Extension");
                var so = new SerializedObject(root.GetComponents<MonoBehaviour>().First(m => m && m.GetType().Name == "Breakaway"));
                float prefabAngle = so.FindProperty("hopperPrefabAngle").floatValue;
                hop.localRotation = Quaternion.identity;   // CAD (deployed) pose
                Vector3 pivot = R.InverseTransformPoint(hop.position);
                Vector3 meshC = Vector3.zero; float area = 0f;
                foreach (var mf in hop.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (!ReadMesh(mf.sharedMesh, out var v, out var tri)) continue;
                    var w = v.Select(x => R.InverseTransformPoint(mf.transform.TransformPoint(x)) - pivot).ToArray();
                    for (int i = 0; i + 2 < tri.Length; i += 3)
                    {
                        float a = Vector3.Cross(w[tri[i + 1]] - w[tri[i]], w[tri[i + 2]] - w[tri[i]]).magnitude * 0.5f;
                        meshC += a * (w[tri[i]] + w[tri[i + 1]] + w[tri[i + 2]]) / 3f; area += a;
                    }
                }
                meshC /= Mathf.Max(area, 1e-9f);
                Vector3 colC = Vector3.zero; float vol = 0f;
                foreach (var bc in hop.GetComponentsInChildren<BoxCollider>(true))
                {
                    Vector3 sz = Vector3.Scale(bc.size, bc.transform.lossyScale);
                    float vv = Mathf.Abs(sz.x * sz.y * sz.z);
                    colC += vv * (R.InverseTransformPoint(bc.transform.TransformPoint(bc.center)) - pivot); vol += vv;
                }
                colC /= Mathf.Max(vol, 1e-12f);
                foreach (var (name, c) in new[] { ("meshes", meshC), ("colliders", colC) })
                {
                    float tip = float.NaN;
                    for (float th = 0f; th >= -180f; th -= 0.1f)
                    {
                        Vector3 r = Quaternion.AngleAxis(th, Vector3.right) * c;
                        if (r.z <= 0f && r.y > 0f) { tip = th; break; }
                    }
                    Vector3 st = Quaternion.AngleAxis(prefabAngle, Vector3.right) * c;
                    log.AppendLine($"{name}: centroid {c.z * 1000f:F0}mm ahead, {c.y * 1000f:F0}mm above the shaft (deployed); straight above it at {tip:F1} deg; " +
                                   $"at the stowed {prefabAngle} deg it is {st.z * 1000f:F0}mm {(st.z < 0 ? "behind" : "ahead of")} the shaft");
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            foreach (var col in Object.FindObjectsOfType<Collider>(true).Where(c => c.name == "Overhead" && c.transform.parent && c.transform.parent.name.Contains("Trench")))
                log.AppendLine($"{PathOf(col.transform, null)}: underside y {col.bounds.min.y:F3} m ({col.bounds.min.y / 0.0254f:F1}\"), top {col.bounds.max.y / 0.0254f:F1}\"");
            return log.ToString();
        }

        // stowed-pose options: the extension's height and what of the rest of the robot (not the arm) its colliders
        // would overlap, for wall angles from the CAD stowed pose back to the arm's stowed angle
        public static string StowSweep()
        {
            var log = new StringBuilder();
            GameObject root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Transform R = root.transform;
                Transform hop = R.Find("Hopper Extension Offset/Hopper Extension");
                Transform arm = root.GetComponentsInChildren<Transform>(true).First(t => t.name == "Intake Arm" && t.GetComponent<ConfigurableJoint>());
                var meshes = hop.GetComponentsInChildren<MeshFilter>(true)
                    .Select(mf => (mf, ok: ReadMesh(mf.sharedMesh, out var v, out _), v)).Where(x => x.ok).ToList();
                var mine = hop.GetComponentsInChildren<Collider>(true);
                var others = root.GetComponentsInChildren<Collider>(true)
                    .Where(c => c.enabled && !c.isTrigger && !c.transform.IsChildOf(hop) && !c.transform.IsChildOf(arm)).ToList();
                var robotTop = root.GetComponentsInChildren<MeshFilter>(true)
                    .Where(mf => !mf.transform.IsChildOf(hop) && mf.GetComponent<MeshRenderer>() && mf.GetComponent<MeshRenderer>().enabled)
                    .Select(mf => mf.GetComponent<MeshRenderer>().bounds.max.y).DefaultIfEmpty(0f).Max();
                log.AppendLine($"rest of the robot (bounds) up to {(robotTop - R.position.y) / 0.0254f:F1}\"");
                foreach (float th in new[] { -70.9f, -75f, -80f, -85f, -88f, -90f, -92f, -95f, -100f, -105f, -110f, -120f })
                {
                    hop.localRotation = Quaternion.AngleAxis(th, Vector3.right);
                    float top = float.MinValue;
                    foreach (var (mf, _, v) in meshes)
                        foreach (var x in v) top = Mathf.Max(top, R.InverseTransformPoint(mf.transform.TransformPoint(x)).y);
                    var hits = new HashSet<string>();
                    foreach (var a in mine)
                        foreach (var b in others)
                            if (Physics.ComputePenetration(a, a.transform.position, a.transform.rotation, b, b.transform.position, b.transform.rotation, out _, out float d) && d > 0.002f)
                                hits.Add($"{b.name} {d * 1000f:F0}mm");
                    log.AppendLine($"{th,7:F1} deg: top {top / 0.0254f:F1}\"  overlaps: {(hits.Count == 0 ? "none" : string.Join(", ", hits))}");
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            return log.ToString();
        }

        const string SpawnSelectPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/BreakawaySpawnSelect.prefab";
        const string MainMenuPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/BreakawayMainMenu.prefab";

        // the robot inside a display model (models may nest it one level deeper): the parent of "Hopper Extension Offset"
        static Transform ModelRobot(GameObject root) =>
            root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "Hopper Extension Offset")?.parent;

        // display models vs the robot prefab: parts whose robot-relative pose differs by more than 1 mm / 0.1 deg
        // (matched by path), parts the model lacks, and where the hopper's parts sit in the model
        public static string CompareDisplayModels()
        {
            var log = new StringBuilder();
            GameObject robot = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Transform R = robot.transform;
                var src = R.GetComponentsInChildren<Transform>(true).Where(t => t != R).GroupBy(t => PathOf(t, R)).ToDictionary(g => g.Key, g => g.First());
                foreach (string path in new[] { SpawnSelectPath, MainMenuPath })
                {
                    GameObject model = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        Transform M = ModelRobot(model);
                        if (M == null) { log.AppendLine($"== {Path.GetFileName(path)}: no Hopper Extension Offset"); continue; }
                        var dst = M.GetComponentsInChildren<Transform>(true).Where(t => t != M).GroupBy(t => PathOf(t, M)).ToDictionary(g => g.Key, g => g.First());
                        var moved = new List<string>(); var missing = new List<string>();
                        foreach (var kv in src)
                        {
                            if (!dst.TryGetValue(kv.Key, out var d)) { if (kv.Value.GetComponent<Renderer>()) missing.Add(kv.Key); continue; }
                            Vector3 a = R.InverseTransformPoint(kv.Value.position), b = M.InverseTransformPoint(d.position);
                            float ang = Quaternion.Angle(Quaternion.Inverse(R.rotation) * kv.Value.rotation, Quaternion.Inverse(M.rotation) * d.rotation);
                            if ((a - b).magnitude > 0.001f || ang > 0.1f) moved.Add($"{kv.Key} {(a - b).magnitude * 1000f:F0}mm {ang:F1}deg");
                        }
                        var extra = dst.Keys.Where(k => !src.ContainsKey(k) && dst[k].GetComponent<Renderer>()).ToList();
                        log.AppendLine($"== {Path.GetFileName(path)} (robot at {PathOf(M, model.transform)}): {moved.Count} differ, {missing.Count} renderers missing, {extra.Count} renderers extra");
                        foreach (var m in moved.Take(40)) log.AppendLine("  differs: " + m);
                        if (moved.Count > 40) log.AppendLine($"  ... {moved.Count - 40} more");
                        foreach (var m in missing.Take(20)) log.AppendLine("  missing: " + m);
                        foreach (var m in extra.Take(20)) log.AppendLine("  extra: " + m);
                    }
                    finally { PrefabUtility.UnloadPrefabContents(model); }
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(robot); }
            return log.ToString();
        }

        // gives the display models (spawn select, main menu) the robot prefab's hopper: Hopper Extension Offset and every
        // part on the Hopper Extension (the four hubs move there from Intake/Model), with the walls at the angle the slots
        // give for the model's own arm pose (stowed arm: stowed walls; deployed arm: deployed walls). Backups in OutDir.
        public static string SyncDisplayModels()
        {
            var log = new StringBuilder();
            GameObject robot = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Transform R = robot.transform;
                Transform srcOff = R.Find("Hopper Extension Offset"), srcHop = srcOff.Find("Hopper Extension");
                Transform srcArm = R.Find("Intake Arm");
                var so = new SerializedObject(robot.GetComponents<MonoBehaviour>().First(m => m && m.GetType().Name == "Breakaway"));
                float armPrefab = so.FindProperty("intakePrefabAngle").floatValue, prefab = so.FindProperty("hopperPrefabAngle").floatValue;
                float deployed = so.FindProperty("hopperDeployedAngle").floatValue, travel = so.FindProperty("hopperSlotTravel").floatValue;
                float balance = so.FindProperty("hopperBalanceAngle").floatValue;
                Directory.CreateDirectory(OutDir);
                foreach (string path in new[] { SpawnSelectPath, MainMenuPath })
                {
                    File.Copy(Path.GetFullPath(path), OutDir + Path.GetFileName(path) + ".before_sync.bak", true);
                    GameObject model = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        Transform M = ModelRobot(model);
                        Transform off = M.Find("Hopper Extension Offset"), hop = off.Find("Hopper Extension"), arm = M.Find("Intake Arm");
                        off.localPosition = srcOff.localPosition; off.localRotation = srcOff.localRotation; off.localScale = srcOff.localScale;
                        int set = 0; var moved = new List<string>();
                        foreach (Transform c in srcHop)
                        {
                            Transform d = hop.Find(c.name);
                            if (d == null)
                            {
                                var found = M.GetComponentsInChildren<Transform>(true).Where(t => t.name == c.name).ToList();
                                if (found.Count != 1) { log.AppendLine($"  {Path.GetFileName(path)}: {c.name} found {found.Count} times, skipped"); continue; }
                                d = found[0];
                                moved.Add($"{c.name} (from {PathOf(d.parent, M)})");
                                d.SetParent(hop, false);
                            }
                            d.localPosition = c.localPosition; d.localRotation = c.localRotation; d.localScale = c.localScale;
                            set++;
                        }
                        // the model's arm angle (its turn from the robot prefab's arm, about X), then the walls' slot angle
                        (Quaternion.Inverse(srcArm.localRotation) * arm.localRotation).ToAngleAxis(out float turn, out Vector3 ax);
                        if (turn > 180f) turn -= 360f;
                        float a = Mathf.DeltaAngle(0f, armPrefab + (ax.x < 0 ? -turn : turn));
                        float w = a >= balance ? Mathf.Min(deployed, a + travel) : Mathf.Clamp(a, prefab, deployed);
                        hop.localPosition = srcHop.localPosition;
                        hop.localRotation = Quaternion.AngleAxis(w, Vector3.right);
                        if (PrefabUtility.SaveAsPrefabAsset(model, path) == null) throw new IOException("could not save " + path);
                        log.AppendLine($"{Path.GetFileName(path)}: arm {a:F1} deg -> walls {w:F1} deg; {set} hopper parts posed" +
                                       (moved.Count > 0 ? $"; moved onto the extension: {string.Join(", ", moved)}" : ""));
                    }
                    finally { PrefabUtility.UnloadPrefabContents(model); }
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(robot); }
            return log.ToString();
        }

        // side views of the display models as saved
        public static string RenderDisplayModels()
        {
            var log = new StringBuilder();
            foreach (string path in new[] { SpawnSelectPath, MainMenuPath })
            {
                GameObject model = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    Transform M = ModelRobot(model), hop = M.Find("Hopper Extension Offset/Hopper Extension");
                    string file = OutDir + Path.GetFileNameWithoutExtension(path) + ".png";
                    RenderSide(M, Layers(M, hop), file);
                    log.AppendLine("wrote " + file);
                }
                finally { PrefabUtility.UnloadPrefabContents(model); }
            }
            return log.ToString();
        }

        public static string RenderPrefab()
        {
            GameObject root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Transform R = root.transform;
                Transform hop = R.Find("Hopper Extension Offset/Hopper Extension");
                Transform arm = root.GetComponentsInChildren<Transform>(true).First(t => t.name == "Intake Arm" && t.GetComponent<ConfigurableJoint>());
                var so = new SerializedObject(root.GetComponents<MonoBehaviour>().First(m => m && m.GetType().Name == "Breakaway"));
                RenderSide(R, Layers(R, hop), OutDir + "prefab_stowed.png");
                // deployed: arm and extension turned to their CAD poses (not saved)
                Vector3 pivotW = arm.TransformPoint(arm.GetComponent<ConfigurableJoint>().anchor);
                arm.RotateAround(pivotW, arm.parent.TransformDirection(Vector3.right),
                                 so.FindProperty("intakeDeployedAngle").floatValue - so.FindProperty("intakePrefabAngle").floatValue);
                hop.localRotation = Quaternion.AngleAxis(so.FindProperty("hopperDeployedAngle").floatValue, Vector3.right);
                RenderSide(R, Layers(R, hop), OutDir + "prefab_deployed.png");
                return $"wrote {OutDir}prefab_stowed.png and prefab_deployed.png (hopper prefab {so.FindProperty("hopperPrefabAngle").floatValue} deg)";
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        // ---- Play-mode test: spawn Breakaway, then stowed 1 s -> deploy 2 s -> stow 1.5 s.
        // Logs arm / hopper angles every 0.05 s and renders the live robot at each stage to Logs/BreakawayHopperPivot.
        static HopperTestRunner _runner;
        static string _status = "Idle";

        public static string TestStatus() => _runner != null ? _runner.status : _status;

        public static string PlayTest()
        {
            if (EditorApplication.isPlaying) return StartRunner();
            if (SceneManager.GetActiveScene().path != ScenePath)
            {
                if (SceneManager.GetActiveScene().isDirty) return "ERROR the open scene has unsaved changes: save it or open " + ScenePath;
                EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            }
            SessionState.SetString(PendingKey, "1");
            EditorApplication.delayCall += () => EditorApplication.isPlaying = true;
            return _status = "Entering Play mode; poll TestStatus";
        }

        static string StartRunner()
        {
            if (_runner != null) Object.DestroyImmediate(_runner.gameObject);
            var go = new GameObject("BreakawayHopperPivotTest") { hideFlags = HideFlags.DontSave };
            Object.DontDestroyOnLoad(go);
            _runner = go.AddComponent<HopperTestRunner>();
            return _status = "Test started";
        }

        class HopperTestRunner : MonoBehaviour
        {
            public string status = "starting";
            readonly StringBuilder _log = new StringBuilder();

            void Start() => StartCoroutine(Run());

            static void KeepMatchEnabled()
            {
                Time.timeScale = 1f;   // the game holds time at 0 until a match starts
                if (BaseGameManager.Instance == null) return;
                var tm = BaseGameManager.Instance.GetComponent<BaseTimerManager>();
                if (tm == null) return;
                tm.PauseTimer();
                typeof(BaseTimerManager).GetProperty("Timer")?.SetValue(tm, 155f);
                typeof(BaseTimerManager).GetProperty("CurrentGameState")?.SetValue(tm, GameState.Auto);
                typeof(BaseTimerManager).GetProperty("CurrentRobotState")?.SetValue(tm, RobotState.Enabled);
            }

            IEnumerator Run()
            {
                status = "waiting for managers";
                float deadline = Time.realtimeSinceStartup + 25f;
                while ((BaseGameManager.Instance == null || FindFirstObjectByType<RobotSpawnController>() == null) && Time.realtimeSinceStartup < deadline) yield return null;
                var rsc = FindFirstObjectByType<RobotSpawnController>();
                if (rsc == null) { Finish("ERROR no RobotSpawnController"); yield break; }
                var meta = AssetDatabase.LoadAssetAtPath<RobotMetadataSO>(AssetPath);
                while (!rsc.EditorWaitingForInitialSpawn && !rsc.EditorInitialSpawnComplete && Time.realtimeSinceStartup < deadline) yield return null;
                if (FindFirstObjectByType<Breakaway>() == null || rsc.EditorRobotOverride != meta)
                {
                    status = "switching robot to Breakaway";
                    if (!rsc.EditorTrySwitchRobot(meta, 0, out string err)) { Finish("ERROR EditorTrySwitchRobot: " + err); yield break; }
                    yield return null;
                    while (BaseGameManager.Instance.IsResetting && Time.realtimeSinceStartup < deadline + 20f) yield return null;
                }
                while ((FindFirstObjectByType<Breakaway>() == null || !rsc.EditorInitialSpawnComplete) && Time.realtimeSinceStartup < deadline + 20f) yield return null;
                var robot = FindFirstObjectByType<Breakaway>();
                if (robot == null) { Finish("ERROR Breakaway did not spawn"); yield break; }
                yield return new WaitForSeconds(0.5f);

                var t = typeof(Breakaway);
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
                var deployedF = t.GetField("_intakeDeployed", F);
                FieldInfo gjF(string n) => typeof(GenericJoint).GetField(n, F);
                var hopJoint = (Component)t.GetField("hopperJoint", F).GetValue(robot);
                var armJoint = (Component)t.GetField("intakeJoint", F).GetValue(robot);
                var armAngle = t.GetMethod("ArmAngle", F);
                var hopAngle = t.GetMethod("HopperAngle", F);
                Transform R = robot.transform, hop = hopJoint.transform;
                Vector3 pivotStart = R.InverseTransformPoint(hop.position);
                float maxDrift = 0f;

                float t0 = Time.time;
                void Sample(string phase)
                {
                    float drift = (R.InverseTransformPoint(hop.position) - pivotStart).magnitude;
                    maxDrift = Mathf.Max(maxDrift, drift);
                    var gj = (GenericJoint)hopJoint;
                    var cjh = hop.GetComponent<ConfigurableJoint>();
                    var rbh = hop.GetComponent<Rigidbody>();
                    _log.AppendLine($"{Time.time - t0,5:F2} {phase,-8} arm {(float)armAngle.Invoke(robot, null),7:F1}  hopper {(float)hopAngle.Invoke(robot, null),7:F1}  " +
                                    $"pivot drift {drift * 1000f:F1}mm | gj cur {(float)gjF("CurrentValue").GetValue(gj):F1} tgt {(float)gjF("TargetValue").GetValue(gj):F1} out {(float)gjF("OutputValue").GetValue(gj):F2} " +
                                    $"| cj angX {cjh.angularXMotion} tav {cjh.targetAngularVelocity.x:F2} damper {cjh.angularXDrive.positionDamper:F0} max {cjh.angularXDrive.maximumForce:G3} " +
                                    $"| rb w {rbh.angularVelocity.magnitude:F2} kin {rbh.isKinematic} cons {rbh.constraints}");
                }
                IEnumerator Hold(string phase, float seconds, System.Action each = null)
                {
                    status = phase;
                    float end = Time.time + seconds, next = 0f;
                    while (Time.time < end)
                    {
                        KeepMatchEnabled();
                        each?.Invoke();
                        if (Time.time >= next) { Sample(phase); next = Time.time + 0.05f; }
                        yield return new WaitForFixedUpdate();
                    }
                }
                // mesh data is not readable in Play mode, so the live robot is shot with a temporary orthographic camera
                // from its right side (forward to the right, as in RenderSide), clipped to a slab around the robot
                void Snap(string name)
                {
                    var go = new GameObject("BreakawayHopperPivotCam") { hideFlags = HideFlags.DontSave };
                    RenderTexture rt = null;
                    try
                    {
                        var cam = go.AddComponent<Camera>();
                        cam.orthographic = true;
                        cam.orthographicSize = 0.45f;
                        go.transform.SetPositionAndRotation(R.TransformPoint(new Vector3(2f, 0.4f, 0.12f)), Quaternion.LookRotation(-R.right, R.up));
                        cam.nearClipPlane = 1.35f; cam.farClipPlane = 2.65f;
                        cam.clearFlags = CameraClearFlags.SolidColor;
                        cam.backgroundColor = Color.white;
                        rt = new RenderTexture(1440, 900, 24);
                        cam.targetTexture = rt;
                        cam.aspect = 1.6f;
                        cam.Render();
                        var prev = RenderTexture.active;
                        RenderTexture.active = rt;
                        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                        tex.Apply();
                        RenderTexture.active = prev;
                        Directory.CreateDirectory(OutDir);
                        File.WriteAllBytes(OutDir + name + ".png", tex.EncodeToPNG());
                        Object.Destroy(tex);
                    }
                    catch (System.Exception e) { _log.AppendLine($"snapshot {name} failed: {e.Message}"); }
                    finally
                    {
                        if (rt != null) { rt.Release(); Object.Destroy(rt); }
                        Object.Destroy(go);
                    }
                }

                // the spawn can be under a trench: move the robot (frozen) to the nearest spot where a robot-sized box
                // with headroom overlaps no field geometry
                {
                    int fieldMask = LayerMask.GetMask("Field");
                    Quaternion yaw = Quaternion.Euler(0f, R.eulerAngles.y, 0f);
                    Vector3 start = R.position, best = start;
                    bool found = false;
                    for (int ring = 0; ring <= 10 && !found; ring++)
                    for (int k = 0; k < Mathf.Max(1, ring * 8) && !found; k++)
                    {
                        float a = k * Mathf.PI * 2f / Mathf.Max(1, ring * 8);
                        Vector3 c = start + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * (ring * 0.5f);
                        if (Physics.OverlapBox(c + Vector3.up * 0.5f, new Vector3(0.6f, 0.42f, 0.75f), yaw, fieldMask, QueryTriggerInteraction.Ignore).Length == 0)
                        { best = c; found = true; }
                    }
                    var bodies = robot.GetComponentsInChildren<Rigidbody>(true);
                    var rel = bodies.Select(b => (b, p: R.InverseTransformPoint(b.position), r: Quaternion.Inverse(R.rotation) * b.rotation)).ToList();
                    R.position = best;
                    foreach (var (b, p, r) in rel)
                    {
                        b.velocity = Vector3.zero; b.angularVelocity = Vector3.zero;
                        b.position = R.TransformPoint(p); b.rotation = R.rotation * r;
                        b.transform.SetPositionAndRotation(b.position, b.rotation);
                    }
                    robot.GetComponent<Rigidbody>().constraints = RigidbodyConstraints.FreezeAll;
                    Physics.SyncTransforms();
                    _log.AppendLine($"robot moved {(best - start).magnitude:F2} m from the spawn {(found ? "to a clear spot" : "(no clear spot found)")} {best}");
                    // the walls may have been knocked back at the spawn: put them back on their stowed pose
                    hop.localRotation = Quaternion.AngleAxis((float)t.GetField("hopperPrefabAngle", F).GetValue(robot), Vector3.right);
                    hop.GetComponent<Rigidbody>().rotation = hop.rotation;
                    yield return new WaitForFixedUpdate();
                }
                // what could hold the hopper: joints on it, extra bodies under it, overlaps that are not ignored
                var hopRb = hop.GetComponent<Rigidbody>();
                foreach (var j in FindObjectsByType<Joint>(FindObjectsSortMode.None))
                    if (j.connectedBody == hopRb || (j.GetComponent<Rigidbody>() == hopRb))
                        _log.AppendLine($"joint {j.GetType().Name} on {j.name} connected {(j.connectedBody ? j.connectedBody.name : "none")}");
                foreach (var b in hop.GetComponentsInChildren<Rigidbody>(true))
                    if (b != hopRb) _log.AppendLine($"extra rigidbody under hopper: {PathOf(b.transform, R)} kinematic {b.isKinematic}");
                var hopCols = hop.GetComponentsInChildren<Collider>(true);
                _log.AppendLine($"hopper colliders {hopCols.Length}, attached to hopper body {hopCols.Count(c => c.attachedRigidbody == hopRb)}");
                foreach (var c in hopCols)
                {
                    if (!c.enabled || !c.gameObject.activeInHierarchy) continue;
                    if (c.attachedRigidbody != hopRb) _log.AppendLine($"  {PathOf(c.transform, R)} attached to {(c.attachedRigidbody ? c.attachedRigidbody.name : "none")}");
                    foreach (var o in Physics.OverlapBox(c.bounds.center, c.bounds.extents + Vector3.one * 0.005f, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore))
                    {
                        if (o.transform.IsChildOf(hop) || Physics.GetIgnoreCollision(c, o)) continue;
                        if (Physics.GetIgnoreLayerCollision(c.gameObject.layer, o.gameObject.layer)) continue;
                        if (Physics.ComputePenetration(c, c.transform.position, c.transform.rotation, o, o.transform.position, o.transform.rotation, out _, out float d))
                            _log.AppendLine($"  {c.name} [{LayerMask.LayerToName(c.gameObject.layer)}] touches {PathOf(o.transform, o.transform.root)} [{LayerMask.LayerToName(o.gameObject.layer)}] by {d * 1000f:F1}mm");
                    }
                }
                yield return Hold("stowed", 1f);
                Snap("play_1_stowed");
                deployedF.SetValue(robot, true);
                yield return Hold("deploy", 0.25f);
                Snap("play_2_deploying");
                yield return Hold("deploy", 1.75f);
                Snap("play_3_deployed");
                float hopDeployed = (float)hopAngle.Invoke(robot, null);
                deployedF.SetValue(robot, false);
                yield return Hold("restow", 0.4f);
                Snap("play_4_restowing");
                yield return Hold("restow", 1.6f);
                Snap("play_5_restowed");
                Finish($"done: hopper {hopDeployed:F1} deg deployed, {(float)hopAngle.Invoke(robot, null):F1} deg after the re-stow (arm {(float)armAngle.Invoke(robot, null):F1}), max pivot drift {maxDrift * 1000f:F1}mm");
            }

            void Finish(string result)
            {
                status = result;
                _status = result;
                Directory.CreateDirectory(OutDir);
                File.WriteAllText(OutDir + "play_test.txt", result + "\n" + _log);
            }
        }
    }
}
