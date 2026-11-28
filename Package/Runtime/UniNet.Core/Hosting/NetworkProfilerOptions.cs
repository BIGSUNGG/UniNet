#nullable enable
namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F09 — network profiler settings. Default OFF: no collection, no per-frame work, no overlay (one bool check on the
    /// sampling path and one on each instrumented send). Configure before the session starts — a connection's send channel
    /// is wrapped when the connection attaches (or when the interest filter starts decorating it).
    /// </summary>
    public sealed class NetworkProfilerOptions
    {
        /// <summary>Turns collection on. Off means nothing is measured and the send path is untouched.</summary>
        public bool Enabled { get; set; }

        /// <summary>Draws the minimal OnGUI overlay (FPS, throughput, message counts, active objects). Off means no drawing at all.</summary>
        public bool ShowOverlay { get; set; }

        /// <summary>Frame window kept for <see cref="NetworkProfilerSnapshot.Frames"/>. Clamped to 1 or more when read.</summary>
        public int SampleWindowFrames { get; set; } = 120;

        /// <summary>
        /// CSV output file: a header plus one row per sampled frame, appended when the window fills or on
        /// <see cref="NetworkProfiling.WriteCsv"/>. <c>null</c> (default) writes no file. A relative path is resolved
        /// against <see cref="UniNetEnvironment.PersistentDataPath"/>.
        /// </summary>
        public string? CsvOutputPath { get; set; }
    }
}
