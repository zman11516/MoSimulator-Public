using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace MoSim.EditorTools
{
    /// <summary>
    /// Renders the Arkansas Modpack workshop cover (the three robots at the red tower) sharp: in Edit mode, from a
    /// temporary additive scene (the open Rebuilt scene isn't changed), with depth of field and motion blur off, SMAA,
    /// and supersampling. The robots, camera and size come from Logs/ArkansasCover_Job.json.
    /// Run it from Tools/Modding/Arkansas/Render Modpack Cover, or write "render" (or "probe", which lists the
    /// field's towers, cameras, lights and volumes) to Logs/ArkansasCover_Trigger.txt; the result goes to
    /// Logs/ArkansasCover_Result.txt.
    /// </summary>
    [InitializeOnLoad]
    public static class ArkansasCoverShot
    {
        private const string TriggerPath = "Logs/ArkansasCover_Trigger.txt";
        private const string ResultPath = "Logs/ArkansasCover_Result.txt";
        private const string JobPath = "Logs/ArkansasCover_Job.json";
        private const string ProbePath = "Logs/ArkansasCover_Probe.txt";
        private const string ModDir = "Assets/Prefabs/Games/Rebuilt/Robots/Mods/Arkansas Modpack/";

        [Serializable]
        public class RobotPlacement
        {
            public string prefab;        // under the modpack folder, e.g. "Obsidian/Obsidian.prefab"
            public Vector3 pos;
            public float yaw;
            public bool ground = true;   // drop it so its lowest renderer sits on the floor below pos
            public string alliance;      // "red" / "blue" bumpers; empty keeps the prefab's
            public bool hidePreloads = true;
            public JointPose[] poses;    // mechanisms moved off their prefab pose (stowed intake, raised hopper...)
        }

        [Serializable]
        public class JointPose
        {
            public string name;          // GameObject with the ConfigurableJoint, anywhere under the robot
            public float angle;          // degrees about the joint's primary axis, through its anchor
        }

        [Serializable]
        public class Job
        {
            public RobotPlacement[] robots;
            public Vector3 camPos;
            public Vector3 camLook;
            public float fov = 40f;      // vertical
            public float roll;
            public int width = 2448;
            public int height = 1220;
            public int supersample = 2;  // saved at width x height times this: scale it down afterwards for clean edges
            public string output = "Recordings/ArkansasCover.png";
            public string templateCamera = "RedMainCamera";
            public bool smaa = true;
            public string[] hide;        // scene objects (name contains) not drawn in the shot
            public ExtraLight[] lights;  // added for the shot only
        }

        [Serializable]
        public class ExtraLight
        {
            public string type = "Spot"; // Spot / Point
            public Color color = Color.white;
            public float intensity = 10f;
            public Vector3 pos;
            public Vector3 look;
            public float range = 10f;
            public float spotAngle = 60f;
            public bool shadows;
        }

        private static double _nextPoll;

        static ArkansasCoverShot()
        {
            EditorApplication.update += Poll;
        }

        [MenuItem("Tools/Modding/Arkansas/Render Modpack Cover")]
        public static void RenderMenu() => Debug.Log("[ArkansasCover] " + Render());

        private static void Poll()
        {
            if (EditorApplication.timeSinceStartup < _nextPoll) return;
            _nextPoll = EditorApplication.timeSinceStartup + 1.0;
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
                result = cmd == "probe" ? Probe() : cmd == "render" ? Render() : cmd.StartsWith("dump ") ? Dump(cmd.Substring(5).Trim())
                    : "ERROR unknown command '" + cmd + "'";
            }
            catch (Exception e)
            {
                result = "ERROR " + e;
            }
            File.WriteAllText(ResultPath, $"{DateTime.Now:O} {cmd}: {result}");
            Debug.Log($"[ArkansasCover] {cmd}: {result}");
        }

        // ------------------------------------------------------------------ probe

        private static readonly string[] ProbeWords = { "tower", "outpost", "depot", "hub", "banner", "logo", "carpet", "wall" };

        private static string Probe()
        {
            var sb = new StringBuilder();
            var active = SceneManager.GetActiveScene();
            sb.AppendLine($"active scene {active.path} dirty {active.isDirty} playing {EditorApplication.isPlaying}");
            int lines = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                sb.AppendLine($"scene {s.path} loaded {s.isLoaded}");
                if (!s.isLoaded) continue;
                foreach (var root in s.GetRootGameObjects())
                {
                    sb.AppendLine($"root {Describe(root.transform)}");
                    foreach (Transform c in root.transform)
                        sb.AppendLine($"  child {Describe(c)}");
                    ProbeWalk(root.transform, sb, ref lines, 0);
                }
            }

            sb.AppendLine("cameras:");
            foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var d = c.GetUniversalAdditionalCameraData();
                sb.AppendLine($"  {Path(c.transform)} pos {c.transform.position:F2} rot {c.transform.eulerAngles:F1} fov {c.fieldOfView:F1} " +
                              $"physical {c.usePhysicalProperties} enabled {c.enabled && c.gameObject.activeInHierarchy} " +
                              $"post {(d != null && d.renderPostProcessing)} aa {(d != null ? d.antialiasing.ToString() : "-")} " +
                              $"volumeMask {(d != null ? d.volumeLayerMask.value : 0)} cull {c.cullingMask}");
            }
            sb.AppendLine("lights:");
            foreach (var l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                sb.AppendLine($"  {Path(l.transform)} {l.type} color {l.color} intensity {l.intensity:F2} range {l.range:F1} spot {l.spotAngle:F0} " +
                              $"pos {l.transform.position:F2} rot {l.transform.eulerAngles:F1} active {l.enabled && l.gameObject.activeInHierarchy} mode {l.lightmapBakeType}");
            sb.AppendLine("volumes:");
            foreach (var v in UnityEngine.Object.FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                sb.Append($"  {Path(v.transform)} global {v.isGlobal} priority {v.priority} weight {v.weight} profile {(v.sharedProfile != null ? v.sharedProfile.name : "-")} layer {v.gameObject.layer}:");
                if (v.sharedProfile != null)
                    foreach (var comp in v.sharedProfile.components)
                    {
                        sb.Append(' ').Append(comp.GetType().Name).Append(comp.active ? "" : "(off)");
                        if (comp is DepthOfField dof) sb.Append($"[{dof.mode.value}{(dof.mode.overrideState ? "" : " not overridden")}]");
                    }
                sb.AppendLine();
            }
            File.WriteAllText(ProbePath, sb.ToString());
            return "wrote " + ProbePath;
        }

        // Every renderer under a scene object (path matched case-insensitively), with world bounds.
        private static string Dump(string path)
        {
            Transform root = null;
            for (int i = 0; i < SceneManager.sceneCount && root == null; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded) continue;
                foreach (var g in s.GetRootGameObjects())
                    foreach (var t in g.GetComponentsInChildren<Transform>(true))
                        if (Path(t).ToLowerInvariant() == path) { root = t; break; }
            }
            if (root == null) return "ERROR no " + path;
            var sb = new StringBuilder();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                sb.AppendLine($"{Path(r.transform).Substring(Path(root).Length)} center {r.bounds.center:F3} size {r.bounds.size:F3} mat {(r.sharedMaterial != null ? r.sharedMaterial.name : "-")}");
            File.WriteAllText("Logs/ArkansasCover_Dump.txt", sb.ToString());
            return "wrote Logs/ArkansasCover_Dump.txt";
        }

        private static void ProbeWalk(Transform t, StringBuilder sb, ref int lines, int depth)
        {
            if (lines > 400 || depth > 10) return;
            string n = t.name.ToLowerInvariant();
            foreach (var w in ProbeWords)
            {
                if (!n.Contains(w)) continue;
                var p = t.parent;
                if (p != null && p.name.ToLowerInvariant().Contains(w)) break; // only the top of a matching branch
                sb.AppendLine($"match {Path(t)} {Describe(t)}");
                lines++;
                break;
            }
            foreach (Transform c in t) ProbeWalk(c, sb, ref lines, depth + 1);
        }

        private static string Describe(Transform t)
        {
            var b = RendererBounds(t.gameObject, false);
            string bounds = b.HasValue ? $" bounds center {b.Value.center:F2} size {b.Value.size:F2}" : "";
            return $"'{t.name}' pos {t.position:F2} rot {t.eulerAngles:F1} active {t.gameObject.activeInHierarchy}{bounds}";
        }

        private static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;

        private static Bounds? RendererBounds(GameObject go, bool onlyDrawn)
        {
            Bounds? b = null;
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                if (onlyDrawn && (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff)) continue;
                if (b.HasValue) { var x = b.Value; x.Encapsulate(r.bounds); b = x; }
                else b = r.bounds;
            }
            return b;
        }

        // ------------------------------------------------------------------ render

        private static string Render()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "ERROR stop Play mode first";
            if (EditorApplication.isCompiling) return "ERROR still compiling";
            if (!File.Exists(JobPath))
            {
                File.WriteAllText(JobPath, JsonUtility.ToJson(new Job(), true));
                return "ERROR no job: wrote a blank one to " + JobPath;
            }
            var job = JsonUtility.FromJson<Job>(File.ReadAllText(JobPath));
            if (job.robots == null || job.robots.Length == 0) return "ERROR the job has no robots";

            var active = SceneManager.GetActiveScene();
            if (!active.path.EndsWith("Rebuilt.unity")) return "ERROR open Assets/Scenes/Rebuilt/Rebuilt.unity first (active: " + active.path + ")";

            var log = new StringBuilder();
            Scene temp = default;
            VolumeProfile profile = null;
            RenderTexture rt = null;
            Texture2D tex = null;
            var hidden = new List<Renderer>();
            try
            {
                temp = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.SetActiveScene(active); // lighting and the skybox come from the active scene

                // hide what the shot shouldn't show (forceRenderingOff isn't saved, so the scene stays clean)
                if (job.hide != null && job.hide.Length > 0)
                    foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    {
                        if (r.forceRenderingOff) continue;
                        for (var t = r.transform; t != null; t = t.parent)
                        {
                            bool hit = false;
                            foreach (var word in job.hide) if (!string.IsNullOrEmpty(word) && t.name.Contains(word)) { hit = true; break; }
                            if (!hit) continue;
                            r.forceRenderingOff = true;
                            hidden.Add(r);
                            break;
                        }
                    }
                if (hidden.Count > 0) log.Append($"hid {hidden.Count} renderers; ");

                Physics.SyncTransforms();
                foreach (var p in job.robots)
                {
                    float? floor = FloorY(p.pos);
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(ModDir + p.prefab);
                    if (prefab == null) return "ERROR no prefab " + ModDir + p.prefab;
                    var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, temp);
                    go.transform.SetPositionAndRotation(p.pos, Quaternion.Euler(0f, p.yaw, 0f));
                    var b = RendererBounds(go, true);
                    if (p.hidePreloads) HidePreloads(go, log);
                    if (p.ground && floor.HasValue && b.HasValue)
                    {
                        go.transform.position += Vector3.up * (floor.Value - b.Value.min.y);
                        b = RendererBounds(go, true);
                    }
                    if (!string.IsNullOrEmpty(p.alliance)) SetBumpers(go, p.alliance, log);
                    if (p.poses != null)
                        foreach (var pose in p.poses) Pose(go, pose, log);
                    log.Append($"{go.name} at {go.transform.position:F3} yaw {p.yaw:F0} floor {(floor.HasValue ? floor.Value.ToString("F3") : "none")} " +
                               $"bounds {(b.HasValue ? b.Value.min.ToString("F2") + ".." + b.Value.max.ToString("F2") : "-")} joints [");
                    foreach (var j in go.GetComponentsInChildren<ConfigurableJoint>(true)) log.Append(j.name).Append(", ");
                    log.Append("]; ");
                }
                Physics.SyncTransforms();

                // depth of field and motion blur off, everything else as the scene has it
                var volGo = new GameObject("CoverVolume");
                SceneManager.MoveGameObjectToScene(volGo, temp);
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 10000f;
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                var dof = profile.Add<DepthOfField>(false);
                dof.mode.overrideState = true;
                dof.mode.value = DepthOfFieldMode.Off;
                var blur = profile.Add<MotionBlur>(false);
                blur.intensity.overrideState = true;
                blur.intensity.value = 0f;
                vol.sharedProfile = profile;

                if (job.lights != null)
                    foreach (var l in job.lights)
                    {
                        var lgo = new GameObject("CoverLight");
                        SceneManager.MoveGameObjectToScene(lgo, temp);
                        lgo.transform.position = l.pos;
                        if (l.look != l.pos) lgo.transform.rotation = Quaternion.LookRotation(l.look - l.pos);
                        var light = lgo.AddComponent<Light>();
                        light.type = l.type == "Point" ? LightType.Point : LightType.Spot;
                        light.color = l.color;
                        light.intensity = l.intensity;
                        light.range = l.range;
                        light.spotAngle = l.spotAngle;
                        light.innerSpotAngle = l.spotAngle * 0.5f;
                        light.shadows = l.shadows ? LightShadows.Soft : LightShadows.None;
                        light.renderMode = LightRenderMode.ForcePixel;
                    }

                var template = FindCamera(job.templateCamera) ?? Camera.main;
                var camGo = new GameObject("CoverCamera");
                SceneManager.MoveGameObjectToScene(camGo, temp);
                var cam = camGo.AddComponent<Camera>();
                var data = cam.GetUniversalAdditionalCameraData();
                if (template != null)
                {
                    cam.CopyFrom(template);
                    var td = template.GetUniversalAdditionalCameraData();
                    if (td != null)
                    {
                        data.volumeLayerMask = td.volumeLayerMask;
                        data.renderShadows = td.renderShadows;
                        data.stopNaN = td.stopNaN;
                        data.dithering = td.dithering;
                    }
                }
                data.volumeLayerMask |= 1 << volGo.layer;
                data.volumeTrigger = cam.transform;
                data.renderPostProcessing = true;
                data.antialiasing = job.smaa ? AntialiasingMode.SubpixelMorphologicalAntiAliasing : AntialiasingMode.None;
                data.antialiasingQuality = AntialiasingQuality.High;
                data.renderType = CameraRenderType.Base;
                cam.enabled = false;
                cam.usePhysicalProperties = false;
                cam.rect = new Rect(0f, 0f, 1f, 1f);
                cam.transform.SetParent(null);
                cam.transform.position = job.camPos;
                cam.transform.rotation = Quaternion.LookRotation(job.camLook - job.camPos) * Quaternion.Euler(0f, 0f, job.roll);
                cam.fieldOfView = job.fov;
                cam.nearClipPlane = Mathf.Min(cam.nearClipPlane, 0.05f);

                int ss = Mathf.Clamp(job.supersample, 1, 4);
                int w = job.width * ss, h = job.height * ss;
                rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 1 };
                rt.Create();
                cam.targetTexture = rt;
                cam.aspect = (float)w / h;
                cam.Render();
                cam.Render(); // the second pass has the volume and temporal state settled

                var prevActive = RenderTexture.active;
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGB24, false, false);
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                tex.Apply();
                RenderTexture.active = prevActive;
                cam.targetTexture = null;

                string outPath = System.IO.Path.GetFullPath(job.output);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outPath));
                File.WriteAllBytes(outPath, tex.EncodeToPNG());
                log.Append($"camera from {(template != null ? template.name : "default")} hdr {cam.allowHDR}; wrote {w}x{h} to {outPath}");
                return log.ToString();
            }
            finally
            {
                foreach (var r in hidden) if (r != null) r.forceRenderingOff = false;
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                if (rt != null) { rt.Release(); UnityEngine.Object.DestroyImmediate(rt); }
                if (profile != null) UnityEngine.Object.DestroyImmediate(profile);
                if (temp.IsValid()) EditorSceneManager.CloseScene(temp, true);
                if (active.IsValid() && active.isLoaded) SceneManager.SetActiveScene(active);
            }
        }

        // The robot's built-in preloads (RebuiltRobotBase.preloads): the game takes them out of the hopper at spawn.
        private static void HidePreloads(GameObject go, StringBuilder log)
        {
            int n = 0;
            foreach (var mb in go.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                var prop = new SerializedObject(mb).FindProperty("preloads");
                if (prop == null || !prop.isArray) continue;
                for (int i = 0; i < prop.arraySize; i++)
                    if (prop.GetArrayElementAtIndex(i).objectReferenceValue is GameObject g && g.activeSelf) { g.SetActive(false); n++; }
            }
            if (n > 0) log.Append($"{go.name}: hid {n} preloads; ");
        }

        // As RobotBase.ApplyAllianceVisuals does at spawn.
        private static void SetBumpers(GameObject go, string alliance, StringBuilder log)
        {
            foreach (var mb in go.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                var bumpers = new SerializedObject(mb).FindProperty("bumpers");
                if (bumpers == null) continue;
                var meshes = bumpers.FindPropertyRelative("bumperMeshes");
                int index = bumpers.FindPropertyRelative("materialIndex").intValue;
                var mat = bumpers.FindPropertyRelative(alliance.ToLowerInvariant() == "red" ? "redBumperMaterial" : "blueBumperMaterial").objectReferenceValue as Material;
                if (meshes == null || mat == null) { log.Append($"{go.name}: no {alliance} bumper material; "); return; }
                int n = 0;
                for (int i = 0; i < meshes.arraySize; i++)
                {
                    if (!(meshes.GetArrayElementAtIndex(i).objectReferenceValue is MeshRenderer r)) continue;
                    var mats = r.sharedMaterials;
                    if (index < 0 || index >= mats.Length) continue;
                    mats[index] = mat;
                    r.sharedMaterials = mats;
                    n++;
                }
                log.Append($"{go.name}: {alliance} bumpers on {n} meshes ({mat.name}); ");
                return;
            }
            log.Append($"{go.name}: no bumper settings; ");
        }

        private static void Pose(GameObject go, JointPose pose, StringBuilder log)
        {
            Transform t = null;
            foreach (var c in go.GetComponentsInChildren<Transform>(true))
                if (c.name == pose.name) { t = c; break; }
            if (t == null) { log.Append($"{go.name}: no '{pose.name}'; "); return; }
            var j = t.GetComponent<ConfigurableJoint>();
            Vector3 anchor = j != null ? t.TransformPoint(j.anchor) : t.position;
            Vector3 axis = j != null ? t.TransformDirection(j.axis).normalized : t.right;
            t.RotateAround(anchor, axis, pose.angle);
            log.Append($"{go.name}: '{pose.name}' {pose.angle:F1} deg about {axis:F2} at {anchor:F3}{(j == null ? " (no joint: local X)" : "")}; ");
        }

        private static Camera FindCamera(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (c.name == name) return c;
            return null;
        }

        // The highest solid surface under a spot (field only: the robots aren't placed yet).
        private static float? FloorY(Vector3 pos)
        {
            var hits = Physics.RaycastAll(pos + Vector3.up * 0.6f, Vector3.down, 3f, ~0, QueryTriggerInteraction.Ignore);
            float? best = null;
            foreach (var hit in hits)
                if (!best.HasValue || hit.point.y > best.Value) best = hit.point.y;
            return best;
        }
    }
}
