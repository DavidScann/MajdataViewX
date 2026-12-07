#nullable enable

using Cysharp.Threading.Tasks;
using MajdataViewX.Base;
using MajdataViewX.Notes;
using MajdataViewX.Notes.SlideUtils;
using MajdataViewX.Types.Enums;
using MajdataViewX.Types.Protocol;
using MajdataViewX.Types.MajSetting;
using MajdataViewX.Types.MajWs;
using Cimai;
using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;
using System.Threading;
using Unity.Properties;
using UnityEngine;
using UnityEngine.SocialPlatforms;
using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    public class PlayManager : MonoBehaviour
    {
        public static ViewSummary Summary => new()
        {
            State = _state,
            ErrMsg = _errMsg,
        };

        public static ViewStatus State => _state;
        public static double Position => _timeProvider?.AudioTime ?? 0;

        private static ViewStatus _state = ViewStatus.Idle;
        private static string _errMsg = string.Empty;

        private static Thread? _audioManagerThread;
        private static int _audioManagerThreadRunning;

        private static MajViewSetting _setting = new();
        private static float _currentOffset;
        private static SimaiChart? _chart;

        // Last Update payload, kept so a stopped (default-view) player can
        // re-load the chart for a preview or the next play without an Update.
        private string _lastTitle = string.Empty;
        private string _lastArtist = string.Empty;
        private string _lastLevel = string.Empty;
        private string _lastDesigner = string.Empty;
        private int _lastDifficulty;
        // Identity of the loaded payload: an Update with the same chart text
        // and difficulty only refreshes metadata instead of reloading notes.
        private string _lastChartText = string.Empty;
        private int _lastClockCount;
        private bool _viewUnloaded;
        private int _playGeneration;

        private SpriteRenderer _bgCover = null!;
        private SpriteRenderer _bgOutsideCover = null!;
        private GameObject _canvasButtons = null!;

        private void Awake()
        {
            _playManager = this;
        }

        // 这里是游戏内部的东西的启动初始化
        private void Start()
        {
            _bgCover = GameObject.Find("BgCover").GetComponent<SpriteRenderer>();
            _bgOutsideCover = GameObject.Find("BgOutsideCover").GetComponent<SpriteRenderer>();
            _canvasButtons = GameObject.Find("CanvasButtons");

            _ = new AudioManager();
            Volatile.Write(ref _audioManagerThreadRunning, 1);
            _audioManagerThread = new Thread(() =>
            {
                while (Volatile.Read(ref _audioManagerThreadRunning) != 0)
                {
                    _audioManager.OnUpdate();
                    Thread.Sleep(1);
                }
            })
            {
                IsBackground = true,
                Name = "Majdata SFX Trigger",
                Priority = System.Threading.ThreadPriority.AboveNormal,
            };
            _audioManagerThread.Start();

            MajBurst.__DataSS.Data = new MajBurstData
            {
                TimeData = new(),
                InputData = new(),
                MultTouchHandler = new(),
                GlobalRandom = new((uint)"MajdataX".GetHashCode()),
            };
            //MajBurst.TimeData.Init();
            MajBurst.InputData.Init();
            MajBurst.MultTouchHandler.Init();

            _ = new InputManager();


            SlideTableNeo.InitializeStandardSlideTable();
            Setting(_setting, new MajVolumeSetting());
        }

        private bool CheckIsLoaded() => _audioManager.IsTrackLoaded &&
                                        _bgManager.IsCoverLoaded &&
                                        _bgManager.IsVideoLoaded;

        public async UniTask LoadAsync(string audioPath, string bgPath, string? pvPath)
        {
            while (_state is ViewStatus.Busy)
                await UniTask.Yield();
            if (_state is ViewStatus.Playing or ViewStatus.Paused)
                await StopAsync();
            _state = ViewStatus.Busy;

            try
            {
                await UniTask.SwitchToMainThread();

                //audio
                _audioManager.LoadTrack(audioPath);

                //bg
                if (File.Exists(bgPath))
                {
                    _bgManager.HasCover = true;
                    _bgManager.LoadCover(bgPath);
                }
                else
                {
                    _bgManager.HasCover = false;
                }

                //video
                if (pvPath is not null && File.Exists(pvPath))
                {
                    _bgManager.HasVideo = true;
                    _bgManager.LoadVideo(pvPath);
                }
                else
                {
                    _bgManager.ClearVideo();
                }

                _state = ViewStatus.Loaded;
            }
            catch (Exception ex)
            {
                _errMsg = ex.ToString();
                _state = ViewStatus.Error;
            }
        }

        public void Setting(MajViewSetting setting, MajVolumeSetting volumeSetting)
        {
            _setting = setting;

            NoteHelper.NoteSettingsSS.Data = new NoteSettings()
            {
                AutoPlayMode = _setting.AutoMode,
                TapSpeed = (float)(107.25 / (71.4184491 * Mathf.Pow(_setting.TapSpeed + 0.9975f, -0.985558604f))),
                TouchSpeed = _setting.TouchSpeed,
                LegacySlideLayer = _setting.LegacySlideLayer,
                SmoothSlideAnime = _setting.SmoothSlideAnime,
                MineAutoSlide = _setting.MineAutoSlide,
                AbsolutePerfect = _setting.AbsolutePerfect,
            };
            //audio
            var answerWasMuted = _audioManager.IsAnswerMuted;
            _audioManager.Setting(setting.GlobalAudioOffset, volumeSetting);
            // Muted answers skip the timing point build; a volume change in
            // either direction must rebuild or clear the stale list. The reset
            // keeps a mid-play unmute consistent (past answers stay played).
            if (answerWasMuted != _audioManager.IsAnswerMuted && _chart is { IsDisposed: false })
            {
                _audioManager.GenerateAnswerSFX(_chart, _lastClockCount);
                _audioManager.ResetAnswerSFX(_timeProvider.NoteTime);
            }
            //simulate
            _inputManager.ShowHand = _setting.ShowHand;
            //counter
            _objectCounter.Setting(_setting.ComboStatusType, _setting.UIType);
            //bg
            _bgCover.color = new Color(0f, 0f, 0f, _setting.BackgroundDim);
            _bgOutsideCover.color = new Color(0f, 0f, 0f, _setting.BackgroundOutsideDim);
            _bgManager.FullScreenBg = _setting.ResizeBg;
            //fork: Fast/Late judge display + realistic wide-hand DJAuto
            _effectManager.SetDisplayMode(setting.JudgeDisplayMode);
            InputManager.WideHands = _setting.WideHands;
        }

        public async UniTask UpdateAsync(
            string? chartText,
            int selectedDifficulty,
            string title,
            string artist,
            string level,
            string designer,
            float offset,
            int clockCount)
        {
            while (_state is ViewStatus.Busy)
                await UniTask.Yield();

            var previousState = _state;
            try
            {
                _state = ViewStatus.Busy;

                var text = chartText ?? string.Empty;

                // The editor pushes an Update after every debounced analysis while
                // typing (~9/s). When the chart text and difficulty are unchanged
                // the notes, answer timings and counters already match, so only
                // refresh the metadata that can still change instead of re-parsing
                // and rebuilding everything.
                if (_chart is { IsDisposed: false } &&
                    text == _lastChartText &&
                    selectedDifficulty == _lastDifficulty)
                {
                    _currentOffset = offset;
                    _timeProvider.SetOffset(offset);
                    _audioManager.NoteOffset = offset;

                    var newTitle = title ?? string.Empty;
                    var newArtist = artist ?? string.Empty;
                    var newLevel = level ?? string.Empty;
                    var newDesigner = designer ?? string.Empty;
                    if (newTitle != _lastTitle || newArtist != _lastArtist ||
                        newLevel != _lastLevel || newDesigner != _lastDesigner)
                    {
                        _lastTitle = newTitle;
                        _lastArtist = newArtist;
                        _lastLevel = newLevel;
                        _lastDesigner = newDesigner;
                        _dataLoader.UpdateMetadata(newTitle, newArtist, newLevel, newDesigner, selectedDifficulty);
                    }

                    if (clockCount != _lastClockCount)
                    {
                        _lastClockCount = clockCount;
                        _audioManager.GenerateAnswerSFX(_chart, clockCount);
                    }

                    _state = previousState;
                    return;
                }

                var source = System.Text.Encoding.UTF8.GetBytes(text);
                SimaiChart chart;
                unsafe
                {
                    fixed (byte* data = source)
                        chart = SimaiChart.Parse(data, source.Length);
                }

                _chart?.Dispose();
                _chart = chart;
                _currentOffset = offset;
                _timeProvider.SetOffset(offset);
                _audioManager.NoteOffset = offset;
                _lastTitle = title ?? string.Empty;
                _lastArtist = artist ?? string.Empty;
                _lastLevel = level ?? string.Empty;
                _lastDesigner = designer ?? string.Empty;
                _lastDifficulty = selectedDifficulty;
                _lastChartText = text;
                _lastClockCount = clockCount;

                //answer
                _audioManager.GenerateAnswerSFX(chart, clockCount);

                //counter
                _objectCounter.ResetLoaded();
                _objectCounter.CountNoteSum(chart);
                _objectCounter.ReportMeterBpm(text.AsSpan(), chart.Timings);

                await _dataLoader.Load(chart, _lastTitle, _lastArtist, _lastLevel, _lastDesigner, selectedDifficulty);
                _viewUnloaded = false;

                _state = previousState;
            }
            catch (Exception ex)
            {
                _errMsg = ex.ToString();
                _state = ViewStatus.Error;
                throw;
            }
        }

        /// <summary>
        /// Default view: unload the notes, reset the background and clear the
        /// dark overlay. The chart and its metadata stay in memory so
        /// EnsureViewLoadedAsync can restore the view for preview/play.
        /// </summary>
        private void UnloadView()
        {
            _noteManager.Unload();
            _bgManager.ShowDefaultView();
            _effectManager.ResetState();
            MajBurst.InputData.ResetState();
            _allPerfectManager.ResetState();
            _timeProvider.ResetState();
            _audioManager.ResetState();
            _bgCover.color = new Color(0f, 0f, 0f, 0f);
            _bgOutsideCover.color = new Color(0f, 0f, 0f, 0f);
            _viewUnloaded = true;
        }

        /// <summary>Restore the chart view after UnloadView (notes, bg, overlay).</summary>
        private async UniTask EnsureViewLoadedAsync()
        {
            if (!_viewUnloaded)
                return;
            _viewUnloaded = false;
            if (_chart is null || _chart.IsDisposed)
                return;

            await _dataLoader.Load(
                _chart, _lastTitle, _lastArtist, _lastLevel, _lastDesigner, _lastDifficulty);
            _bgManager.Show();
            _bgCover.color = new Color(0f, 0f, 0f, _setting.BackgroundDim);
            _bgOutsideCover.color = new Color(0f, 0f, 0f, _setting.BackgroundOutsideDim);
        }

        public async UniTask PlayAsync(PlaybackMode playmode, double startAt, float speed, string recordPath)
        {
            while (_state is ViewStatus.Busy)
                await UniTask.Yield();

            // Preview may interrupt playback (the editor scrubs with the Alt
            // preview modifier); the other modes require an idle/loaded view.
            if (playmode is not PlaybackMode.Preview &&
                _state is not (ViewStatus.Loaded or ViewStatus.Paused))
                return;

            var previousState = _state;
            var playGeneration = ++_playGeneration;
            _state = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                if (playmode is PlaybackMode.Preview)
                {
                    // Chart preview: stop the clock/audio if playing, restore
                    // the view after a default-view unload, then park in Paused.
                    // The editor's shared clock drives the preview position.
                    _allPerfectManager.enabled = false;
                    if (previousState is ViewStatus.Playing)
                    {
                        _timeProvider.Pause();
                        _bgManager.PauseVideo();
                        _audioManager.PauseTrack();
                        _audioManager.PauseTouchHoldSound();
                    }
                    await EnsureViewLoadedAsync();
                    _state = ViewStatus.Paused;
                    return;
                }

                var ignoreOffset = startAt - _currentOffset;
                await EnsureViewLoadedAsync();

                //bg
                _bgManager.Show();
                // The upstream FFmpeg player provides background video on every desktop platform.
                _bgManager.FullScreenBg = _setting.ResizeBg;
                //sfx
                _audioManager.ResetAnswerSFX(ignoreOffset);
                //counter
                _objectCounter.ResetCur();
                _objectCounter.CountIgnoreNoteCountAsync(_chart, ignoreOffset);
                //notes
                //MajBurst.InputData.ResetState(); in ResetLoadedNote
                _noteManager.ResetState(); //reset DJAuto hands (PlayUpdateJob is still running when IsStart==false)
                _noteManager.ResetLoadedNote(ignoreOffset);
                _noteManager.ResetLoadedPlay(ignoreOffset);
                MajBurst.MultTouchHandler.ResetMultTouchState();

                switch (playmode)
                {
                    case PlaybackMode.Normal:
                        _allPerfectManager.enabled = false;

                        _timeProvider.SetStartTime(startAt, speed, playmode);
                        _audioManager.PlayTrack();
                        break;
                    case PlaybackMode.IncludeOp:
                        _allPerfectManager.enabled = true;

                        _bgManager.PlaySongDetail();
                        _audioManager.noteSfxPlaybackRequests[AudioManager.TRACK_START] = true; //track_start

                        _timeProvider.SetStartTime(startAt, speed, playmode);
                        _audioManager.PlayTrack();
                        break;
                    case PlaybackMode.Record:
                        if (!Directory.Exists(recordPath))
                        {
                            throw new InvalidPathException($"maidata path is required");
                        }

                        _canvasButtons.SetActive(false);
                        _allPerfectManager.enabled = true;

                        _bgManager.PlaySongDetail();
                        // The export ends at the last note's END plus the All
                        // Perfect banner tail (see ComputeRecordEndTime); the
                        // loop's own overrun is only a safety net for a
                        // missing/late banner.
                        var recordEndTime = ComputeRecordEndTime();
                        RunRecordingAsync(recordPath, startAt, speed, recordEndTime, playGeneration).Forget();
                        break;
                    case PlaybackMode.Preview:
                        // Handled above (early return).
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(playmode), playmode, null);
                }

                _state = ViewStatus.Playing;
                return;
            }
            catch (Exception ex)
            {
                _errMsg = ex.ToString();
                _state = ViewStatus.Error;
                return;
            }
        }

        private async UniTask RunRecordingAsync(string path, double startAt, float speed, double endTime, int generation)
        {
            // Let PlayAsync finish entering Playing before an encoder can fail synchronously.
            await UniTask.Yield();
            if (generation != _playGeneration) return;
            try
            {
                await _screenRecorder.StartRecording(path,
                    _setting.OutputFps, _setting.ExportQuality,
                    _setting.ExportWidth, _setting.ExportHeight, _setting.ExportCodec,
                    endTime,
                    () => _timeProvider.SetStartTime(startAt, speed, PlaybackMode.Record, _setting.OutputFps));
            }
            finally
            {
                // A stop or a newer play owns state and controls after it supersedes this recording.
                if (generation == _playGeneration && this != null)
                {
                    _canvasButtons.SetActive(true);
                    UnloadView();
                    _state = CheckIsLoaded() ? ViewStatus.Loaded : ViewStatus.Idle;
                    _wsServer.SendStopResponse();
                }
            }
        }

        /// <summary>
        /// Record window end: last note's END plus the All Perfect banner
        /// tail, capped at the audio end. Chart time and AudioTime share the
        /// offset basis (first note = 0, AudioTime = NoteTime + offset), so
        /// both caps convert the same way.
        /// </summary>
        private double ComputeRecordEndTime()
        {
            const float ApShowSec = 3.5f;
            double lastNoteEnd = 0;
            if (_chart is not null && !_chart.IsDisposed)
            {
                var timings = _chart.Timings;
                for (var ti = 0; ti < timings.Length; ti++)
                {
                    var timing = timings[ti];
                    var notes = _chart.Notes.Slice((int)timing.NotesFirst, (int)timing.NotesCount);
                    for (var ni = 0; ni < notes.Length; ni++)
                    {
                        var note = notes[ni];
                        var end = note.Type switch
                        {
                            SimaiNoteType.HOLD or SimaiNoteType.TOUCHHOLD =>
                                timing.Time + note.Duration,
                            // Slide end = shoot time + slide duration, matching
                            // NoteManager.Loader (shootTime = Time + SlideShootDelay).
                            SimaiNoteType.SLIDE =>
                                timing.Time + note.SlideShootDelay + note.Duration,
                            _ => timing.Time,
                        };
                        if (end > lastNoteEnd) lastNoteEnd = end;
                    }
                }
            }
            var recordEndTime = Math.Min(
                _audioManager.TrackLength + _currentOffset,
                lastNoteEnd + ApShowSec + _currentOffset);
            Debug.Log($"[PlayManager] record: TrackLength={_audioManager.TrackLength:F2}s " +
                      $"lastNoteEnd={lastNoteEnd:F2}s recordEndTime={recordEndTime:F2}s");
            if (recordEndTime <= 0)
            {
                // A failed track decode collapses the record window to zero
                // and ends the export after ~1s with no notes judged. Run to
                // the chart-derived end instead of silently truncating.
                recordEndTime = lastNoteEnd + ApShowSec;
                Debug.LogWarning($"[PlayManager] track length unavailable ({_audioManager.TrackLength:F2}s); " +
                                 $"export will run to the chart end ({recordEndTime:F2}s)");
            }
            return recordEndTime;
        }

        public async UniTask PauseAsync()
        {
            while (_state is ViewStatus.Busy)
                await UniTask.Yield();

            if (_state is not ViewStatus.Playing)
                return;

            _state = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                _timeProvider.Pause();

                _bgManager.PauseVideo();

                _audioManager.PauseTrack();
                _audioManager.PauseTouchHoldSound();

                _state = ViewStatus.Paused;
            }
            catch (Exception ex)
            {
                _errMsg = ex.ToString();
                _state = ViewStatus.Error;
            }
        }

        public async UniTask StopAsync()
        {
            while (_state is ViewStatus.Busy)
                await UniTask.Yield();

            if (_state is not (ViewStatus.Playing or ViewStatus.Paused or ViewStatus.Error))
                return;

            ++_playGeneration;
            _state = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                _screenRecorder.StopRecording();
                _canvasButtons.SetActive(true);
                await UniTask.Yield();

                // Default view: unload notes/background/overlay. The chart
                // stays in memory for the next play or an Alt scrub preview.
                UnloadView();

                _state = CheckIsLoaded() ? ViewStatus.Loaded : ViewStatus.Idle;
            }
            catch (Exception ex)
            {
                _errMsg = ex.ToString();
                _state = ViewStatus.Error;
            }
        }

        public async UniTask<bool> ParseAsync(string? content, float offset, string title,
            string artist, string level, string designer, int difficulty)
        {
            await UpdateAsync(content, difficulty, title, artist, level, designer, offset, 4);
            return State is not ViewStatus.Error;
        }

        public async UniTask<bool> UnloadAsync()
        {
            await StopAsync();
            if (State is ViewStatus.Error) return false;
            UnloadView();
            _chart?.Dispose();
            _chart = null;
            _currentOffset = 0;
            _timeProvider.SetOffset(0);
            _objectCounter.ResetLoaded();
            _state = ViewStatus.Idle;
            return true;
        }

        private void OnDestroy()
        {
            _chart?.Dispose();
            _chart = null;
            Volatile.Write(ref _audioManagerThreadRunning, 0);
            if (_audioManagerThread is { IsAlive: true } &&
                _audioManagerThread != Thread.CurrentThread)
            {
                _audioManagerThread.Join();
            }
            _audioManagerThread = null;

            _audioManager.OnDestroy();
            _inputManager.OnDestroy();
            MajBurst.InputData.Dispose();
        }
    }
}
