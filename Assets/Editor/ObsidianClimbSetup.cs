// Builds the "Obsidian L3 Climb" alternate of FRC 5454 Obsidian: a separate prefab (ObsidianClimb/ObsidianClimb.prefab)
// running its own script (ObsidianClimb.cs) with the elevator climber from "Elevator Climb Assembly" (glTF converted to
// "Elevator Climb Assembly L3.fbx"). The main Obsidian prefab, script and menu/spawn prefabs are only read, never
// written; Obsidian.asset only gains the alternate-robot entry.
// Run from Tools > Modding > Obsidian Climb: Build Alternate, or the UnityLive bridge:
// MoSim.EditorTools.ObsidianClimbSetup.BuildAlternate
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace MoSim.EditorTools
{
    internal static class ObsidianClimbSetup
    {
        const string MainDir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/";
        const string MainPrefab = MainDir + "Obsidian.prefab";
        const string MainMetadata = MainDir + "Obsidian.asset";
        const string Dir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/ObsidianClimb/";
        const string AltPrefab = Dir + "ObsidianClimb.prefab";
        const string AltMenu = Dir + "ObsidianClimbMainMenu.prefab";
        const string AltSpawn = Dir + "ObsidianClimbSpawnSelect.prefab";
        const string AltScript = Dir + "ObsidianClimb.cs";
        const string ClimberFbx = Dir + "Elevator Climb Assembly L3.fbx";
        const string ClimbCard = Dir + "TutorialCards/TutorialCard Climb L3.prefab";
        const string VariantName = "Obsidian L3 Climb";

        const float In = 0.0254f;
        const float HookStroke = 3f * In;        // slot length the hooks slide out

        // The hook's side profile as convex pieces: (inches in from the claw tip, inches up from the bottom) pairs, from
        // the CAD part's outline. The slanted top face runs from the tip (0, 0.5) up to the peak (1.75, 2.55); the claw
        // notch underneath is the gap between the finger (pieces 1-3) and the inner tab (piece 6), open below 0.95".
        static readonly float[][] HookProfile =
        {
            new[] { 0f, 0f, 0.28f, 0.3f, 0.35f, 0.5f, 0f, 0.5f },
            new[] { 0f, 0.5f, 0.35f, 0.5f, 0.63f, 0.8f, 0.24f, 0.8f },
            new[] { 0.24f, 0.8f, 0.63f, 0.8f, 1.0f, 0.95f, 0.37f, 0.95f },
            new[] { 0.37f, 0.95f, 6.6f, 0.95f, 6.6f, 1.9f, 1.17f, 1.9f },
            new[] { 1.17f, 1.9f, 2.02f, 1.9f, 1.94f, 2.45f, 1.75f, 2.55f },
            new[] { 1.99f, 0.3f, 2.44f, 0.3f, 2.79f, 0.65f, 2.79f, 0.95f, 1.3f, 0.95f },
            new[] { 2.79f, 0.68f, 6.4f, 0.68f, 6.6f, 0.95f, 2.79f, 0.95f },
        };
        const float HookColliderHalfThickness = 0.25f * In;   // the plate is 1/4"; colliders are 1/2" so rungs can't slip past
        const string HookMeshes = Dir + "Hook Colliders.asset";

        // bracket parts that exist in both the old climber (main prefab) and the new CAD: (main prefab name, new CAD name)
        static readonly (string main, string cad)[] AlignParts =
        {
            ("Part 5", "Part 5"), ("Part 3.002", "Part 3.001"), ("Part 7", "Part 7"), ("Part 4.001", "Part 4"), ("Part 6", "Part 6"),
        };

        static List<Mesh> HookPieceMeshes(StringBuilder log)
        {
            AssetDatabase.DeleteAsset(HookMeshes);
            var meshes = new List<Mesh>();
            for (int i = 0; i < HookProfile.Length; i++)
            {
                float[] p = HookProfile[i];
                int n = p.Length / 2;
                var verts = new List<Vector3>();
                var tris = new List<int>();
                for (int s = 0; s < 2; s++)
                    for (int k = 0; k < n; k++)
                        verts.Add(new Vector3(s == 0 ? -HookColliderHalfThickness : HookColliderHalfThickness, p[2 * k + 1] * In, -p[2 * k] * In));
                for (int k = 1; k < n - 1; k++) { tris.AddRange(new[] { 0, k + 1, k }); tris.AddRange(new[] { n, n + k, n + k + 1 }); }
                for (int k = 0; k < n; k++)
                {
                    int a = k, b = (k + 1) % n;
                    tris.AddRange(new[] { a, b, n + b });
                    tris.AddRange(new[] { a, n + b, n + a });
                }
                var m = new Mesh { name = "Hook Collider " + (i + 1) };
                m.SetVertices(verts);
                m.SetTriangles(tris, 0);
                m.RecalculateBounds();
                m.RecalculateNormals();
                if (i == 0) AssetDatabase.CreateAsset(m, HookMeshes);
                else AssetDatabase.AddObjectToAsset(m, HookMeshes);
                meshes.Add(m);
            }
            AssetDatabase.SaveAssets();
            log.AppendLine($"hook colliders: {meshes.Count} convex pieces ({HookMeshes})");
            return meshes;
        }

        [MenuItem("Tools/Modding/Obsidian Climb: Build Alternate")]
        static void Menu() => Debug.Log("[ObsidianClimbSetup]\n" + BuildAlternate());

        public static string BuildAlternate()
        {
            if (EditorApplication.isPlaying) return "ERROR: exit Play Mode first";
            var log = new StringBuilder();
            var script = AssetDatabase.LoadAssetAtPath<MonoScript>(AltScript);
            if (script == null || script.GetClass() == null) return "ERROR: " + AltScript + " is missing or not compiled";
            AssetDatabase.ImportAsset(ClimberFbx, ImportAssetOptions.ForceSynchronousImport);
            var fbx = AssetDatabase.LoadAssetAtPath<GameObject>(ClimberFbx);
            if (fbx == null) return "ERROR: missing " + ClimberFbx;

            if (AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab) != null) AssetDatabase.DeleteAsset(AltPrefab);
            if (!AssetDatabase.CopyAsset(MainPrefab, AltPrefab)) return "ERROR: copy failed";

            GameObject root = PrefabUtility.LoadPrefabContents(AltPrefab);
            try
            {
                root.name = "ObsidianClimb";
                var rt = root.transform;

                // 1. script swap: keep every serialized value the two classes share
                var old = root.GetComponents<MonoBehaviour>().First(m => m && m.GetType().Name == "Obsidian");
                var oldSo = new SerializedObject(old);
                oldSo.FindProperty("m_Script").objectReferenceValue = script;
                oldSo.ApplyModifiedPropertiesWithoutUndo();
                var robot = root.GetComponents<MonoBehaviour>().First(m => m && m.GetType().Name == "ObsidianClimb");
                log.AppendLine("script -> ObsidianClimb");

                // 2. measure the old climber's bracket, then remove the old climber model and its carriage joint
                var climber = rt.Find("Climber");
                var targets = new Dictionary<string, Vector3>();
                foreach (var (main, _) in AlignParts)
                {
                    var t = climber.GetComponentsInChildren<MeshFilter>(true).FirstOrDefault(f => f.name == main);
                    if (t == null) return "ERROR: old bracket part missing: " + main;
                    targets[main] = rt.InverseTransformPoint(MeshCenter(t));
                }
                var oldCarriage = rt.Find("Climber Offset");
                if (oldCarriage != null)
                {
                    foreach (var refd in ReferencesInto(root, oldCarriage))
                        log.AppendLine("  note: reference into old carriage removed: " + refd);
                    Object.DestroyImmediate(oldCarriage.gameObject);
                }
                var oldModel = climber.Find("Model");
                if (oldModel != null) Object.DestroyImmediate(oldModel.gameObject);
                foreach (var (main, _) in AlignParts)
                {
                    var t = climber.Find(main);
                    if (t != null) Object.DestroyImmediate(t.gameObject);
                }

                // 3. new model under Climber/Model, aligned on the bracket parts
                var model = (GameObject)PrefabUtility.InstantiatePrefab(fbx, climber);
                PrefabUtility.UnpackPrefabInstance(model, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
                model.name = "Model";
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                var mf = model.GetComponentsInChildren<MeshFilter>(true);
                MeshFilter Cad(string n) => mf.FirstOrDefault(f => f.name == n);
                foreach (var (_, cad) in AlignParts) if (Cad(cad) == null) return "ERROR: new CAD part missing: " + cad;

                Vector3 S(int i) => rt.InverseTransformPoint(MeshCenter(Cad(AlignParts[i].cad)));
                Vector3 T(int i) => targets[AlignParts[i].main];
                float scale = (T(1) - T(0)).magnitude / Mathf.Max(1e-6f, (S(1) - S(0)).magnitude);
                if (Mathf.Abs(scale - 1f) > 0.02f) { model.transform.localScale *= scale; log.AppendLine($"model scaled x{scale:F4}"); }
                Quaternion rot = Frame(T(0), T(1), T(2)) * Quaternion.Inverse(Frame(S(0), S(1), S(2)));
                model.transform.rotation = rt.rotation * rot * Quaternion.Inverse(rt.rotation) * model.transform.rotation;
                model.transform.position += rt.TransformPoint(T(0)) - rt.TransformPoint(S(0));
                float worst = 0f;
                for (int i = 0; i < AlignParts.Length; i++) worst = Mathf.Max(worst, (S(i) - T(i)).magnitude);
                log.AppendLine($"climber aligned on {AlignParts.Length} bracket parts, worst error {worst * 1000f:F1} mm");
                if (worst > 0.005f) log.AppendLine("ERROR: bracket alignment off by more than 5 mm");

                // climber frame (robot-local): lateral = Part 5 -> Part 3, up = robot up, out = robot -Z (the hook claws)
                Vector3 lat = (T(1) - T(0)).normalized;
                Vector3 mid = 0.5f * (T(0) + T(1));
                float baseY = T(0).y - 14.5f * In;   // bracket part centre is 14.5" up the stage
                Vector3 outDir = Vector3.back;

                // 4. split into fixed stage, carriage and hooks
                var carriage = new GameObject("Carriage").transform;
                carriage.SetParent(model.transform, false);
                var hooks = new List<Transform>();
                int carriageParts = 0;
                foreach (var r in model.GetComponentsInChildren<MeshRenderer>(true))
                {
                    Bounds b = LocalBounds(rt, r);
                    float latMax = Mathf.Max(Mathf.Abs(Vector3.Dot(b.min - mid, lat)), Mathf.Abs(Vector3.Dot(b.max - mid, lat)));
                    float uMin = b.min.y - baseY, uMax = b.max.y - baseY;
                    if (r.name.StartsWith("Hook")) { hooks.Add(r.transform); continue; }
                    if (latMax <= 2.2f * In && uMin >= 3.9f * In && uMax <= 19.5f * In)
                    {
                        Transform top = TopUnder(r.transform, model.transform);
                        top.SetParent(carriage, true);
                        carriageParts++;
                    }
                }
                log.AppendLine($"carriage: {carriageParts} parts; hooks found: {hooks.Count}");
                if (hooks.Count != 8) log.AppendLine("ERROR: expected 8 hooks");

                // hooks: normalise every hook to the slid-in pose (the CAD has some popped out), group by stage and level
                float ClawTip(Transform h) => -LocalBounds(rt, h.GetComponent<Renderer>()).min.z;   // how far out along -Z
                float minOutAll = hooks.Min(ClawTip);
                var groups = new Dictionary<string, List<Transform>>
                {
                    ["Fixed Top"] = new List<Transform>(), ["Fixed Mid"] = new List<Transform>(),
                    ["Carriage Top"] = new List<Transform>(), ["Carriage Mid"] = new List<Transform>(),
                };
                float allHookU = hooks.Average(h => LocalBounds(rt, h.GetComponent<Renderer>()).center.y);
                foreach (var h in hooks)
                {
                    Transform top = TopUnder(h, model.transform);
                    if (ClawTip(h) - minOutAll > 1.5f * In) top.position -= rt.TransformDirection(outDir) * HookStroke;
                    Bounds b = LocalBounds(rt, h.GetComponent<Renderer>());
                    bool onCarriage = Mathf.Abs(Vector3.Dot(b.center - mid, lat)) < 2.2f * In;
                    bool isTop = b.center.y > allHookU;
                    string key = (onCarriage ? "Carriage" : "Fixed") + (isTop ? " Top" : " Mid");
                    groups[key].Add(top);
                    top.SetParent(onCarriage ? carriage : model.transform, true);
                    top.name = "Hook " + key + " " + groups[key].Count;
                }

                foreach (var kv in groups)
                {
                    if (kv.Value.Count == 0) { log.AppendLine("ERROR: no hooks in " + kv.Key); continue; }
                    float y = kv.Value.Average(h => LocalBounds(rt, h.GetComponentInChildren<Renderer>()).min.y);
                    log.AppendLine($"  {kv.Key}: {kv.Value.Count} hooks, bottom {(y - baseY) / In:F2}\" up the climber");
                }

                // The old climber's colliders under Climber are all on inactive objects, so the new climber needs its
                // own: a box fitted to each part over 2" (tubes, plates, gearbox; carriage ones ride the carriage).
                // The hooks get their real profile instead (below). Brackets reaching forward into the robot (centre z > -0.24 m) are left out so they can't
                // snag fuel in the hopper.
                foreach (var c in model.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(c);
                int layer = climber.gameObject.layer;
                foreach (var t in model.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
                int boxes = 0;
                foreach (var cmf in model.GetComponentsInChildren<MeshFilter>(true))
                {
                    var cmr = cmf.GetComponent<MeshRenderer>();
                    if (cmr == null || cmf.sharedMesh == null) continue;
                    if (cmf.GetComponentsInParent<Transform>(true).Any(p => p.name.StartsWith("Hook "))) continue;
                    Bounds cwb = cmr.bounds;
                    if (Mathf.Max(cwb.size.x, cwb.size.y, cwb.size.z) < 2f * In) continue;
                    if (rt.InverseTransformPoint(cwb.center).z > -0.24f) continue;
                    if (rt.InverseTransformPoint(cwb.min).y < 0.02f) continue;   // bottom plates at carpet level would drag
                    var cbox = cmf.gameObject.AddComponent<BoxCollider>();
                    Bounds cmb = cmf.sharedMesh.bounds;
                    cbox.center = cmb.center;
                    Vector3 csz = cmb.size, cls = cmf.transform.lossyScale;
                    float cmin = 0.12f * In;   // thin plates get some thickness
                    cbox.size = new Vector3(Mathf.Max(csz.x, cmin / Mathf.Max(Mathf.Abs(cls.x), 1e-6f)),
                                           Mathf.Max(csz.y, cmin / Mathf.Max(Mathf.Abs(cls.y), 1e-6f)),
                                           Mathf.Max(csz.z, cmin / Mathf.Max(Mathf.Abs(cls.z), 1e-6f)));
                    boxes++;
                }
                log.AppendLine($"climber colliders: {boxes} boxes");

                // hook colliders: the hook's side profile (slanted top face, claw notch underneath) as convex pieces on a
                // "Hook Frame" at each hook's claw tip and bottom in the slid-in pose: +Z out of the robot, +Y up
                var pieces = HookPieceMeshes(log);
                foreach (var kv in groups)
                    foreach (var h in kv.Value)
                    {
                        Bounds b = LocalBounds(rt, h.GetComponentInChildren<Renderer>());
                        var frame = new GameObject("Hook Frame").transform;
                        frame.SetParent(h, false);
                        frame.position = rt.TransformPoint(new Vector3(b.center.x, b.min.y, b.min.z));
                        frame.rotation = rt.rotation * Quaternion.LookRotation(Vector3.back, Vector3.up);
                        frame.gameObject.layer = layer;
                        foreach (var m in pieces)
                        {
                            var mc = frame.gameObject.AddComponent<MeshCollider>();
                            mc.sharedMesh = m;
                            mc.convex = true;
                        }
                    }

                // 5. wire the script
                var so = new SerializedObject(robot);
                so.FindProperty("climberCarriage").objectReferenceValue = carriage;
                void Arr(string prop, List<Transform> list)
                {
                    var p = so.FindProperty(prop);
                    p.arraySize = list.Count;
                    for (int i = 0; i < list.Count; i++) p.GetArrayElementAtIndex(i).objectReferenceValue = list[i];
                }
                Arr("fixedTopHooks", groups["Fixed Top"]);
                Arr("fixedMidHooks", groups["Fixed Mid"]);
                Arr("carriageTopHooks", groups["Carriage Top"]);
                Arr("carriageMidHooks", groups["Carriage Mid"]);
                so.ApplyModifiedPropertiesWithoutUndo();

                var missing = MissingReferences(root);
                foreach (var m in missing) log.AppendLine("  missing reference: " + m);

                if (PrefabUtility.SaveAsPrefabAsset(root, AltPrefab) == null) return "ERROR: save failed\n" + log;
                log.AppendLine("saved " + AltPrefab);
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }

            var menu = BuildMenuPrefab(log);
            var spawn = BuildSpawnSelectPrefab(log);
            RegisterVariant(menu, spawn, log);
            AssetDatabase.SaveAssets();
            return log.ToString().TrimEnd();
        }

        // ---------- helpers ----------

        static Vector3 MeshCenter(MeshFilter f) => f.transform.TransformPoint(f.sharedMesh.bounds.center);

        static Quaternion Frame(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 x = (b - a).normalized;
            Vector3 z = Vector3.Cross(x, c - a).normalized;
            return Quaternion.LookRotation(z, Vector3.Cross(z, x));
        }

        static Bounds LocalBounds(Transform space, Renderer r)
        {
            var f = r.GetComponent<MeshFilter>();
            Bounds mb = f != null && f.sharedMesh != null ? f.sharedMesh.bounds : new Bounds(Vector3.zero, Vector3.zero);
            bool any = false;
            Bounds res = default;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) != 0 ? mb.max.x : mb.min.x, (i & 2) != 0 ? mb.max.y : mb.min.y, (i & 4) != 0 ? mb.max.z : mb.min.z);
                Vector3 p = space.InverseTransformPoint(r.transform.TransformPoint(corner));
                if (!any) { res = new Bounds(p, Vector3.zero); any = true; } else res.Encapsulate(p);
            }
            return res;
        }

        /// <summary>FBX parts come as "occurrence of X" / X pairs: the pair's top node.</summary>
        static Transform TopUnder(Transform t, Transform root)
        {
            // the part's own node: its "occurrence of X" wrapper if it has one, never a whole sub-assembly
            return t.parent != null && t.parent != root && t.parent.name.StartsWith("occurrence of") ? t.parent : t;
        }

        static IEnumerable<string> ReferencesInto(GameObject root, Transform sub)
        {
            foreach (var c in root.GetComponentsInChildren<Component>(true))
            {
                if (c == null || c.transform.IsChildOf(sub)) continue;
                var so = new SerializedObject(c);
                var it = so.GetIterator();
                while (it.NextVisible(true))
                {
                    if (it.propertyType != SerializedPropertyType.ObjectReference || it.objectReferenceValue == null) continue;
                    Transform t = it.objectReferenceValue is Component oc ? oc.transform : it.objectReferenceValue is GameObject og ? og.transform : null;
                    if (t != null && t.IsChildOf(sub)) yield return $"{c.name}.{c.GetType().Name}.{it.propertyPath}";
                }
            }
        }

        static List<string> MissingReferences(GameObject root)
        {
            var res = new List<string>();
            foreach (var c in root.GetComponentsInChildren<Component>(true))
            {
                if (c == null) { res.Add("missing script"); continue; }
                var so = new SerializedObject(c);
                var it = so.GetIterator();
                while (it.NextVisible(true))
                    if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue == null && it.objectReferenceInstanceIDValue != 0)
                        res.Add($"{c.name}.{c.GetType().Name}.{it.propertyPath}");
            }
            return res;
        }

        static void StowIntake(GameObject root)
        {
            var robot = root.GetComponents<MonoBehaviour>().FirstOrDefault(m => m && m.GetType().Name == "ObsidianClimb");
            if (robot == null) return;
            var so = new SerializedObject(robot);
            float stowedInches = so.FindProperty("intakeStowedDistance")?.floatValue ?? -9.5f;
            if (so.FindProperty("intakeJoint")?.objectReferenceValue is Component intakeJoint)
                intakeJoint.transform.localPosition += Vector3.forward * (stowedInches * In);
        }

        static GameObject BuildMenuPrefab(StringBuilder log)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(AltPrefab);
            try
            {
                root.name = "ObsidianClimbMainMenu";
                StowIntake(root);
                StripComponents(root, false);
                if (root.GetComponent<Animator>() == null) root.AddComponent<Animator>();
                var saved = PrefabUtility.SaveAsPrefabAsset(root, AltMenu);
                log.AppendLine(saved ? "saved " + AltMenu : "ERROR failed to save " + AltMenu);
                return saved;
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        static GameObject BuildSpawnSelectPrefab(StringBuilder log)
        {
            GameObject root = PrefabUtility.LoadPrefabContents(AltPrefab);
            try
            {
                root.name = "ObsidianClimbSpawnSelect";
                StowIntake(root);
                MeshRenderer[] bumperMeshes = new MeshRenderer[0];
                int materialIndex = 0;
                var robotBase = root.GetComponent<RobotFramework.RobotBase>();
                if (robotBase != null)
                {
                    var so = new SerializedObject(robotBase);
                    var meshes = so.FindProperty("bumpers.bumperMeshes");
                    if (meshes != null)
                    {
                        bumperMeshes = new MeshRenderer[meshes.arraySize];
                        for (int i = 0; i < meshes.arraySize; i++) bumperMeshes[i] = meshes.GetArrayElementAtIndex(i).objectReferenceValue as MeshRenderer;
                    }
                    var mi = so.FindProperty("bumpers.materialIndex");
                    if (mi != null) materialIndex = mi.intValue;
                }
                StripComponents(root, true);
                foreach (var col in root.GetComponentsInChildren<Collider>(true))
                {
                    if (col == null) continue;
                    if (col.isTrigger) Object.DestroyImmediate(col);
                    else if (col is MeshCollider mc && !mc.convex) mc.convex = true;
                }
                root.tag = "BlueRobot";
                int robotLayer = LayerMask.NameToLayer("Robot");
                if (robotLayer >= 0) foreach (var t in root.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = robotLayer;
                var rb = root.GetComponent<Rigidbody>();
                if (rb == null) rb = root.AddComponent<Rigidbody>();
                rb.mass = 98f; rb.drag = 4f; rb.angularDrag = 5f; rb.useGravity = true; rb.isKinematic = false;
                rb.constraints = RigidbodyConstraints.None;
                var settings = root.GetComponent<RobotFramework.SpawnpointSelectionSettings>();
                if (settings == null) settings = root.AddComponent<RobotFramework.SpawnpointSelectionSettings>();
                settings.bumperMeshes = bumperMeshes;
                settings.materialIndex = materialIndex;
                foreach (var mr in bumperMeshes)
                {
                    if (mr == null) continue;
                    mr.gameObject.tag = "Bumpers";
                    if (mr.GetComponent<Collider>() == null)
                    {
                        var box = mr.gameObject.AddComponent<BoxCollider>();
                        var filter = mr.GetComponent<MeshFilter>();
                        var mesh = filter != null ? filter.sharedMesh : null;
                        if (mesh != null) { box.center = mesh.bounds.center; box.size = mesh.bounds.size; }
                    }
                }
                var saved = PrefabUtility.SaveAsPrefabAsset(root, AltSpawn);
                log.AppendLine(saved ? "saved " + AltSpawn : "ERROR failed to save " + AltSpawn);
                return saved;
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        static void StripComponents(GameObject root, bool keepColliders)
        {
            var remaining = new List<Component>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                foreach (var c in t.GetComponents<Component>())
                {
                    if (c == null) continue;
                    bool keep = c is Transform || c is MeshFilter || c is Renderer || c is LODGroup;
                    if (!keep && keepColliders && !(c is WheelCollider)) keep = c is Collider;
                    if (!keep) remaining.Add(c);
                }
            for (int pass = 0; pass < 8 && remaining.Count > 0; pass++)
            {
                bool removed = false;
                for (int i = remaining.Count - 1; i >= 0; i--)
                {
                    var c = remaining[i];
                    if (c == null) { remaining.RemoveAt(i); continue; }
                    if (RequiredByOther(c)) continue;
                    if (c is Rigidbody rb && root.GetComponentsInChildren<Joint>(true).Any(j => j && (j.connectedBody == rb || j.gameObject == rb.gameObject))) continue;
                    Object.DestroyImmediate(c);
                    remaining.RemoveAt(i);
                    removed = true;
                }
                if (!removed) break;
            }
        }

        static bool RequiredByOther(Component component)
        {
            var type = component.GetType();
            foreach (var other in component.GetComponents<Component>())
            {
                if (other == null || other == component) continue;
                foreach (RequireComponent req in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                    if ((req.m_Type0 != null && req.m_Type0.IsAssignableFrom(type)) || (req.m_Type1 != null && req.m_Type1.IsAssignableFrom(type)) ||
                        (req.m_Type2 != null && req.m_Type2.IsAssignableFrom(type)))
                        return true;
            }
            return false;
        }

        /// <summary>Adds (or refreshes) the alternate entry on Obsidian.asset; the main robot entry is left alone.</summary>
        static void RegisterVariant(GameObject menu, GameObject spawn, StringBuilder log)
        {
            var meta = AssetDatabase.LoadAssetAtPath<ScriptableObject>(MainMetadata);
            var so = new SerializedObject(meta);
            var alts = so.FindProperty("alternateRobots");
            int idx = -1;
            for (int i = 0; i < alts.arraySize; i++)
                if (alts.GetArrayElementAtIndex(i).FindPropertyRelative("displayName").stringValue == VariantName) idx = i;
            if (idx < 0) { idx = alts.arraySize; alts.arraySize++; }
            var v = alts.GetArrayElementAtIndex(idx);
            v.FindPropertyRelative("displayName").stringValue = VariantName;
            v.FindPropertyRelative("robotPrefab").objectReferenceValue = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab);
            v.FindPropertyRelative("mainMenuPrefab").objectReferenceValue = menu;
            v.FindPropertyRelative("spawnSelectionPrefab").objectReferenceValue = spawn;
            v.FindPropertyRelative("preloadGamePiece").objectReferenceValue = so.FindProperty("mainRobot.preloadGamePiece").objectReferenceValue;
            var mainCards = so.FindProperty("mainRobot.tutorialCards");
            var cards = v.FindPropertyRelative("tutorialCards");
            cards.arraySize = mainCards.arraySize;
            for (int i = 0; i < mainCards.arraySize; i++) cards.GetArrayElementAtIndex(i).objectReferenceValue = mainCards.GetArrayElementAtIndex(i).objectReferenceValue;
            var card = AssetDatabase.LoadAssetAtPath<GameObject>(ClimbCard);
            if (card != null && cards.arraySize > 0) cards.GetArrayElementAtIndex(0).objectReferenceValue = card;   // card 1 was "climb on the side"
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(meta);
            log.AppendLine($"registered alternate '{VariantName}' on {MainMetadata} (alternate #{idx + 1})");
        }

        // ---------- play-mode test helpers (UnityLive bridge) ----------

        static MonoBehaviour TestRobot() => Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None).FirstOrDefault(m => m.GetType().Name == "ObsidianClimb");

        /// <summary>Play mode: spawns the alternate with its back to the red tower, centred on the rungs, hooks just in front.</summary>
        public static string TestSpawnAtTower()
        {
            if (!EditorApplication.isPlaying) return "ERROR: enter Play Mode first";
            var old = TestRobot();
            if (old != null) Object.Destroy(old.gameObject);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab);
            var rung = Object.FindObjectsByType<CapsuleCollider>(FindObjectsSortMode.None)
                .Where(c => c.name.Contains("Tower Rung")).OrderBy(c => c.bounds.center.x).First();   // red tower is at -x
            Vector3 rc = rung.bounds.center;
            // robot faces +x (away from the tower), so its back (-Z, the climber) faces the tower
            var pos = new Vector3(rc.x + 0.60f, 0.05f, rc.z - 0.06f);
            var go = Object.Instantiate(prefab, pos, Quaternion.LookRotation(Vector3.right, Vector3.up));
            go.name = "ObsidianClimb (test)";
            return $"spawned at {pos} facing +x, rung centre {rc}";
        }

        public static string TestPressClimb()
        {
            var r = TestRobot();
            if (r == null) return "ERROR: no ObsidianClimb in the scene";
            r.GetType().GetMethod("PressClimb").Invoke(r, null);
            return TestStatus();
        }

        public static string TestBackUp()
        {
            var r = TestRobot();
            if (r == null) return "ERROR: no ObsidianClimb";
            var rb = r.GetComponent<Rigidbody>();
            rb.position += -r.transform.forward * 0.05f;
            return TestStatus();
        }

        public static string TestStatus()
        {
            var r = TestRobot();
            if (r == null) return "no ObsidianClimb";
            string s = (string)r.GetType().GetMethod("ClimbStatus").Invoke(r, null);
            var cols = r.GetComponentsInChildren<Collider>().Where(c => c.CompareTag("Bumpers") || c.name.ToLower().Contains("bumper")).ToList();
            if (cols.Count > 0)
            {
                Bounds b = cols[0].bounds; foreach (var c in cols) b.Encapsulate(c.bounds);
                s += $" bumper y {b.min.y:F3}..{b.max.y:F3}";
            }
            var seat = r.transform.GetComponentsInChildren<Transform>().Where(t => t.name.StartsWith("Seat ")).Select(t => $"{t.name.Substring(5)}={t.position:F3}");
            return s + "\n  seats " + string.Join(" ", seat);
        }

        public static string ProbeColliders()
        {
            var sb = new StringBuilder();
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            if (root == null) return "no alt prefab";
            var rb = root.GetComponent<Rigidbody>();
            sb.AppendLine(rb ? $"root rb mass {rb.mass} autoCom {rb.automaticCenterOfMass} autoTensor {rb.automaticInertiaTensor}" : "no root rb");
            foreach (var r in root.GetComponentsInChildren<Rigidbody>(true))
                sb.AppendLine($"rb {r.name} mass {r.mass} kin {r.isKinematic}");
            var climber = root.Find("Climber");
            foreach (var c in climber.GetComponentsInChildren<Collider>(true))
            {
                var b = c.bounds;
                sb.AppendLine($"climber col {c.name} {c.GetType().Name} en {c.enabled} active {c.gameObject.activeInHierarchy} c {root.InverseTransformPoint(b.center):F3} size {b.size:F3}");
            }
            sb.AppendLine("children of Climber: " + string.Join(", ", climber.Cast<Transform>().Select(t => t.name)));
            var model = climber.Find("Model");
            int n = 0;
            foreach (var mr in model.GetComponentsInChildren<MeshRenderer>(true))
            {
                var b = mr.bounds; float m = Mathf.Max(b.size.x, b.size.y, b.size.z);
                if (m < 2 * In) continue; n++;
                sb.AppendLine($"part {mr.name} (parent {mr.transform.parent.name}) c {root.InverseTransformPoint(b.center):F3} size {b.size / In:F1}in");
            }
            sb.AppendLine($"{n} parts over 2in");
            return sb.ToString();
        }

        public static string ProbeHooks()
        {
            var sb = new StringBuilder();
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            var robot = root.GetComponent("ObsidianClimb");
            var so = new SerializedObject(robot);
            sb.AppendLine("carriage " + (so.FindProperty("climberCarriage").objectReferenceValue ? "set" : "MISSING"));
            foreach (var prop in new[] { "fixedTopHooks", "fixedMidHooks", "carriageTopHooks", "carriageMidHooks" })
            {
                var p = so.FindProperty(prop);
                for (int i = 0; i < p.arraySize; i++)
                {
                    var h = p.GetArrayElementAtIndex(i).objectReferenceValue as Transform;
                    var frame = h ? h.Find("Hook Frame") : null;
                    var mr = h ? h.GetComponentInChildren<MeshRenderer>() : null;
                    if (frame == null || mr == null) { sb.AppendLine($"{prop}[{i}] no frame"); continue; }
                    var cols = frame.GetComponents<MeshCollider>();
                    // mesh outline vs collider pieces, in (in from tip, up from bottom) inches
                    var mb = mr.bounds;
                    Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                    foreach (var c in cols)
                        foreach (var v in c.sharedMesh.vertices)
                        {
                            var w = root.InverseTransformPoint(frame.TransformPoint(v));
                            lo = Vector3.Min(lo, w); hi = Vector3.Max(hi, w);
                        }
                    Vector3 mlo = root.InverseTransformPoint(mb.min), mhi = root.InverseTransformPoint(mb.max);
                    sb.AppendLine($"{h.name}: {cols.Length} cols, frame fwd {root.InverseTransformDirection(frame.forward):F2} " +
                                  $"cols z {lo.z:F4}..{hi.z:F4} y {lo.y:F4}..{hi.y:F4} | mesh z {mlo.z:F4}..{mhi.z:F4} y {mlo.y:F4}..{mhi.y:F4} " +
                                  $"onCarriage {h.IsChildOf(so.FindProperty("climberCarriage").objectReferenceValue as Transform)}");
                }
            }
            return sb.ToString();
        }

        public static string ProbeBack()
        {
            var sb = new StringBuilder();
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            var model = root.Find("Climber/Model");
            foreach (var c in root.GetComponentsInChildren<Collider>(false))
            {
                if (c.isTrigger || !c.enabled || c.transform.IsChildOf(model)) continue;
                Vector3 l = Vector3.positiveInfinity, h = Vector3.negativeInfinity;
                Vector3 cc, cs;
                if (c is BoxCollider bx) { cc = bx.center; cs = bx.size; }
                else if (c is MeshCollider mcol && mcol.sharedMesh) { cc = mcol.sharedMesh.bounds.center; cs = mcol.sharedMesh.bounds.size; }
                else if (c is CapsuleCollider cap) { cc = cap.center; cs = Vector3.one * cap.radius * 2; cs[cap.direction] = cap.height; }
                else if (c is SphereCollider sph) { cc = sph.center; cs = Vector3.one * sph.radius * 2; }
                else continue;
                for (int k = 0; k < 8; k++)
                {
                    var corner = cc + Vector3.Scale(cs * 0.5f, new Vector3((k & 1) == 0 ? -1 : 1, (k & 2) == 0 ? -1 : 1, (k & 4) == 0 ? -1 : 1));
                    var w = root.InverseTransformPoint(c.transform.TransformPoint(corner));
                    l = Vector3.Min(l, w); h = Vector3.Max(h, w);
                }
                if (l.z > -0.33f) continue;
                sb.AppendLine($"{c.name} / {c.transform.parent?.name}: x {Mathf.Min(l.x, h.x):F3}..{Mathf.Max(l.x, h.x):F3} y {Mathf.Min(l.y, h.y):F3}..{Mathf.Max(l.y, h.y):F3} z {Mathf.Min(l.z, h.z):F3}");
            }
            var rb = root.GetComponent<Rigidbody>();
            sb.AppendLine($"rb com {rb.centerOfMass:F3} interp {rb.interpolation} iters {rb.solverIterations} detect {rb.collisionDetectionMode}");
            sb.AppendLine($"model scale {model.lossyScale:F4} carriage scale {model.Find("Carriage")?.lossyScale:F4}");
            sb.AppendLine($"fixed dt {Time.fixedDeltaTime}");
            return sb.ToString();
        }

        public static string DumpHook()
        {
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            if (root == null) return "no alt prefab";
            var sb = new StringBuilder();
            foreach (var name in new[] { "Hook Fixed Top 1", "Hook Carriage Top 1" })
            {
                var h = root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
                var mf = h ? h.GetComponentInChildren<MeshFilter>() : null;
                if (mf == null) { sb.AppendLine("no " + name); continue; }
                var m = mf.sharedMesh;
                sb.Append(name).Append('|');
                foreach (var v in m.vertices) { var p = root.InverseTransformPoint(mf.transform.TransformPoint(v)); sb.Append($"{p.x:F5},{p.y:F5},{p.z:F5};"); }
                sb.Append('|');
                sb.Append(string.Join(",", m.triangles));
                sb.AppendLine();
            }
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "obsidian_hooks.txt"), sb.ToString());
            return "wrote " + System.IO.Path.Combine(System.IO.Path.GetTempPath(), "obsidian_hooks.txt");
        }

        public static string ProbeFit()
        {
            var sb = new StringBuilder();
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            if (root == null) return "no alt prefab";
            float minZ = 0, bumpMinZ = 0, minX = 0, maxX = 0; string minName = "";
            foreach (var c in root.GetComponentsInChildren<Collider>(false))
            {
                if (c.isTrigger || !c.enabled || c.GetComponentInParent<Rigidbody>()?.name == "Fuel") continue;
                Vector3 l = root.InverseTransformPoint(c.bounds.min), h = root.InverseTransformPoint(c.bounds.max);
                float z = Mathf.Min(l.z, h.z);
                if (z < minZ) { minZ = z; minName = c.name + " / " + c.transform.parent?.name; }
                if (c.CompareTag("Bumpers") || c.name.ToLower().Contains("bumper")) bumpMinZ = Mathf.Min(bumpMinZ, z);
                minX = Mathf.Min(minX, Mathf.Min(l.x, h.x)); maxX = Mathf.Max(maxX, Mathf.Max(l.x, h.x));
            }
            sb.AppendLine($"robot colliders: back z {minZ:F3} ({minName}), bumper back z {bumpMinZ:F3}, x {minX:F3}..{maxX:F3}");
            foreach (var s in new[] { "Seat Fixed Top", "Seat Carriage Top", "Seat Fixed Mid" })
            {
                var t = root.GetComponentsInChildren<Transform>(true).FirstOrDefault(x => x.name == s);
                if (t) sb.AppendLine($"{s} {root.InverseTransformPoint(t.position):F3}");
            }
            var rung = Object.FindObjectsByType<CapsuleCollider>(FindObjectsSortMode.None).Where(c => c.name.Contains("Tower Rung"))
                .OrderBy(c => c.bounds.center.x).FirstOrDefault();
            if (rung == null) return sb.Append("no tower in the open scene").ToString();
            Transform tower = rung.transform;
            while (tower.parent != null && !tower.name.EndsWith("Tower")) tower = tower.parent;
            sb.AppendLine($"tower {tower.name}, low rung centre {rung.bounds.center:F3}");
            foreach (var c in tower.GetComponentsInChildren<Collider>(false))
                if (!c.isTrigger) sb.AppendLine($"  {c.name} {c.GetType().Name} min {c.bounds.min:F3} max {c.bounds.max:F3}");
            return sb.ToString();
        }

        public static string Probe()
        {
            var sb = new StringBuilder();
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(AltPrefab)?.transform;
            if (root == null) return "no alt prefab";
            foreach (var t in root.Find("Climber").GetComponentsInChildren<Transform>(true))
                if (t.name.StartsWith("Hook") || t.name.StartsWith("Seat") || t.name == "Carriage" || t.name == "Model")
                    sb.AppendLine($"{t.name} pos {root.InverseTransformPoint(t.position):F3}");
            foreach (var c in root.GetComponentsInChildren<Collider>(true))
                if (c.CompareTag("Bumpers") || c.name.ToLower().Contains("bumper"))
                    sb.AppendLine($"bumper collider {c.name} {c.GetType().Name}");
            return sb.ToString();
        }
    }
}
