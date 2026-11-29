using System.Diagnostics;

namespace HydroExplorer.Utils
{
    /// <summary>
    /// Debug-only stopwatch for the project-switch path. Start() when the user
    /// picks a project, Mark() at each stage; the Output window then shows where
    /// the time goes ("[Switch +1234ms] MapView.ResetMapView: XS layer").
    /// </summary>
    public static class SwitchTimer
    {
        private static readonly Stopwatch _sw = new();

        public static void Start(string label)
        {
            _sw.Restart();
            Debug.WriteLine($"[Switch +0ms] START {label}");
        }

        [Conditional("DEBUG")]
        public static void Mark(string label)
        {
            if (!_sw.IsRunning) return;
            Debug.WriteLine($"[Switch +{_sw.ElapsedMilliseconds}ms] {label}");
        }
    }
}
