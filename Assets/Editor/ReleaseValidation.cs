using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Cimai;
using Cysharp.Threading.Tasks;
using MajdataPlay.FFmpeg;
using MajdataViewX.Base;
using MajdataViewX;
using MajdataViewX.Managers;
using MajdataViewX.Types.Protocol;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Unity.Collections;
using Unity.Jobs;
using MajProtocol.Standard;
using MajProtocol.Standard.Packets;
using WebSocketSharp;
using WebSocketSharp.Server;

public static class ReleaseValidation
{
    private static int checks;
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Release validation failed: " + message);
        checks++;
    }

    public static void Run()
    {
        var errors = new List<string>();
        void Track(string message, string stack, LogType type)
        {
            if (type is LogType.Error or LogType.Exception or LogType.Assert) errors.Add(message);
        }
        Application.logMessageReceived += Track;
        try { Validate(); }
        finally { Application.logMessageReceived -= Track; }
        Check(errors.Count == 0, string.Join("; ", errors));
        Debug.Log($"[validation] PASS: {checks} scene and clock checks");
    }

    public static void Audio()
    {
        checks = 0;
        using var mono = new NativeArray<float>(new float[] { 0, 1, 0, -1 }, Allocator.TempJob);
        using var converted = new NativeArray<float>(16, Allocator.TempJob);
        new AudioManager.AudioResampleJob
        {
            Source = mono, Output = converted, Ratio = 0.5f, SourceChannels = 1, SrcFrameLimit = 3
        }.Schedule(8, 4).Complete();
        var expected = new float[] { 0, 0.5f, 1, 0.5f, 0, -0.5f, -1, -1 };
        for (var i = 0; i < expected.Length; i++)
        {
            Check(Math.Abs(converted[i * 2] - expected[i]) < 0.00001, "Mono left resampling");
            Check(Math.Abs(converted[i * 2 + 1] - expected[i]) < 0.00001, "Mono right duplication");
        }
        using var stereo = new NativeArray<float>(new float[] { 1, -1, 0.5f, -0.5f }, Allocator.TempJob);
        using var copied = new NativeArray<float>(4, Allocator.TempJob);
        new AudioManager.AudioResampleJob
        {
            Source = stereo, Output = copied, Ratio = 1, SourceChannels = 2, SrcFrameLimit = 1
        }.Schedule(2, 2).Complete();
        for (var i = 0; i < 4; i++) Check(Math.Abs(stereo[i] - copied[i]) < 0.00001, "Stereo channel separation");
        Debug.Log($"[audio-validation] PASS: {checks} mono/stereo resampling checks");
    }

    public static void Protocol()
    {
        checks = 0;
        var previousServer = MajCtx._wsServer;
        var previousPlayer = MajCtx._playManager;
        var host = new GameObject("ProtocolValidation");
        var wsServer = host.AddComponent<WsServer>();
        MajCtx._wsServer = wsServer;
        var queue = (ConcurrentQueue<(MajdataWsService Session, byte[] Data, bool Legacy)>)
            typeof(WsServer).GetField("MessageQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wsServer);
        var dispatch = typeof(MajdataWsService).GetMethod("DispatchAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        var replies = new ConcurrentQueue<byte[]>();

        // Bind an available loopback port; exercise the actual WebSocket session
        // and packet dispatcher without starting the player or loading a chart.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var server = new WebSocketServer(IPAddress.Loopback, port);
        server.AddWebSocketService<MajdataWsService>(WsServer.Endpoint.SERVICE_PATH);
        try
        {
            server.Start();
            using var client = new WebSocket($"ws://127.0.0.1:{port}{WsServer.Endpoint.SERVICE_PATH}");
            client.OnMessage += (_, e) => replies.Enqueue(e.RawData);
            client.Connect();
            Check(client.IsAlive, "Protocol client connection");

            void RoundTrip(byte[] request, byte[] expected, string label)
            {
                client.Send(request);
                (MajdataWsService Session, byte[] Data, bool Legacy) pending = default;
                Check(SpinWait.SpinUntil(() => queue.TryDequeue(out pending), 3000), label + " request queued");
                ((UniTask)dispatch.Invoke(pending.Session, new object[] { pending.Data })).GetAwaiter().GetResult();
                byte[] reply = null;
                Check(SpinWait.SpinUntil(() => replies.TryDequeue(out reply), 3000), label + " response received");
                Check(reply.SequenceEqual(expected), label + " response packet");
            }

            RoundTrip(new HandshakeRequest { protocolVersion = Properties.ProtocolVersion }.ToBytes(),
                new HandshakeResponse { accepted = true }.ToBytes(), "Matching handshake");

            // An unavailable playback adapter forces the real handler's error
            // path without initializing the game or loading media.
            MajCtx._playManager = null;
            RoundTrip(new SimaiRequest
                {
                    content = "(120){4}1,E", title = "", artist = "",
                    difficultyValue = "", designer = "", difficultyIndex = 0
                }.ToBytes(),
                new SimaiResponse { accepted = false }.ToBytes(), "Failed chart parse");
            RoundTrip(new HandshakeRequest { protocolVersion = Properties.ProtocolVersion }.ToBytes(),
                new HandshakeResponse { accepted = true }.ToBytes(), "Session after failed parse");

            RoundTrip(new HandshakeRequest { protocolVersion = Properties.ProtocolVersion + 1 }.ToBytes(),
                new HandshakeResponse { accepted = false }.ToBytes(), "Mismatched handshake");
            Check(SpinWait.SpinUntil(() => !client.IsAlive, 3000), "Mismatched handshake closes connection");
        }
        finally
        {
            server.Stop();
            UnityEngine.Object.DestroyImmediate(host);
            MajCtx._wsServer = previousServer;
            MajCtx._playManager = previousPlayer;
        }
        Debug.Log($"[protocol-validation] PASS: {checks} WebSocket response checks");
    }

    private static void Validate()
    {
        checks = 0;
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/Game.unity", OpenSceneMode.Single);
        var objects = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).ToArray();
        foreach (var transform in objects)
        {
            Check(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(transform.gameObject) == 0,
                "Missing script on " + transform.name);
            foreach (var component in transform.GetComponents<MonoBehaviour>())
            {
                var serialized = new SerializedObject(component);
                var property = serialized.GetIterator();
                while (property.NextVisible(true))
                    if (property.propertyType == SerializedPropertyType.ObjectReference)
                        Check(property.objectReferenceValue != null || property.objectReferenceEntityIdValue.Equals(default(UnityEngine.EntityId)),
                            "Missing reference: " + transform.name + "." + property.propertyPath);
            }
        }
        var background = objects.Select(t => t.GetComponent<BgManager>()).FirstOrDefault(c => c != null);
        Check(background != null && background.GetComponent<FFmpegVideoPlayer>() != null, "FFmpeg background component");
        var backgroundSettings = new SerializedObject(background);
        foreach (var property in new[] { "coverRenderer", "videoRenderer", "fullscreenBgMaterial", "circledBgMaterial", "defaultBg" })
            Check(backgroundSettings.FindProperty(property).objectReferenceValue != null, "Background " + property);
        var recorder = objects.Select(t => t.GetComponent<ScreenRecorder>()).FirstOrDefault(c => c != null);
        Check(recorder != null && recorder.GetComponent<FFmpegCameraCapturer>() != null, "FFmpeg capture component");
        Check(objects.Any(t => t.name == "BgCover" && t.GetComponent<SpriteRenderer>() != null), "Cover overlay");
        Check(objects.Any(t => t.name == "BgOutsideCover" && t.GetComponent<SpriteRenderer>() != null), "Outside overlay");
        Check(objects.Any(t => t.name == "CanvasButtons"), "Playback controls");

        var testObject = new GameObject("ClockValidation");
        try
        {
            MajBurst.__DataSS.Data = new MajBurstData();
            var clock = testObject.AddComponent<TimeProvider>();
            clock.SetOffset(0.25);
            clock.SetStartTime(2, 1, PlaybackMode.Normal);
            Check(Math.Abs(clock.NoteTime - 1.75) < 0.1, "Offset at play start");
            clock.ResetState();
            clock.SetStartTime(4, 1, PlaybackMode.Normal);
            Check(Math.Abs(clock.NoteTime - 3.75) < 0.1, "Offset survives stop/restart");
            clock.Pause();
            Check(!clock.IsStart, "Pause stops clock");
            clock.SetStartTime(0, 0.75f, PlaybackMode.Record, 60);
            Check(Math.Abs(clock.AudioTime + TimeProvider.SONG_DETAIL_OFFSET) < 0.00001, "First recording frame origin");
            Check(Math.Abs(MajBurst.TimeData.deltaTime - 0.75 / 60) < 0.00001, "Recording speed/FPS step");
            typeof(TimeProvider).GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(clock, null);
            Check(Math.Abs(clock.AudioTime - (-5 + 0.75 / 60)) < 0.00001, "Second recording frame step");
            clock.ResetState();
            clock.LoadSV(Array.Empty<SimaiTiming>());
            Check(MajBurst.TimeData.SVListLength == 0 && MajBurst.TimeData.SVFuncArgsLength == 0, "Empty SV clears native table lengths");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(testObject);
        }
    }
}
