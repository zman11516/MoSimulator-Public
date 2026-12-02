// TEMPORARY: geometry dump + renders for placing the Obsidian hopper nets. Delete after use.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MoSimLib;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace MoSim.EditorTools
{
    internal static class ObsidianNetProbe
    {
        const string PrefabPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian.prefab";
        static string OutDir => Path.GetFullPath("Logs/ObsidianNetProbe");
        static UnityEngine.SceneManagement.Scene _scene;

        // Top-edge outline of the walls around the spindexer pocket, in prefab space.
        public static string DumpWallTops()
        {
            var sb = new StringBuilder();
            var root = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                var drive = root.transform.Find("Drive");
                foreach (var name in new[] { "Fuel wall", "Part 1" })
                {
                    var mf = drive.GetComponentsInChildren<MeshFilter>(true).FirstOrDefault(m => m.name == name);
                    if (mf == null || mf.sharedMesh == null) { sb.AppendLine(name + " MISSING"); continue; }
                    var verts = mf.sharedMesh.vertices.Select(v => mf.transform.TransformPoint(v)).ToList();
                    float top = verts.Max(v => v.y);
                    var topVerts = verts.Where(v => v.y > top - 0.004f).ToList();
                    sb.AppendLine($"=== {name}: {verts.Count} verts, top y={top:F4}, {topVerts.Count} near top");
                    // bucket around a centre: turret centre for the fuel wall, pocket centre for Part 1
                    Vector2 c = name == "Fuel wall" ? new Vector2(-0.14f, -0.08f) : new Vector2(0.10f, 0.0f);
                    foreach (var g in topVerts.GroupBy(v => Mathf.RoundToInt(Mathf.Atan2(v.z - c.y, v.x - c.x) * Mathf.Rad2Deg / 5f) * 5).OrderBy(g => g.Key))
                    {
                        var rs = g.Select(v => new Vector2(v.x - c.x, v.z - c.y).magnitude).ToList();
                        var inner = g.OrderBy(v => new Vector2(v.x - c.x, v.z - c.y).magnitude).First();
                        var outer = g.OrderBy(v => new Vector2(v.x - c.x, v.z - c.y).magnitude).Last();
                        sb.AppendLine($"  ang {g.Key,4}: n={g.Count(),3} r {rs.Min():F3}..{rs.Max():F3} inner=({inner.x:F3},{inner.z:F3}) outer=({outer.x:F3},{outer.z:F3})");
                    }
                }
                foreach (var c in drive.GetComponentsInChildren<BoxCollider>(true).Where(b => b.transform.parent && b.transform.parent.name == "Smooth Hopper Wall").OrderBy(b => b.name.Length).ThenBy(b => b.name))
                {
                    var b = c.bounds;
                    sb.AppendLine($"{c.name}: x {b.min.x:F3}..{b.max.x:F3} z {b.min.z:F3}..{b.max.z:F3} y {b.min.y:F3}..{b.max.y:F3}");
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "walltops.txt"), sb.ToString());
            return sb.ToString();
        }

        // Applies the nets to the prefab asset (no prefab stage), then renders in an isolated preview scene.
        public static string ApplyAndRender()
        {
            var sb = new StringBuilder();
            try { sb.AppendLine("AddHopperNet: " + ObsidianSetup.AddHopperNet(true)); RenderAll(sb); }
            catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
            Directory.CreateDirectory(OutDir);
            File.WriteAllText(Path.Combine(OutDir, "apply.txt"), sb.ToString());
            return sb.ToString();
        }

        public static string MaterialAndRender()
        {
            var sb = new StringBuilder();
            var mat = AssetDatabase.LoadAssetAtPath<Material>("Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian Pocket Net.mat");
            sb.AppendLine($"parent={(mat.parent ? mat.parent.name : "none")} isVariant={mat.isVariant} shader={mat.shader.name}");
            sb.AppendLine($"_BaseMap scale={mat.GetTextureScale("_BaseMap")} offset={mat.GetTextureOffset("_BaseMap")} ST={mat.GetVector("_BaseMap_ST")}");
            sb.AppendLine($"_MainTex ST={mat.GetVector("_MainTex_ST")} overridden _BaseMap={mat.IsPropertyOverriden("_BaseMap")} _BaseMap_ST={mat.IsPropertyOverriden("_BaseMap_ST")}");
            try { RenderAll(sb); } catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
            return sb.ToString();
        }

        static void RenderAll(StringBuilder sb)
        {
            _scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var light = new GameObject("ProbeLight").AddComponent<Light>();
                light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(light.gameObject, _scene);
                var robot = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath), _scene);
                robot.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                var nets = robot.GetComponentsInChildren<NetSolver>(true);
                foreach (var n in nets)
                {
                    var mr = n.GetComponent<MeshRenderer>();
                    sb.AppendLine($"{n.name}: mat={(mr.sharedMaterial ? mr.sharedMaterial.name : "none")} res={n.resolutionX}x{n.resolutionY} anchors={n.customAnchors.Count} " +
                                  $"nullAnchors={n.customAnchors.Count(a => !a.targetTransform)}");
                    n.Rebuild();
                    var m = n.GetComponent<MeshFilter>().sharedMesh;
                    var vs = m.vertices.Select(v => n.transform.TransformPoint(v)).ToArray();
                    sb.AppendLine($"  {n.name} mesh: {vs.Length} verts y {vs.Min(v => v.y):F4}..{vs.Max(v => v.y):F4} x {vs.Min(v => v.x):F3}..{vs.Max(v => v.x):F3} z {vs.Min(v => v.z):F3}..{vs.Max(v => v.z):F3}");
                    var tris = m.triangles; int flipped = 0;
                    for (int t = 0; t < tris.Length; t += 3)
                    {
                        Vector3 a = vs[tris[t]], b = vs[tris[t + 1]], c = vs[tris[t + 2]];
                        if (Vector3.Cross(b - a, c - a).y * (n.name == "Net" ? 1f : 1f) < 0f) flipped++;
                    }
                    sb.AppendLine($"  {n.name} triangles facing down: {flipped}/{tris.Length / 3}");
                }
                Render("deployed");
                var arm = robot.transform.Find("Intake/Intake Arm Offset/Intake Arm");
                arm.localPosition += Vector3.forward * (-9.5f * 0.0254f);
                foreach (var n in nets) n.Rebuild();
                Render("stowed");
            }
            finally { EditorSceneManager.ClosePreviewScene(_scene); }
        }

        static void Render(string tag)
        {
            var go = new GameObject("ProbeCam");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, _scene);
            var cam = go.AddComponent<Camera>();
            cam.scene = _scene;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.85f, 0.85f, 0.9f);
            cam.nearClipPlane = 0.01f; cam.farClipPlane = 10f;
            var rt = new RenderTexture(1400, 1400, 24);
            cam.targetTexture = rt;
            void Shot(string name, Vector3 pos, Vector3 look, Vector3 up, bool ortho, float size)
            {
                cam.orthographic = ortho; cam.orthographicSize = size; cam.fieldOfView = 35f;
                cam.transform.position = pos; cam.transform.LookAt(look, up);
                cam.Render();
                RenderTexture.active = rt;
                var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply();
                RenderTexture.active = null;
                File.WriteAllBytes(Path.Combine(OutDir, $"obsidian_{tag}_{name}.png"), tex.EncodeToPNG());
                Object.DestroyImmediate(tex);
            }
            Shot("top", new Vector3(0.0f, 3f, 0.15f), new Vector3(0.0f, 0f, 0.15f), Vector3.forward, true, 0.6f);
            Shot("isoback", new Vector3(-1.3f, 1.4f, -1.2f), new Vector3(0f, 0.35f, 0.1f), Vector3.up, false, 0f);
            Shot("isoright", new Vector3(1.5f, 1.5f, -0.6f), new Vector3(0f, 0.35f, 0.05f), Vector3.up, false, 0f);
            Object.DestroyImmediate(go);
            rt.Release();
        }
    }
}
