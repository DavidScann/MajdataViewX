using MajdataViewX.Base;
using MajdataViewX.Notes;
using MajdataViewX.Notes.NoteDatas;
using MajdataViewX.Notes.Updaters;
using MajdataViewX.Types.Input;
using MajdataViewX.Types.Notes.RenderData;
using MajdataViewX.Types.Rendering;
using MajdataViewX.Utils;
using MajdataViewX.Utils.Extensions;
using Cimai;
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;

using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    public partial class NoteManager : MonoBehaviour
    {
        private const int NOTE_CAPACITY_FLOOR = 4096;
        private const int NOTE_CAPACITY_CEILING = 65536;
        private const int SLIDE_CAPACITY_FLOOR = 4096;
        private const int SLIDE_CAPACITY_CEILING = 65536;
        private const float RENDER_WINDOW_LEAD_SEC = 8f;
        private const float RENDER_WINDOW_TAIL_SEC = 5f;

        public float NoteDensity { get; private set; }

        NativeList<TapData> taps = new(1024, Allocator.Persistent);
        NativeList<EachLineData> eachLines = new(512, Allocator.Persistent);
        NativeList<HoldData> holds = new(1024, Allocator.Persistent);
        NativeList<SlideData> slides = new(1024, Allocator.Persistent);
        NativeList<TouchData> touches = new(1024, Allocator.Persistent);
        NativeList<TouchHoldData> touchHolds = new(1024, Allocator.Persistent);

        NativeList<DJAutoPlayData> plays = new(2048, Allocator.Persistent);

        [SerializeField]
        AnimationCurve DJAutoMoveCurve;

        NativeList<int> touchGroupTotalCounts = new(256, Allocator.Persistent);
        NativeList<int> touchGroupJudgedCounts = new(256, Allocator.Persistent);
        NativeList<CoverResult> touchGroupCoverResults = new(256, Allocator.Persistent);

        NativeList<int> touchHoldGroupTotalCounts = new(256, Allocator.Persistent);
        NativeList<int> touchHoldGroupPressedCounts = new(256, Allocator.Persistent);
        NativeList<CoverResult> touchHoldGroupCoverResults = new(256, Allocator.Persistent);

        RenderGroup<LineRenderData> _tapLineGroup;
        RenderGroup<LineRenderData> _eachLineGroup;
        RenderGroup<SimpleRenderData> _slideGroup;
        RenderGroup<NotesRenderData> _notesGroup;
        RenderGroup<MaskRenderData> _thBorderGroup;
        RenderGroup<SimpleRenderData> _touchGroup;
        RenderGroup<HitRenderData> _hitSwipeGroup;
        bool _isHitSwipeGroupLockedThisFrame;

        Material _matHit;
        Mesh _hitMesh;

        GraphicsBuffer _noteUvsBuffer;
        Material _matLine;
        Material _matSimple;
        Material _matNotes;
        Material _matMask;
        Mesh _lineMesh;
        Mesh _quadMesh;
        int _renderCapacityMultiplier = 1;
        int _renderNoteCapacity;
        int _renderSlideCapacity;

        JobHandle _prevChain;
        bool _isJobScheduledThisFrame;
        float _lastDbgLog;

        readonly DJAutoSim _djAutoSim = new();

        void Awake()
        {
            _noteManager = this;
        }
        void Start()
        {
            _lineMesh = MeshGenerator.CreateRingMesh(32, 0.5f, 0.3f);
            _quadMesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");

            //REMEMBER TO FORCE INCLUDE
            _matLine = new Material(Shader.Find("Custom/NoteLine"));
            _matSimple = new Material(Shader.Find("Custom/NoteSimple"));
            _matNotes = new Material(Shader.Find("Custom/NoteRich"));
            _matMask = new Material(Shader.Find("Custom/NoteMask"));
            _matHit = new Material(Shader.Find("Custom/Hit"));
            _hitMesh = MeshGenerator.CreateCircleMesh(8, 1f, true);

            CreateRenderGroups(NOTE_CAPACITY_FLOOR, SLIDE_CAPACITY_FLOOR);

            _noteUvsBuffer = new(
                GraphicsBuffer.Target.Structured,
                _noteSkinManager.Uvs.Length,
                sizeof(float) * 4);
            _noteUvsBuffer.SetData(_noteSkinManager.Uvs, 0, 0, _noteSkinManager.Uvs.Length);

            void SetupMaterial(Material mat)
            {
                mat.SetBuffer("_SpriteRects", _noteUvsBuffer);
                mat.SetTexture("_MainTex", _noteSkinManager.Atlas);
                mat.SetVector(
                    "_AtlasSize",
                    new Vector4(
                        _noteSkinManager.Atlas.width,
                        _noteSkinManager.Atlas.height,
                        0,
                        0));
                mat.SetFloat("_PixelsPerUnit", 100);
            }
            SetupMaterial(_matLine);
            SetupMaterial(_matSimple);
            SetupMaterial(_matNotes);
            SetupMaterial(_matMask);

            _djAutoMoveCurve = new(DJAUTO_CURVE_RESOLUTION, Allocator.Persistent);
            for (var i = 0; i < DJAUTO_CURVE_RESOLUTION; i++)
            {
                var t = i / (float)(DJAUTO_CURVE_RESOLUTION - 1);
                _djAutoMoveCurve[i] = DJAutoMoveCurve.Evaluate(t);
            }

            // 字段初始化器只给全零(DJAutoHand)，首播前显式重置为正确的空闲初始态(CurIdx=-1)，
            // 否则全零的 CurIdx=0 会让两手都误跟踪 hits[0]。
            ResetDJAutoHands();
        }

        private void CreateRenderGroups(int noteCapacity, int slideCapacity)
        {
            _renderNoteCapacity = noteCapacity;
            _renderSlideCapacity = slideCapacity;
            _renderCapacityMultiplier = Math.Max(1, noteCapacity / NOTE_CAPACITY_FLOOR);

            _tapLineGroup = new RenderGroup<LineRenderData>(_matLine, _lineMesh, 0, noteCapacity);
            _eachLineGroup = new RenderGroup<LineRenderData>(_matLine, _lineMesh, 1, noteCapacity);
            _slideGroup = new RenderGroup<SimpleRenderData>(_matSimple, _quadMesh, 2, slideCapacity);
            _notesGroup = new RenderGroup<NotesRenderData>(_matNotes, _quadMesh, 3, noteCapacity);
            _thBorderGroup = new RenderGroup<MaskRenderData>(_matMask, _quadMesh, 4, noteCapacity);
            _touchGroup = new RenderGroup<SimpleRenderData>(_matSimple, _quadMesh, 5, noteCapacity);
            _hitSwipeGroup = new RenderGroup<HitRenderData>(_matHit, _hitMesh, 6, noteCapacity);
        }

        private void DisposeRenderGroups()
        {
            _tapLineGroup?.Dispose();
            _eachLineGroup?.Dispose();
            _slideGroup?.Dispose();
            _notesGroup?.Dispose();
            _thBorderGroup?.Dispose();
            _touchGroup?.Dispose();
            _hitSwipeGroup?.Dispose();
        }

        private void ConfigureRenderCapacity(SimaiChart chart)
        {
            var noteCount = 0;
            foreach (var timing in chart.Timings)
            {
                noteCount += timing.Notes.Length;
            }
            var lastNoteTime = chart.Timings[^1].Time;

            NoteDensity = lastNoteTime > 0d
                ? noteCount / (float)lastNoteTime
                : noteCount > 0 ? float.PositiveInfinity : 0f;

            // Sweep note lifetimes over the loaded lists to find the peak
            // concurrent render instances. Windows are generous upper bounds
            // on approach + judge tails; undersizing is safe anyway
            // (RenderGroup clamps and logs overflows) and only costs memory.
            var events = new List<(float time, int notes, int arrows)>(
                (taps.Length + holds.Length + slides.Length + touches.Length + touchHolds.Length + eachLines.Length) * 2 + 16);
            void AddInterval(float start, float end, int notes, int arrows)
            {
                events.Add((start - RENDER_WINDOW_LEAD_SEC, notes, arrows));
                events.Add((end + RENDER_WINDOW_TAIL_SEC, -notes, -arrows));
            }
            for (var i = 0; i < taps.Length; i++)
                AddInterval(taps[i].Time, taps[i].Time, 1, 0);
            for (var i = 0; i < holds.Length; i++)
                AddInterval(holds[i].time, holds[i].time + holds[i].LastFor, 1, 0);
            for (var i = 0; i < touches.Length; i++)
                AddInterval(touches[i].time, touches[i].time, 1, 0);
            for (var i = 0; i < touchHolds.Length; i++)
                AddInterval(touchHolds[i].time, touchHolds[i].time + touchHolds[i].LastFor, 1, 0);
            for (var i = 0; i < eachLines.Length; i++)
                AddInterval(eachLines[i].time, eachLines[i].time, 1, 0);
            for (var i = 0; i < slides.Length; i++)
            {
                ref var slide = ref slides.ElementRef(i);
                AddInterval(slide.tapTime, slide.shootTime + slide.LastFor, 1, slide.slideArrowsCount);
            }
            events.Sort((a, b) => a.time.CompareTo(b.time));

            var curNotes = 0;
            var curArrows = 0;
            var maxNotes = 0;
            var maxArrows = 0;
            foreach (var (_, notes, arrows) in events)
            {
                curNotes += notes;
                curArrows += arrows;
                if (curNotes > maxNotes) maxNotes = curNotes;
                if (curArrows > maxArrows) maxArrows = curArrows;
            }

            var noteCapacity = Math.Clamp(NextPow2(maxNotes * 2 + 128), NOTE_CAPACITY_FLOOR, NOTE_CAPACITY_CEILING);
            var slideCapacity = Math.Clamp(NextPow2(maxArrows * 2 + 128), SLIDE_CAPACITY_FLOOR, SLIDE_CAPACITY_CEILING);

            // The editor eval harness (DJAutoEval) drives Load without Start,
            // so the groups may not exist yet: record the wish and return.
            if (_notesGroup == null)
            {
                _renderNoteCapacity = noteCapacity;
                _renderSlideCapacity = slideCapacity;
                _renderCapacityMultiplier = Math.Max(1, noteCapacity / NOTE_CAPACITY_FLOOR);
                return;
            }
            if (noteCapacity == _renderNoteCapacity && slideCapacity == _renderSlideCapacity) return;

            _prevChain.Complete();
            _isJobScheduledThisFrame = false;
            DisposeRenderGroups();
            CreateRenderGroups(noteCapacity, slideCapacity);
            Debug.Log($"[NoteManager] render capacity: notes={noteCapacity} " +
                      $"(peak concurrent {maxNotes}), slides={slideCapacity} " +
                      $"(peak arrows {maxArrows}), total notes {noteCount}.");
        }

        private static int NextPow2(int v)
        {
            if (v <= 1) return 1;
            v--;
            v |= v >> 1;
            v |= v >> 2;
            v |= v >> 4;
            v |= v >> 8;
            v |= v >> 16;
            return v + 1;
        }

        void Update()
        {
            _prevChain.Complete();
            // hitSwipeGroup 必须在 BeginHandler 之前锁定并设好 hitRender/HitWriteCountPtr：
            // 用户输入（BeginHandler 内）与 PlayUpdateJob 都直接写这两个指针。
            _isHitSwipeGroupLockedThisFrame = MajBurst.InputData.ShowHand;
            if (_isHitSwipeGroupLockedThisFrame)
            {
                _hitSwipeGroup.AdvanceWrite();
                var hitRenderArr = _hitSwipeGroup.LockForWrite();
                _hitSwipeGroup.ResetCount();
                unsafe
                {
                    MajBurst.InputData.hitRender = (HitRenderData*)hitRenderArr.GetUnsafePtr();
                    MajBurst.InputData.HitWriteCountPtr = _hitSwipeGroup.WriteCountPtr;
                }
            }

            if (Time.unscaledTime - _lastDbgLog >= 1f)
            {
                _lastDbgLog = Time.unscaledTime;
                Debug.Log($"[dbg] f={Time.frameCount} t={_timeProvider.NoteTime:F3} " +
                          $"mode={(int)NoteHelper.Settings.AutoPlayMode} " +
                          $"n={taps.Length + holds.Length + slides.Length + touches.Length + touchHolds.Length} " +
                          $"simTicks={_djAutoSim.TotalTicks}");
            }
            _inputManager.BeginHandler(); // 这里牵扯到用户输入，需要一直调用

            unsafe
            {
                _djAutoSim.Step(_timeProvider.NoteTime, new DJAutoSim.SimContext
                {
                    Taps = taps,
                    Holds = holds,
                    Slides = slides,
                    Touches = touches,
                    TouchHolds = touchHolds,
                TouchGroupCoverResults = touchGroupCoverResults,
                TouchHoldGroupCoverResults = touchHoldGroupCoverResults,
                TouchGroupTotalCounts = touchGroupTotalCounts,
                TouchGroupJudgedCounts = touchGroupJudgedCounts,
                    SfxRequests = _audioManager.SfxRequestsPtr,
                    JudgeEffectRequests = _effectManager.JudgeEffectRequestsPtr,
                    ReportResults = _objectCounter.ReportRequestsWriter,
                });
            }

            if (taps.Length + eachLines.Length + holds.Length + slides.Length + touches.Length + touchHolds.Length == 0) return;

            _tapLineGroup.AdvanceWrite();
            _eachLineGroup.AdvanceWrite();
            _slideGroup.AdvanceWrite();
            _notesGroup.AdvanceWrite();
            _thBorderGroup.AdvanceWrite();
            _touchGroup.AdvanceWrite();

            var tapLinesRender = _tapLineGroup.LockForWrite();
            var eachLinesRender = _eachLineGroup.LockForWrite();
            var slidesRender = _slideGroup.LockForWrite();
            var notesRender = _notesGroup.LockForWrite();
            var maskRender = _thBorderGroup.LockForWrite();
            var touchesRender = _touchGroup.LockForWrite();

            unsafe
            {
                _tapLineGroup.ResetCount();
                _eachLineGroup.ResetCount();
                _slideGroup.ResetCount();
                _notesGroup.ResetCount();
                _thBorderGroup.ResetCount();
                _touchGroup.ResetCount();

                if (touchHoldGroupTotalCounts.Length > 0)
                {
                    for (int i = 0; i < touchHoldGroupTotalCounts.Length; i++)
                        touchHoldGroupPressedCounts[i] = 0;
                    for (int i = 0; i < touchHolds.Length; i++)
                    {
                        ref var t = ref touchHolds.ElementRef(i);
                        if (t.groupId != -1)
                        {
                            if (t.isEnd)
                            {
                                touchHoldGroupTotalCounts[t.groupId]--;
                                t.groupId = -1;
                            }
                            else if (MajBurst.InputData.GetSensorState(t.sensor).Status)
                            {
                                touchHoldGroupPressedCounts[t.groupId]++;
                            }
                        }
                    }
                }

                JobHandle h = default;

                if (plays.Length > 0)
                {
                    h = new PlayUpdateJob
                    {
                        _djAutoMoveCurve = _djAutoMoveCurve,
                        plays = plays.AsArray(),
                        hands = _djAutoHands,
                    }.Schedule(h);
                }

                // DJAuto持续输入必须先续占下一帧的手，Tap/Touch 只能使用剩余额度，因此hold/slide类note先update
                // DJAuto continuous inputs claim this tick's hands first; taps/touches use the rest, so holds/slides update first.
                if (holds.Length > 0)
                    h = new HoldUpdateJob
                    {
                        holds = holds.AsArray(),
                        tapLinesRender = tapLinesRender,
                        notesRender = notesRender,
                        TapLinesWriteCountPtr = _tapLineGroup.WriteCountPtr,
                        NotesWriteCountPtr = _notesGroup.WriteCountPtr,
                        SfxRequests = _audioManager.SfxRequestsPtr,
                        JudgeEffectRequests = _effectManager.JudgeEffectRequestsPtr,
                        ReportResults = _objectCounter.ReportRequestsWriter,
                    }.Schedule(holds.Length, 128, h);

                if (slides.Length > 0)
                    h = new SlideUpdateJob
                    {
                        slides = slides.AsArray(),
                        slidesRender = slidesRender,
                        notesRender = notesRender,
                        SlidesWriteCountPtr = _slideGroup.WriteCountPtr,
                        NotesWriteCountPtr = _notesGroup.WriteCountPtr,
                        SfxRequests = _audioManager.SfxRequestsPtr,
                        ReportResults = _objectCounter.ReportRequestsWriter,
                        HideCriticalSlideOk = _effectManager.HideCriticalSlideOk,
                    }.Schedule(slides.Length, 128, h);

                if (touchHolds.Length > 0)
                    h = new TouchHoldUpdateJob
                    {
                        touchHolds = touchHolds.AsArray(),
                        simpleRender = touchesRender,
                        SimpleWriteCountPtr = _touchGroup.WriteCountPtr,
                        maskRender = maskRender,
                        MaskWriteCountPtr = _thBorderGroup.WriteCountPtr,
                        SfxRequests = _audioManager.SfxRequestsPtr,
                        JudgeEffectRequests = _effectManager.JudgeEffectRequestsPtr,
                        ReportResults = _objectCounter.ReportRequestsWriter,
                        touchGroupTotalCounts = touchGroupTotalCounts.AsArray(),
                        touchGroupJudgedCounts = touchGroupJudgedCounts.AsArray(),
                        touchHoldGroupTotalCounts = touchHoldGroupTotalCounts.AsArray(),
                        touchHoldGroupPressedCounts = touchHoldGroupPressedCounts.AsArray(),
                    }.Schedule(touchHolds.Length, 128, h);

                if (taps.Length > 0)
                    h = new TapUpdateJob
                    {
                        taps = taps.AsArray(),

                        tapLinesRender = tapLinesRender,
                        notesRender = notesRender,

                        tapLinesWriteCountPtr = _tapLineGroup.WriteCountPtr,
                        notesWriteCountPtr = _notesGroup.WriteCountPtr,
                        SfxRequests = _audioManager.SfxRequestsPtr,
                        JudgeEffectRequests = _effectManager.JudgeEffectRequestsPtr,
                        ReportResults = _objectCounter.ReportRequestsWriter,
                    }.Schedule(taps.Length, 128, h);

                if (eachLines.Length > 0)
                    h = new EachLineUpdateJob
                    {
                        eachLines = eachLines.AsArray(),
                        eachLinesRender = eachLinesRender,
                        EachLinesWriteCountPtr = _eachLineGroup.WriteCountPtr,
                    }.Schedule(eachLines.Length, 64, h);

                if (touches.Length > 0)
                    h = new TouchUpdateJob
                    {
                        touches = touches.AsArray(),
                        touchesRender = touchesRender,
                        TouchesWriteCountPtr = _touchGroup.WriteCountPtr,
                        SfxRequests = _audioManager.SfxRequestsPtr,
                        JudgeEffectRequests = _effectManager.JudgeEffectRequestsPtr,
                        ReportResults = _objectCounter.ReportRequestsWriter,
                        touchGroupTotalCounts = touchGroupTotalCounts.AsArray(),
                        touchGroupJudgedCounts = touchGroupJudgedCounts.AsArray(),
                    }.Schedule(touches.Length, 128, h);

                // Groups whose writers are all idle this frame provably end at
                // count 0; skip scheduling their sort jobs. The count pointer
                // can't be read here: the writer jobs are still queued/running.
                var hasNoteWriters = taps.Length + holds.Length + slides.Length > 0;
                var hasTouchWriters = touches.Length + touchHolds.Length > 0;
                var tapLineSort = hasNoteWriters ? _tapLineGroup.ScheduleSort(h) : h;
                var eachLineSort = eachLines.Length > 0 ? _eachLineGroup.ScheduleSort(h) : h;
                var slideSort = slides.Length > 0 ? _slideGroup.ScheduleSort(h) : h;
                var notesSort = hasNoteWriters ? _notesGroup.ScheduleSort(h) : h;
                var thBorderSort = touchHolds.Length > 0 ? _thBorderGroup.ScheduleSort(h) : h;
                var touchSort = hasTouchWriters ? _touchGroup.ScheduleSort(h) : h;

                _prevChain = JobHandle.CombineDependencies(
                    JobHandle.CombineDependencies(tapLineSort, eachLineSort),
                    JobHandle.CombineDependencies(slideSort, notesSort),
                    JobHandle.CombineDependencies(thBorderSort, touchSort));
            }
            _isJobScheduledThisFrame = true;
        }

        void LateUpdate()
        {
            _prevChain.Complete();

            if (_isJobScheduledThisFrame)
            {
                _tapLineGroup.UnlockWrite(false);
                _eachLineGroup.UnlockWrite(false);
                _slideGroup.UnlockWrite(false);
                _notesGroup.UnlockWrite(false);
                _thBorderGroup.UnlockWrite(false);
                _touchGroup.UnlockWrite(false);

                _tapLineGroup.Render();
                _eachLineGroup.Render();
                _slideGroup.Render();
                _notesGroup.Render();
                _thBorderGroup.Render();
                _touchGroup.Render();

                _tapLineGroup.Swap();
                _eachLineGroup.Swap();
                _slideGroup.Swap();
                _notesGroup.Swap();
                _thBorderGroup.Swap();
                _touchGroup.Swap();

                _objectCounter.ProcessReportRequests();
                _effectManager.ProcessEffectRequests();
                MajBurst.InputData.ApplyNextIndices();

                // 思来想去在th内做加减确实不比在这里遍历一次快
                // 去他妈的可读性
                {
                    int activeTouchHolds = 0;
                    for (int i = 0; i < touchHolds.Length; i++)
                    {
                        if (touchHolds[i].isHolding) activeTouchHolds++;
                    }
                    _audioManager.ActiveTouchHoldCount = activeTouchHolds;
                }

                _isJobScheduledThisFrame = false;
            }

            _inputManager.EndHandler();
            if (_isHitSwipeGroupLockedThisFrame)
            {
                _hitSwipeGroup.UnlockWrite(false);
                _hitSwipeGroup.Render();
                _hitSwipeGroup.Swap();
                _isHitSwipeGroupLockedThisFrame = false;
            }
        }

        void OnDestroy()
        {
            _prevChain.Complete();
            DisposeRenderGroups();

            _noteUvsBuffer?.Dispose();

            if (taps.IsCreated) taps.Dispose();
            if (eachLines.IsCreated) eachLines.Dispose();
            if (holds.IsCreated) holds.Dispose();
            if (slides.IsCreated) slides.Dispose();
            if (touches.IsCreated) touches.Dispose();
            if (touchHolds.IsCreated) touchHolds.Dispose();
            if (plays.IsCreated) plays.Dispose();
            if (_djAutoHands.IsCreated) _djAutoHands.Dispose();
            if (_djAutoTouchInfosThisTiming.IsCreated) _djAutoTouchInfosThisTiming.Dispose();
            if (_djAutoMoveCurve.IsCreated) _djAutoMoveCurve.Dispose();
            if (_touchComboCache.IsCreated) _touchComboCache.Dispose();

            if (touchGroupTotalCounts.IsCreated) touchGroupTotalCounts.Dispose();
            if (touchGroupJudgedCounts.IsCreated) touchGroupJudgedCounts.Dispose();
            if (touchGroupCoverResults.IsCreated) touchGroupCoverResults.Dispose();
            if (touchHoldGroupTotalCounts.IsCreated) touchHoldGroupTotalCounts.Dispose();
            if (touchHoldGroupPressedCounts.IsCreated) touchHoldGroupPressedCounts.Dispose();
            if (touchHoldGroupCoverResults.IsCreated) touchHoldGroupCoverResults.Dispose();
        }

        public void ResetState()
        {
            _prevChain.Complete();
            ResetDJAutoHands();
            _djAutoSim.Reset();
            // NOTE: must NOT clear note/group lists here. Under the binary
            // protocol Update->Load owns list lifetime (Load clears + fills);
            // PlayAsync calls ResetState at play start, so clearing would wipe
            // the loaded chart (n=0, timer ticks, nothing renders).
        }

        /// <summary>
        /// Unload the chart: clears every note/group list so nothing renders
        /// (the default view). Load() re-fills the lists from the kept chart.
        /// </summary>
        public void Unload()
        {
            _prevChain.Complete();
            ResetDJAutoHands();
            _djAutoSim.Reset();
            taps.Clear();
            eachLines.Clear();
            holds.Clear();
            slides.Clear();
            touches.Clear();
            touchHolds.Clear();

            touchGroupTotalCounts.Clear();
            touchGroupJudgedCounts.Clear();
            touchGroupCoverResults.Clear();
            touchHoldGroupTotalCounts.Clear();
            touchHoldGroupPressedCounts.Clear();
            touchHoldGroupCoverResults.Clear();
            MajBurst.MultTouchHandler.Clear();
        }
    }
}