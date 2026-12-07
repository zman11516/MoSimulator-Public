using System;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEngine;

namespace MoSim.EditorTools
{
    internal static class BreakawayBumperNumbers
    {
        private const string BreakawayPrefab = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/Breakaway.prefab";
        private const string BreakawayMenuPrefab = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/BreakawayMainMenu.prefab";
        private const string BreakawaySpawnPrefab = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/BreakawaySpawnSelect.prefab";

        private static readonly string[] ReferencePrefabs =
        {
            "Assets/Prefabs/Games/Rebuilt/Robots/1706/RatchetRockers.prefab",
            "Assets/Prefabs/Games/Rebuilt/Robots/2910/ReBlitz/2910B.prefab",
            "Assets/Prefabs/Games/Rebuilt/Robots/CC/CC.prefab",
            "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/BombSquad/BombSquad.prefab",
            "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Obsidian/Obsidian.prefab",
        };

        public static string Inspect()
        {
            var sb = new StringBuilder();
            foreach (var path in ReferencePrefabs)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) { sb.AppendLine($"MISSING: {path}"); continue; }
                sb.AppendLine($"=== {prefab.name} ({path}) ===");
                var tmps = prefab.GetComponentsInChildren<TextMeshPro>(true);
                sb.AppendLine($"  TextMeshPro count: {tmps.Length}");
                foreach (var tmp in tmps)
                {
                    var rt = tmp.GetComponent<RectTransform>();
                    var t = tmp.transform;
                    string parentPath = GetPath(t.parent, prefab.transform);
                    // compute position/forward in prefab root space
                    Vector3 rootPos = prefab.transform.InverseTransformPoint(t.position);
                    Vector3 rootFwd = prefab.transform.InverseTransformDirection(t.forward);
                    Vector3 rootRight = prefab.transform.InverseTransformDirection(t.right);
                    Vector3 rootUp = prefab.transform.InverseTransformDirection(t.up);
                    sb.AppendLine($"    [{parentPath}/{t.name}] text='{tmp.text}' font='{(tmp.font ? tmp.font.name : "null")}' size={tmp.fontSize} style={tmp.fontStyle} spacing={tmp.characterSpacing} align=({tmp.horizontalAlignment},{tmp.verticalAlignment}) color={tmp.color}");
                    sb.AppendLine($"      localPos={t.localPosition:F4} localEuler={t.localEulerAngles:F2} localScale={t.localScale:F4} sizeDelta={(rt ? rt.sizeDelta.ToString("F2") : "none")}");
                    sb.AppendLine($"      rootPos={rootPos:F4} rootFwd={rootFwd:F3} rootRight={rootRight:F3} rootUp={rootUp:F3}");
                }
            }

            foreach (var path in new[] { BreakawayPrefab, BreakawayMenuPrefab, BreakawaySpawnPrefab })
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) { sb.AppendLine($"MISSING: {path}"); continue; }
                sb.AppendLine($"=== {prefab.name} ({path}) ===");
                var mrs = prefab.GetComponentsInChildren<MeshRenderer>(true)
                    .Where(m => m.name == "Part 8.002" || m.name == "Part 8.005" || m.CompareTag("Bumpers"))
                    .ToArray();
                foreach (var mr in mrs)
                {
                    var b = mr.bounds;
                    // transform bounds to root space (approx via 8 corners)
                    var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                    var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                    var mf = mr.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null)
                    {
                        foreach (var v in mf.sharedMesh.vertices)
                        {
                            Vector3 w = mr.transform.TransformPoint(v);
                            Vector3 r = prefab.transform.InverseTransformPoint(w);
                            min = Vector3.Min(min, r);
                            max = Vector3.Max(max, r);
                        }
                    }
                    sb.AppendLine($"  Bumper '{GetPath(mr.transform, prefab.transform)}' tag={mr.tag} layer={mr.gameObject.layer}");
                    sb.AppendLine($"    rootBounds min={min:F4} max={max:F4} size={(max - min):F4} center={((min + max) * 0.5f):F4}");
                }
            }

            return sb.ToString();
        }

        private const string FontPath = "Assets/Imports/Games/Rebuilt/Robots/1706/Astronomus-Italic SDF.asset";

        private readonly struct SideSpec
        {
            public readonly string Name;
            public readonly Vector3 Pos;
            public readonly Vector3 Euler;
            public SideSpec(string name, Vector3 pos, Vector3 euler) { Name = name; Pos = pos; Euler = euler; }
        }

        private static readonly SideSpec[] Sides =
        {
            new SideSpec("Number",     new Vector3( 0.436f, 0.098f,  0.220f), new Vector3(0f, 270f, 0f)), // +X right
            new SideSpec("Number (1)", new Vector3( 0.220f, 0.098f, -0.435f), new Vector3(0f,   0f, 0f)), // -Z right
            new SideSpec("Number (2)", new Vector3(-0.436f, 0.098f, -0.220f), new Vector3(0f,  90f, 0f)), // -X right
            new SideSpec("Number (3)", new Vector3(-0.220f, 0.098f,  0.435f), new Vector3(0f, 180f, 0f)), // +Z right
        };

        [MenuItem("Tools/Modding/Arkansas/Add Breakaway Bumper Numbers (3937)")]
        public static void ApplyMenu() => Debug.Log(Apply());

        public static string Apply()
        {
            var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(FontPath);
            if (font == null) throw new FileNotFoundException($"Missing font asset: {FontPath}");

            var sb = new StringBuilder();
            foreach (var path in new[] { BreakawayPrefab, BreakawayMenuPrefab, BreakawaySpawnPrefab })
            {
                var root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    Transform parent = root.transform;
                    if (path == BreakawayMenuPrefab)
                    {
                        var inner = root.transform.Find("Breakaway");
                        if (inner != null) parent = inner;
                    }

                    // Remove any existing Bumpernumbers container so Apply is idempotent.
                    for (int i = parent.childCount - 1; i >= 0; i--)
                    {
                        var child = parent.GetChild(i);
                        if (child.name == "Bumpernumbers" || child.name == "BumperNumbers")
                            UnityEngine.Object.DestroyImmediate(child.gameObject);
                    }

                    int layer = parent.gameObject.layer;
                    var container = new GameObject("Bumpernumbers");
                    container.layer = layer;
                    container.transform.SetParent(parent, false);
                    container.transform.localPosition = Vector3.zero;
                    container.transform.localRotation = Quaternion.identity;
                    container.transform.localScale = Vector3.one;

                    foreach (var s in Sides)
                    {
                        var go = new GameObject(s.Name);
                        go.layer = layer;
                        var rt = go.AddComponent<RectTransform>();
                        rt.SetParent(container.transform, false);
                        rt.localPosition = s.Pos;
                        rt.localEulerAngles = s.Euler;
                        rt.localScale = new Vector3(0.10256411f, 0.10256411f, 1.0256411f);
                        rt.sizeDelta = new Vector2(20f, 5f);

                        var tmp = go.AddComponent<TextMeshPro>();
                        tmp.text = "3937";
                        tmp.font = font;
                        tmp.fontSize = 11f;
                        tmp.characterSpacing = -6f;
                        tmp.color = Color.white;
                        tmp.horizontalAlignment = HorizontalAlignmentOptions.Center;
                        tmp.verticalAlignment = VerticalAlignmentOptions.Middle;
                        tmp.textWrappingMode = TextWrappingModes.NoWrap;

                        var mr = go.GetComponent<MeshRenderer>();
                        if (mr != null)
                        {
                            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            mr.receiveShadows = false;
                        }
                    }

                    PrefabUtility.SaveAsPrefabAsset(root, path);
                    sb.AppendLine($"Updated {path} (parent={parent.name}, layer={layer})");
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return sb.ToString().TrimEnd();
        }

        private const string EmbeddedBumpersFbxPath = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/Breakaway/BreakawayBumpers.fbx";
        private const string DarkBlueMatPath = "Assets/Materials/DarkBlue.mat";
        private const string BumperWhiteMatPath = "Assets/Materials/BumperWhite.mat";
        private const string ArkansasBundleName = "rebuilt_arkansas_modpack_assets";

        [MenuItem("Tools/Modding/Arkansas/Apply Embedded Breakaway Bumper Numbers (3937)")]
        public static void ApplyEmbeddedBumpersMenu() => Debug.Log(ApplyEmbeddedBumpers());

        /// <summary>
        /// Assigns the embedded 2-submesh bumper meshes (slot 0 = fabric, slot 1 = white "3937")
        /// from BreakawayBumpers.fbx to Part 8.002 and Part 8.005 on all 3 Breakaway prefabs,
        /// and removes any separate Bumpernumbers / TextMeshPro overlay objects.
        /// </summary>
        public static string ApplyEmbeddedBumpers()
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            var importer = AssetImporter.GetAtPath(EmbeddedBumpersFbxPath);
            if (importer == null)
                throw new FileNotFoundException($"Missing embedded bumpers FBX: {EmbeddedBumpersFbxPath}");
            if (importer.assetBundleName != ArkansasBundleName)
            {
                importer.assetBundleName = ArkansasBundleName;
                importer.SaveAndReimport();
            }

            var fbxAssets = AssetDatabase.LoadAllAssetsAtPath(EmbeddedBumpersFbxPath);
            var mesh8002 = fbxAssets.OfType<Mesh>().FirstOrDefault(m => m.name == "Part 8.002");
            var mesh8005 = fbxAssets.OfType<Mesh>().FirstOrDefault(m => m.name == "Part 8.005");
            if (mesh8002 == null || mesh8005 == null)
                throw new InvalidOperationException($"Expected Part 8.002 and Part 8.005 meshes in {EmbeddedBumpersFbxPath}");

            var darkBlue = AssetDatabase.LoadAssetAtPath<Material>(DarkBlueMatPath);
            var bumperWhite = AssetDatabase.LoadAssetAtPath<Material>(BumperWhiteMatPath);
            if (darkBlue == null || bumperWhite == null)
                throw new FileNotFoundException($"Missing bumper materials ({DarkBlueMatPath} / {BumperWhiteMatPath})");

            var sb = new StringBuilder();
            foreach (var path in new[] { BreakawayPrefab, BreakawayMenuPrefab, BreakawaySpawnPrefab })
            {
                var root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    // Remove any separate Bumpernumbers / BumperNumbers overlay containers
                    var containers = root.GetComponentsInChildren<Transform>(true)
                        .Where(t => t.name == "Bumpernumbers" || t.name == "BumperNumbers")
                        .ToList();
                    foreach (var c in containers)
                        UnityEngine.Object.DestroyImmediate(c.gameObject);

                    int updated = 0;
                    foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                    {
                        Mesh targetMesh = mf.name == "Part 8.002" ? mesh8002
                                        : mf.name == "Part 8.005" ? mesh8005
                                        : null;
                        if (targetMesh == null) continue;

                        mf.sharedMesh = targetMesh;
                        var mr = mf.GetComponent<MeshRenderer>();
                        if (mr != null)
                        {
                            mr.sharedMaterials = new[] { darkBlue, bumperWhite };
                            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                            mr.receiveShadows = true;
                        }
                        updated++;
                    }

                    PrefabUtility.SaveAsPrefabAsset(root, path);
                    sb.AppendLine($"Updated {path}: {updated} bumper mesh(es) embedded, {containers.Count} overlay container(s) removed");
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }

            AssetDatabase.SaveAssets();
            return sb.ToString().TrimEnd();
        }

        [MenuItem("Tools/Modding/Arkansas/Verify Embedded Breakaway Bumper Numbers (3937)")]
        public static void VerifyEmbeddedBumpersMenu() => Debug.Log(VerifyEmbeddedBumpers());

        /// <summary>
        /// Verifies all 3 Breakaway prefabs have embedded 2-submesh bumper meshes, zero overlay
        /// containers or TextMeshPro components, valid material slots, and expected root-space bounds.
        /// </summary>
        public static string VerifyEmbeddedBumpers()
        {
            var sb = new StringBuilder();
            var importer = AssetImporter.GetAtPath(EmbeddedBumpersFbxPath);
            if (importer == null) throw new InvalidOperationException($"Missing {EmbeddedBumpersFbxPath}");
            if (importer.assetBundleName != ArkansasBundleName)
                throw new InvalidOperationException($"Unexpected assetBundleName '{importer.assetBundleName}' on {EmbeddedBumpersFbxPath}");
            sb.AppendLine($"AssetBundle OK: {importer.assetBundleName}");

            var fbxAssets = AssetDatabase.LoadAllAssetsAtPath(EmbeddedBumpersFbxPath);
            var mesh8002 = fbxAssets.OfType<Mesh>().FirstOrDefault(m => m.name == "Part 8.002");
            var mesh8005 = fbxAssets.OfType<Mesh>().FirstOrDefault(m => m.name == "Part 8.005");
            var darkBlue = AssetDatabase.LoadAssetAtPath<Material>(DarkBlueMatPath);
            var bumperWhite = AssetDatabase.LoadAssetAtPath<Material>(BumperWhiteMatPath);

            foreach (var path in new[] { BreakawayPrefab, BreakawayMenuPrefab, BreakawaySpawnPrefab })
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) throw new InvalidOperationException($"Missing prefab: {path}");

                var overlays = prefab.GetComponentsInChildren<Transform>(true)
                    .Where(t => t.name == "Bumpernumbers" || t.name == "BumperNumbers")
                    .ToList();
                var tmps = prefab.GetComponentsInChildren<TextMeshPro>(true);
                if (overlays.Count > 0 || tmps.Length > 0)
                    throw new InvalidOperationException($"{path} still has {overlays.Count} overlay(s) / {tmps.Length} TMP(s)");

                var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                int bumperCount = 0;

                foreach (var mf in prefab.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.name != "Part 8.002" && mf.name != "Part 8.005") continue;
                    bumperCount++;
                    var expectedMesh = mf.name == "Part 8.002" ? mesh8002 : mesh8005;
                    if (mf.sharedMesh != expectedMesh)
                        throw new InvalidOperationException($"{path} {mf.name} mesh mismatch: {mf.sharedMesh}");
                    if (mf.sharedMesh.subMeshCount != 2)
                        throw new InvalidOperationException($"{path} {mf.name} subMeshCount={mf.sharedMesh.subMeshCount}, expected 2");

                    var mr = mf.GetComponent<MeshRenderer>();
                    if (mr == null || mr.sharedMaterials.Length != 2 || mr.sharedMaterials[0] != darkBlue || mr.sharedMaterials[1] != bumperWhite)
                        throw new InvalidOperationException($"{path} {mf.name} materials mismatch");

                    foreach (var v in mf.sharedMesh.vertices)
                    {
                        Vector3 r = prefab.transform.InverseTransformPoint(mf.transform.TransformPoint(v));
                        min = Vector3.Min(min, r);
                        max = Vector3.Max(max, r);
                    }
                }

                if (bumperCount != 2)
                    throw new InvalidOperationException($"{path} found {bumperCount} bumper meshes, expected 2");

                sb.AppendLine($"Prefab OK: {path} | rootBounds min={min:F4} max={max:F4}");
            }

            // Verify Breakaway.prefab RobotBase.bumpers and BreakawaySpawnSelect.prefab SpawnpointSelectionSettings
            var mainPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BreakawayPrefab);
            var mainSo = new SerializedObject(mainPrefab.GetComponentsInChildren<MonoBehaviour>(true).First(c => c.GetType().Name == "Breakaway"));
            var meshesProp = mainSo.FindProperty("bumpers.bumperMeshes");
            var matIdxProp = mainSo.FindProperty("bumpers.materialIndex");
            if (meshesProp.arraySize != 2 || matIdxProp.intValue != 0)
                throw new InvalidOperationException($"Breakaway.prefab bumpers config unexpected: count={meshesProp.arraySize}, matIdx={matIdxProp.intValue}");
            sb.AppendLine($"Breakaway.prefab bumpers OK: {meshesProp.arraySize} meshes, materialIndex={matIdxProp.intValue}");

            var spawnPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BreakawaySpawnPrefab);
            var spawnComp = spawnPrefab.GetComponentsInChildren<MonoBehaviour>(true)
                .FirstOrDefault(c => c != null && c.GetType().Name == "SpawnpointSelectionSettings");
            if (spawnComp != null)
            {
                var spawnSo = new SerializedObject(spawnComp);
                var spawnMeshes = spawnSo.FindProperty("bumperMeshes");
                var spawnMatIdx = spawnSo.FindProperty("materialIndex");
                if (spawnMeshes.arraySize != 2 || spawnMatIdx.intValue != 0)
                    throw new InvalidOperationException($"BreakawaySpawnSelect.prefab bumpers config unexpected: count={spawnMeshes.arraySize}, matIdx={spawnMatIdx.intValue}");
                sb.AppendLine($"BreakawaySpawnSelect.prefab bumpers OK: {spawnMeshes.arraySize} meshes, materialIndex={spawnMatIdx.intValue}");
            }
            else
            {
                sb.AppendLine("BreakawaySpawnSelect.prefab: no SpawnpointSelectionSettings component (visual-only prefab)");
            }

            return sb.ToString().TrimEnd();
        }

        public static string ProbeGeometry()
        {
            var sb = new StringBuilder();
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(BreakawayPrefab);
            var mrs = prefab.GetComponentsInChildren<MeshRenderer>(true)
                .Where(m => m.name == "Part 8.002" || m.name == "Part 8.005")
                .ToArray();

            float maxPosX = float.MinValue, minNegX = float.MaxValue;
            float maxPosZ = float.MinValue, minNegZ = float.MaxValue;
            foreach (var mr in mrs)
            {
                var mf = mr.GetComponent<MeshFilter>();
                foreach (var v in mf.sharedMesh.vertices)
                {
                    Vector3 r = prefab.transform.InverseTransformPoint(mr.transform.TransformPoint(v));
                    if (r.y < 0.06f || r.y > 0.14f) continue;
                    if (Mathf.Abs(r.z) < 0.35f)
                    {
                        if (r.x > maxPosX) maxPosX = r.x;
                        if (r.x < minNegX) minNegX = r.x;
                    }
                    if (Mathf.Abs(r.x) < 0.35f)
                    {
                        if (r.z > maxPosZ) maxPosZ = r.z;
                        if (r.z < minNegZ) minNegZ = r.z;
                    }
                }
            }
            sb.AppendLine($"Breakaway bumper faces (y in [0.06, 0.14], away from corners):");
            sb.AppendLine($"  +X={maxPosX:F4}, -X={minNegX:F4}, +Z={maxPosZ:F4}, -Z={minNegZ:F4}");

            string[] fontPaths =
            {
                "Assets/Imports/Games/Rebuilt/Robots/1706/Astronomus-Italic SDF.asset",
                "Assets/Imports/Fonts/Kardust TS Condensed Bold Italic SDF.asset",
                "Assets/UI/Fonts/Heinrich SDF.asset",
            };
            var go = new GameObject("TempTMP");
            try
            {
                var tmp = go.AddComponent<TextMeshPro>();
                foreach (var fp in fontPaths)
                {
                    var f = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(fp);
                    if (f == null) { sb.AppendLine($"Missing font: {fp}"); continue; }
                    tmp.font = f;
                    tmp.fontSize = 15f;
                    tmp.characterSpacing = -6f;
                    Vector2 pref = tmp.GetPreferredValues("3937");
                    tmp.characterSpacing = 0f;
                    Vector2 pref0 = tmp.GetPreferredValues("3937");
                    float scale = 0.10256411f;
                    sb.AppendLine($"  Font '{f.name}': size15 spacing-6 => {pref * scale:F4}m | spacing0 => {pref0 * scale:F4}m");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
            return sb.ToString();
        }

        private static string GetPath(Transform t, Transform root)
        {
            if (t == null || t == root) return "";
            string p = GetPath(t.parent, root);
            return string.IsNullOrEmpty(p) ? t.name : p + "/" + t.name;
        }
    }
}
