using System;
using System.Collections.Generic;

namespace MoSim.Showcase
{
    /// <summary>
    /// One driven take for the reveal: what a person did on the controller through one segment, frame by frame, and
    /// where the robot was. The showcase replays the controller and steers each frame toward the recorded spot, so the
    /// robot retraces the drive even when the fuel bumps it a little differently.
    /// Saved as JSON under Assets/Showcase/Takes/&lt;track&gt;/&lt;segment&gt;_&lt;team&gt;.json by the editor.
    /// </summary>
    [Serializable]
    public class ShowcaseTake
    {
        public string Segment;      // ShotId name of the segment's first shot
        public int Team;
        public string Track;        // the cut it was driven against
        public string Recorded;     // local time, shown in the takes window
        public List<TakeSample> Samples = new();

        public float Duration => Samples.Count > 0 ? Samples[Samples.Count - 1].T : 0f;

        public static string Key(string segment, int team) => $"{segment}_{team}";
        public static string FileName(string segment, int team) => Key(segment, team) + ".json";
    }

    [Serializable]
    public struct TakeSample
    {
        public float T;                 // game seconds since the segment started
        public float Lx, Ly, Rx, Ry;    // raw sticks as the robot's pad got them (left stick robot-relative)
        public float Lt, Rt;
        public uint Buttons;            // GamepadState.buttons bits
        public float Px, Py, Pz, Yaw;   // robot pose on that frame
    }
}
