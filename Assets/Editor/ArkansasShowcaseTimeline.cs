using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace MoSim.EditorTools
{
    /// <summary>
    /// The reveal's edit timeline, written beside its recording so DaVinci Resolve opens the whole reveal as one clip
    /// per shot, in order and named (File > Import > Timeline). Two files, the same cuts:
    ///   .fcpxml  links the video by its path, names each clip and puts a marker on it; when the overlay was recorded
    ///            to its own file, each clip carries its stretch of the overlay on the track above (V2);
    ///   .edl     (CMX 3600) the fallback, picture only: import the video into the media pool first.
    /// Each clip is a stretch of the recording itself, so the music runs on unbroken across the cuts.
    /// </summary>
    public static class ArkansasShowcaseTimeline
    {
        public struct Clip
        {
            public string Name;
            public int Start; // first video frame
            public int End;   // one past its last frame
        }

        /// <summary>The overlay's own file (transparent), recorded beside the picture.</summary>
        public class Overlay
        {
            public string Path;
            public int Offset; // how many frames after the picture's first frame its first frame was recorded
            public int Frames;
        }

        /// <summary>Clips from the director's cuts (rendered frame numbers) and the recorder's first recorded frame.</summary>
        public static List<Clip> BuildClips(IList<(string name, int renderedFrame)> cuts, int firstRenderedFrame, int totalFrames)
        {
            var clips = new List<Clip>();
            for (int i = 0; i < cuts.Count; i++)
            {
                int start = Mathf.Clamp(cuts[i].renderedFrame - firstRenderedFrame, 0, totalFrames);
                int end = i + 1 < cuts.Count ? Mathf.Clamp(cuts[i + 1].renderedFrame - firstRenderedFrame, 0, totalFrames) : totalFrames;
                if (end <= start) continue; // over before the video's first frame, or two cuts on one frame
                clips.Add(new Clip { Name = $"{clips.Count + 1:00} {cuts[i].name}", Start = start, End = end });
            }
            return clips;
        }

        public static void WriteFcpxml(string path, string videoPath, List<Clip> clips, int totalFrames, int fps, int audioRate, string title,
            Overlay overlay = null)
        {
            string T(int frames) => frames == 0 ? "0s" : $"{frames}/{fps}s";
            string FileUri(string file) => new Uri(Path.GetFullPath(file)).AbsoluteUri;
            string uri = FileUri(videoPath);
            string seqRate = audioRate switch { 44100 => "44.1k", 96000 => "96k", _ => "48k" };

            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<!DOCTYPE fcpxml>");
            sb.AppendLine("<fcpxml version=\"1.8\">");
            sb.AppendLine("  <resources>");
            sb.AppendLine($"    <format id=\"r1\" name=\"FFVideoFormat1080p{fps}\" frameDuration=\"1/{fps}s\" width=\"1920\" height=\"1080\"/>");
            sb.AppendLine($"    <asset id=\"r2\" name=\"{X(Path.GetFileNameWithoutExtension(videoPath))}\" start=\"0s\" duration=\"{T(totalFrames)}\" " +
                          $"hasVideo=\"1\" format=\"r1\" hasAudio=\"1\" audioSources=\"1\" audioChannels=\"2\" audioRate=\"{audioRate}\" src=\"{X(uri)}\"/>");
            if (overlay != null)
                sb.AppendLine($"    <asset id=\"r3\" name=\"{X(Path.GetFileNameWithoutExtension(overlay.Path))}\" start=\"0s\" duration=\"{T(overlay.Frames)}\" " +
                              $"hasVideo=\"1\" format=\"r1\" src=\"{X(FileUri(overlay.Path))}\"/>");
            sb.AppendLine("  </resources>");
            sb.AppendLine("  <library>");
            sb.AppendLine($"    <event name=\"{X(title)}\">");
            sb.AppendLine($"      <project name=\"{X(title)} (clips)\">");
            sb.AppendLine($"        <sequence format=\"r1\" duration=\"{T(totalFrames)}\" tcStart=\"0s\" tcFormat=\"NDF\" audioLayout=\"stereo\" audioRate=\"{seqRate}\">");
            sb.AppendLine("          <spine>");
            int at = 0;
            foreach (var c in clips)
            {
                if (c.Start > at) sb.AppendLine($"            <gap name=\"Gap\" offset=\"{T(at)}\" start=\"0s\" duration=\"{T(c.Start - at)}\"/>");
                sb.AppendLine($"            <asset-clip name=\"{X(c.Name)}\" ref=\"r2\" offset=\"{T(c.Start)}\" start=\"{T(c.Start)}\" duration=\"{T(c.End - c.Start)}\" format=\"r1\" tcFormat=\"NDF\">");
                if (overlay != null)
                {
                    // Its stretch of the overlay, connected above it (lane 1 = V2) on the same frames. A connected
                    // clip's offset is in its parent's time, which starts at the parent's start.
                    int from = Math.Max(c.Start, overlay.Offset);
                    int to = Math.Min(c.End, overlay.Offset + overlay.Frames);
                    if (to > from)
                        sb.AppendLine($"              <asset-clip name=\"{X(c.Name)} (overlay)\" ref=\"r3\" lane=\"1\" offset=\"{T(from)}\" start=\"{T(from - overlay.Offset)}\" " +
                                      $"duration=\"{T(to - from)}\" format=\"r1\" tcFormat=\"NDF\"/>");
                }
                sb.AppendLine($"              <marker start=\"{T(c.Start)}\" duration=\"1/{fps}s\" value=\"{X(c.Name)}\"/>");
                sb.AppendLine("            </asset-clip>");
                at = c.End;
            }
            sb.AppendLine("          </spine>");
            sb.AppendLine("        </sequence>");
            sb.AppendLine("      </project>");
            sb.AppendLine("    </event>");
            sb.AppendLine("  </library>");
            sb.AppendLine("</fcpxml>");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        public static void WriteEdl(string path, string videoPath, List<Clip> clips, int fps, string title)
        {
            string TC(int frames, int hours)
            {
                int f = frames % fps, s = frames / fps;
                return $"{s / 3600 + hours:00}:{s / 60 % 60:00}:{s % 60:00}:{f:00}";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"TITLE: {title}");
            sb.AppendLine("FCM: NON-DROP FRAME");
            sb.AppendLine();
            int n = 1;
            foreach (var c in clips)
            {
                // source: the video's own time from 00:00:00:00; record: the timeline, from 01:00:00:00
                sb.AppendLine($"{n:000}  AX       AA/V  C        {TC(c.Start, 0)} {TC(c.End, 0)} {TC(c.Start, 1)} {TC(c.End, 1)}");
                sb.AppendLine($"* FROM CLIP NAME: {Path.GetFileName(videoPath)}");
                sb.AppendLine($"* COMMENT: {c.Name}");
                sb.AppendLine();
                n++;
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        private static string X(string s) =>
            s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
