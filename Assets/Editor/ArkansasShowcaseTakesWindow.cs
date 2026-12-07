using System;
using System.Collections.Generic;
using System.IO;
using MoSim.Showcase;
using UnityEditor;
using UnityEngine;
using Soundtrack = MoSim.Showcase.ArkansasShowcaseDirector.Soundtrack;
using TakeCam = MoSim.Showcase.ArkansasShowcaseDirector.TakeCam;

namespace MoSim.EditorTools
{
    /// <summary>
    /// Drive the reveal's robots yourself: pick a part of the video and a robot, drive it from your controller through
    /// that part, and the showcase replays your drive from then on (robots with no take keep their scripted moves).
    /// </summary>
    public class ArkansasShowcaseTakesWindow : EditorWindow
    {
        private const string PrefTrack = "MoSim.ArkansasShowcase.Takes.Track";
        private const string PrefFieldCentric = "MoSim.ArkansasShowcase.Takes.FieldCentric";
        private const string PrefCamera = "MoSim.ArkansasShowcase.Takes.Camera";
        private const string PrefOnlyMine = "MoSim.ArkansasShowcase.Takes.OnlyMine";

        private Vector2 _scroll;
        private readonly Dictionary<string, (DateTime stamp, ShowcaseTake take)> _cache = new();

        [MenuItem("Tools/Modding/Arkansas/Showcase Takes (Drive the Robots)")]
        public static void Open() => GetWindow<ArkansasShowcaseTakesWindow>("Showcase Takes");

        private static Soundtrack Track
        {
            get => (Soundtrack)EditorPrefs.GetInt(PrefTrack, 0);
            set => EditorPrefs.SetInt(PrefTrack, (int)value);
        }

        private static bool FieldCentric
        {
            get => EditorPrefs.GetBool(PrefFieldCentric, true);
            set => EditorPrefs.SetBool(PrefFieldCentric, value);
        }

        private static TakeCam StartCamera
        {
            get => (TakeCam)EditorPrefs.GetInt(PrefCamera, 0);
            set => EditorPrefs.SetInt(PrefCamera, (int)value);
        }

        private static bool OnlyMine
        {
            get => EditorPrefs.GetBool(PrefOnlyMine, true);
            set => EditorPrefs.SetBool(PrefOnlyMine, value);
        }

        private void OnInspectorUpdate() => Repaint(); // live status while a segment runs

        private void OnGUI()
        {
            EditorGUILayout.HelpBox(
                "Press Drive next to a robot, then drive it with your controller once the countdown reaches GO. " +
                "The take saves when that part of the video ends; stop Play Mode to throw it away. " +
                "Robots with no take keep their scripted moves, and the full clip replays every take.\n\n" +
                "The robot's own controls: LT intake, RT shoot (5454 also fires in manual with it), LB manual shoot, " +
                "RB pass, D-pad climb / stow, face buttons for each robot's specials. Start and Select do nothing here. " +
                "C cycles the camera: the shot's camera, the driver station, behind the robot. The video always uses the shot's camera.",
                MessageType.Info);

            bool playing = EditorApplication.isPlayingOrWillChangePlaymode;
            using (new EditorGUI.DisabledScope(playing))
            {
                Track = (Soundtrack)EditorGUILayout.EnumPopup("Cut", Track);
                FieldCentric = EditorGUILayout.Popup("Steering", FieldCentric ? 0 : 1,
                    new[] { "Field-centric (from the blue driver station)", "Robot-centric" }) == 0;
                StartCamera = (TakeCam)EditorGUILayout.Popup("Camera at the start", (int)StartCamera,
                    new[] { "The shot's camera", "Blue driver station", "Behind the robot (robot-centric)" });
                OnlyMine = EditorGUILayout.Popup(new GUIContent("Other robots while driving",
                        "In the parts with all three robots. The part before it still plays as the video has it."),
                    OnlyMine ? 0 : 1, new[] { "Only my robot", "Show them (their takes or scripts)" }) == 0;
                if (StartCamera == TakeCam.Robot && FieldCentric)
                    EditorGUILayout.HelpBox("Robot-centric steering matches this camera: stick up drives the way the camera faces.", MessageType.None);
            }

            string status = playing ? ArkansasShowcaseRecorder.Status() : ArkansasShowcaseRecorder.LastTakeMessage;
            if (!string.IsNullOrEmpty(status)) EditorGUILayout.HelpBox(status, MessageType.None);

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            using (new EditorGUI.DisabledScope(playing))
            {
                foreach (var seg in ArkansasShowcaseDirector.Segments)
                    DrawSegment(seg.shot, seg.label, seg.teams);
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(playing))
            {
                if (GUILayout.Button($"Record the full clip ({Track}) with the takes", GUILayout.Height(30)))
                {
                    ArkansasShowcaseRecorder.Run(Track);
                    GUIUtility.ExitGUI();
                }
            }
        }

        private void DrawSegment(ArkansasShowcaseDirector.ShotId shot, string label, int[] teams)
        {
            string segment = shot.ToString();
            ArkansasShowcaseDirector.SegmentRange(Track, shot, out float start, out float end);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(label, EditorStyles.boldLabel, GUILayout.MinWidth(160));
            EditorGUILayout.LabelField($"{start:F1}s - {end:F1}s  ({end - start:F1}s)", GUILayout.Width(150));
            if (GUILayout.Button(new GUIContent("Preview", "Play this part with its takes, without recording"), GUILayout.Width(70)))
            {
                ArkansasShowcaseRecorder.PreviewTake(Track, segment, StartCamera);
                GUIUtility.ExitGUI();
            }
            EditorGUILayout.EndHorizontal();

            foreach (int team in teams)
            {
                string path = ArkansasShowcaseRecorder.TakePath(Track, segment, team);
                var take = Cached(path);
                var other = Track == Soundtrack.VivaldiWinter ? Soundtrack.ThisIsNew : Soundtrack.VivaldiWinter;
                var otherTake = take == null ? Cached(ArkansasShowcaseRecorder.TakePath(other, segment, team)) : null;

                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField(team.ToString(), GUILayout.Width(44));

                string state;
                if (take != null)
                {
                    state = $"Your take: {take.Duration:F1}s, driven {take.Recorded}";
                    if (take.Duration < end - start - 0.15f) state += "  (shorter than this part: it stops at the end)";
                }
                else if (otherTake != null)
                    state = $"Uses your {other} take ({otherTake.Duration:F1}s)";
                else
                    state = "Scripted";
                EditorGUILayout.LabelField(state, take != null ? EditorStyles.label : EditorStyles.miniLabel, GUILayout.MinWidth(200));

                if (GUILayout.Button(take != null ? "Redo" : "Drive", GUILayout.Width(60)))
                {
                    ArkansasShowcaseRecorder.DriveTake(Track, segment, team, FieldCentric, StartCamera, OnlyMine);
                    GUIUtility.ExitGUI();
                }
                using (new EditorGUI.DisabledScope(!File.Exists(Full(ArkansasShowcaseRecorder.PrevTakePath(Track, segment, team)))))
                {
                    if (GUILayout.Button(new GUIContent("Undo", "Swap back to the take before this one"), GUILayout.Width(50)))
                        SwapWithPrevious(segment, team);
                }
                using (new EditorGUI.DisabledScope(take == null))
                {
                    if (GUILayout.Button("Clear", GUILayout.Width(50)) &&
                        EditorUtility.DisplayDialog("Clear take", $"Move {team}'s {label} take ({Track}) to the trash? The robot goes back to its scripted moves.", "Move to trash", "Cancel"))
                    {
                        AssetDatabase.Refresh();
                        if (!AssetDatabase.MoveAssetToTrash(path)) Debug.LogWarning($"[ArkansasShowcase] Could not move {path} to the trash");
                        _cache.Remove(path);
                    }
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndVertical();
        }

        private void SwapWithPrevious(string segment, int team)
        {
            string cur = Full(ArkansasShowcaseRecorder.TakePath(Track, segment, team));
            string prev = Full(ArkansasShowcaseRecorder.PrevTakePath(Track, segment, team));
            string temp = cur + ".swap";
            if (File.Exists(cur)) File.Copy(cur, temp, true);
            File.Copy(prev, cur, true);
            if (File.Exists(temp))
            {
                File.Copy(temp, prev, true);
                File.Delete(temp);
            }
            else
            {
                File.Delete(prev);
            }
            _cache.Clear();
            AssetDatabase.Refresh();
        }

        private ShowcaseTake Cached(string path)
        {
            string file = Full(path);
            if (!File.Exists(file))
            {
                _cache.Remove(path);
                return null;
            }
            var stamp = File.GetLastWriteTimeUtc(file);
            if (_cache.TryGetValue(path, out var hit) && hit.stamp == stamp) return hit.take;
            var take = ArkansasShowcaseRecorder.ReadTake(path);
            _cache[path] = (stamp, take);
            return take;
        }

        private static string Full(string assetPath) =>
            Path.Combine(Path.GetFullPath(Path.Combine(Application.dataPath, "..")), assetPath);
    }
}
