#if UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX || UNITY_EDITOR
#define SHM_USABLE
#endif

using Cimai;
using MajdataViewX.Base;
using MajdataViewX.Types.Protocol;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
#if SHM_USABLE
using EasyShm;
#endif
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using static MajdataViewX.Base.MajBurst;
using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    public class TimeProvider : MonoBehaviour
    {
        // TODO: 审阅三方时间轴同步怎么个事儿，然后给它测稳了。。对play的ffmpeg应该要提交一个pr，，
        public bool IsStart { get; private set; }
        public bool IsRecord { get; private set; }

        //audio get this value
        public double AudioTime { get; private set; }
        //notes get this value
        public double NoteTime { get; private set; }
        public float CurrentSpeed => IsRecord ? Time.timeScale : _speed;

        private NativeList<(float time, float sVeloc)> _svList = new(20, Allocator.Persistent);
        private NativeArray<(float k, float b)> _svFuncArgs;

        public static bool SVHasNegative;
        public float FakeNoteTime => TimeData.GetPositionAtTime((float)NoteTime);
        private MemoryMappedFile _legacyMap;
        private MemoryMappedViewAccessor _legacyClock;

        private MemoryMappedViewAccessor LegacyClock
        {
            get
            {
                if (_legacyClock != null) return _legacyClock;
                var stream = new FileStream(MajEnv.MmfAudioTimePath, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.ReadWrite);
                if (stream.Length < sizeof(float)) stream.SetLength(sizeof(float));
                _legacyMap = MemoryMappedFile.CreateFromFile(stream, null, sizeof(float),
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
                return _legacyClock = _legacyMap.CreateViewAccessor();
            }
        }

        private double _startAt; //the beginning of the audio is 0
        private double _offset;
        private float _speed;
        /// <summary>录制模式每帧固定的游戏时间步长（speed / fps）；captureFramerate 已按帧计时，不再依赖 Time.timeAsDouble。</summary>
        private double _recordTime;
        private double _recordStep;

        private readonly Stopwatch _playbackClock = new();



#if SHM_USABLE
        private readonly ISharedMemory<double> _shm =
            SharedMemory.CreateOrOpen<double>(MajEnv.PlayheadShmName, 1);
#endif

        public const double SONG_DETAIL_OFFSET = 5.0;

        private void Awake()
        {
            _timeProvider = this;
            ResetState();
        }

        private void Update()
        {
            TimeData.IsStart = IsStart;
            TimeData.deltaTime = IsRecord ? (float)_recordStep : Time.deltaTime;
            if (!IsStart)
            {
#if SHM_USABLE
                AudioTime = _wsServer != null && _wsServer.UseLegacyClock
                    ? LegacyClock.ReadSingle(0) : _shm.Span[0];
#endif
                NoteTime = AudioTime - _offset;
                TimeData.NoteTime = (float)NoteTime;
                return;
            }

            if (IsRecord)
                AudioTime = _recordTime += _recordStep;
            else
                AudioTime = _startAt + _playbackClock.Elapsed.TotalSeconds * _speed;

#if SHM_USABLE
            _shm.Span[0] = AudioTime;
            if (_wsServer != null && _wsServer.UseLegacyClock)
                LegacyClock.Write(0, (float)AudioTime);
#endif

            NoteTime = AudioTime - _offset;
            TimeData.NoteTime = (float)NoteTime;
        }

        public unsafe void LoadSV(ReadOnlySpan<SimaiTiming> commaTimings)
        {
            _svList.Clear();
            SVHasNegative = false;
            TimeData.SVListLength = 0;
            TimeData.SVFuncArgsLength = 0;
            if (_svFuncArgs.IsCreated) _svFuncArgs.Dispose();
            foreach (var timing in commaTimings)
            {
                if (_svList.Length == 0 || !Mathf.Approximately(_svList[^1].sVeloc, timing.SVeloc))
                {
                    _svList.Add(((float)timing.Time, timing.SVeloc));
                    if (timing.SVeloc < 0) SVHasNegative = true;
                }
            }
            if (_svList.Length == 0)
            {
                _noteManager?.RebakeFakeTimes();
                return;
            }

            _svFuncArgs = new(_svList.Length + 1, Allocator.Persistent);

            var pos = 0f;
            var lastTime = 0f;
            var lastSpeed = 1f;

            _svFuncArgs[0] = (1, 0);

            for (var i = 0; i < _svList.Length; i++)
            {
                var (time, sveloc) = _svList[i];
                pos += lastSpeed * (time - lastTime);

                // 使用当前点的时间和当前新的速度构建往后的运动方程
                _svFuncArgs[i + 1] = (sveloc, pos - sveloc * time);
                lastTime = time;
                lastSpeed = sveloc;
            }

            TimeData.SVListPtr = _svList.GetUnsafeReadOnlyPtr();
            TimeData.SVListLength = _svList.Length;
            TimeData.SVFuncArgsPtr = _svFuncArgs.GetUnsafeReadOnlyPtr();
            TimeData.SVFuncArgsLength = _svFuncArgs.Length;
            _noteManager?.RebakeFakeTimes();
        }

        public void SetOffset(double offset) => _offset = offset;
        public void SetStartTime(double startAt, float speed, PlaybackMode mode, int fps = 60)
        {
            ResetState();

            _startAt = startAt;
            _speed = speed;

            switch (mode)
            {
                case PlaybackMode.Normal:
                    {
                        _speed = speed;
                        Time.captureFramerate = 0;
                        _playbackClock.Restart();
                    }
                    break;
                case PlaybackMode.IncludeOp:
                    {
                        _startAt -= SONG_DETAIL_OFFSET;
                        _speed = speed;
                        Time.captureFramerate = 0;
                        _playbackClock.Restart();
                    }
                    break;
                case PlaybackMode.Record:
                    {
                        IsRecord = true;
                        _startAt -= SONG_DETAIL_OFFSET;
                        // 固定步进：一帧渲染就推进 speed/fps 的游戏时间，和视频帧号严格 1:1，
                        // 不受真实渲染速度与 timeScale 组合语义影响。
                        _recordStep = Mathf.Max(speed, 0.01f) / (double)Mathf.Max(1, fps);
                        _recordTime = _startAt - _recordStep;
                        Time.timeScale = speed;
                        Time.captureFramerate = fps;
                    }
                    break;
            }

            IsStart = true;
            //calculate immediately
            Update();
        }


        public void Pause()
        {
            if (!IsStart) return;
            _startAt = AudioTime;
            _playbackClock.Reset();
            IsStart = false;
        }

        public void ResetState()
        {
            // 注释掉的为停止时要保留的状态
            IsStart = false;
            IsRecord = false;
            //AudioTime = 0f;
            //NoteTime = 0f;
            _startAt = 0f;
            //_offset = 0f;
            _speed = 1f;
            _recordStep = 0f;
            _recordTime = 0;
            _playbackClock.Reset();
            Time.timeScale = 1f;
            Time.captureFramerate = 0;
        }

        private void OnDestroy()
        {
            _legacyClock?.Dispose();
            _legacyMap?.Dispose();
#if SHM_USABLE
            _shm.Dispose();
#endif
            if (_svList.IsCreated) _svList.Dispose();
            if (_svFuncArgs.IsCreated) _svFuncArgs.Dispose();
        }
    }

    [BurstCompile]
    public struct TimeDataB
    {
        public bool IsStart;
        public float NoteTime;
        public readonly float FakeNoteTime => GetPositionAtTime(NoteTime);

        /// <summary>
        /// 录制模式时恒为FRAME_LENGTH_SEC，因此无法与Time.xxx配合使用！！！
        /// </summary>
        public float deltaTime;

        public unsafe void* SVListPtr;
        public int SVListLength;
        public unsafe void* SVFuncArgsPtr;
        public int SVFuncArgsLength;

        private readonly unsafe ReadOnlySpan<(float time, float sVeloc)> SVList => new(SVListPtr, SVListLength);
        private readonly unsafe ReadOnlySpan<(float k, float b)> SVFuncArgs => new(SVFuncArgsPtr, SVFuncArgsLength);


        public readonly float GetPositionAtTime(float t)
        {
            if (SVList.Length == 0)
                return t;
            if (t < SVList[0].time)
                return t;
            if (t >= SVList[^1].time)
                return SVFuncArgs[^1].k * t + SVFuncArgs[^1].b;

            // 二分查找
            var low = 0;
            var high = SVList.Length - 1;
            while (low <= high)
            {
                var mid = (low + high) >> 1;
                if (t < SVList[mid].time)
                {
                    if (mid == 0 || t >= SVList[mid - 1].time) return SVFuncArgs[mid].k * t + SVFuncArgs[mid].b;
                    high = mid - 1;
                }
                else low = mid + 1;
            }
            return SVFuncArgs[^1].k * t + SVFuncArgs[^1].b;
        }

        public readonly float GetFrame() => NoteTime * 1000 / 16.6667f;
    }
}
