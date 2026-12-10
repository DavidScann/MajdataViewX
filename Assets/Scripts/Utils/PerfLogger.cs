using System;
using UnityEngine;

namespace MajdataViewX.Utils
{
    /// <summary>
    /// One summary line per second into the player log: fps, frame time
    /// spread, FrameTimingManager breakdown (main/render/GPU) and the GC
    /// collection rate. Enabled with MAJDATA_PERF=1; inert otherwise.
    /// </summary>
    internal static class PerfLogger
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (Environment.GetEnvironmentVariable("MAJDATA_PERF") != "1")
                return;
            var go = new GameObject(nameof(PerfSampler));
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<PerfSampler>();
        }
    }

    internal sealed class PerfSampler : MonoBehaviour
    {
        readonly FrameTiming[] _timings = new FrameTiming[16];
        double _next;
        double _sum;
        float _min = float.MaxValue;
        float _max;
        int _frames;
        int _lastGc;
        long _tUpdate;
        double _workSum;
        int _workN;

        private void Update()
        {
            _tUpdate = System.Diagnostics.Stopwatch.GetTimestamp();
            var dt = Time.unscaledDeltaTime;
            _sum += dt;
            _frames++;
            if (dt < _min) _min = dt;
            if (dt > _max) _max = dt;
            if (Time.unscaledTimeAsDouble < _next)
                return;
            _next = Time.unscaledTimeAsDouble + 1.0;

            var gc = System.GC.CollectionCount(0) - _lastGc;
            _lastGc = System.GC.CollectionCount(0);
            var sb = new System.Text.StringBuilder(128);
            sb.Append("[Perf] fps=").Append(Math.Round(_frames / (float)_sum))
              .Append(" frameAvg=").Append((_sum / MathF.Max(1, _frames)) * 1000f).Append("ms")
              .Append(" frameMin=").Append(_min * 1000f).Append("ms")
              .Append(" frameMax=").Append(_max * 1000f).Append("ms");

            var captured = FrameTimingManager.GetLatestTimings((uint)_timings.Length, _timings);
            double main = 0, render = 0, gpu = 0;
            var n = 0;
            for (var i = 0; i < captured; i++)
            {
                if (_timings[i].cpuMainThreadFrameTime <= 0)
                    continue;
                main += _timings[i].cpuMainThreadFrameTime;
                render += _timings[i].cpuRenderThreadFrameTime;
                gpu += _timings[i].gpuFrameTime;
                n++;
            }
            if (n > 0)
                sb.Append(" main=").Append(main / n).Append("ms")
                  .Append(" render=").Append(render / n).Append("ms")
                  .Append(" gpu=").Append(gpu / n).Append("ms");
            if (_workN > 0)
                sb.Append(" work=").Append(_workSum / _workN).Append("ms");
            sb.Append(" gc=").Append(gc).Append("/s");
            Debug.Log(sb.ToString());

            _sum = 0;
            _frames = 0;
            _min = float.MaxValue;
            _max = 0;
            _workSum = 0;
            _workN = 0;
        }

        private System.Collections.IEnumerator Start()
        {
            var eof = new WaitForEndOfFrame();
            while (true)
            {
                yield return eof;
                _workSum += (System.Diagnostics.Stopwatch.GetTimestamp() - _tUpdate) * 1000.0
                            / System.Diagnostics.Stopwatch.Frequency;
                _workN++;
            }
        }
    }
}
