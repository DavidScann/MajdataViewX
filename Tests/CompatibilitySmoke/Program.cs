using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Cimai;
using ManagedBass;
using MajdataViewX.Types.Audio;
using MajdataViewX.Types.MajWs;
using MajdataViewX.Types.Protocol;
using MajdataViewX.Utils;
using MajProtocol.Standard;
using MajProtocol.Generated;
using MajProtocol.Standard.Packets;
using Newtonsoft.Json.Linq;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    checks++;
}

var recordingRoot = Path.Combine(Path.GetTempPath(), "majdata-record-" + Guid.NewGuid().ToString("N"));
try
{
    var recordingPath = MajdataViewX.Base.MajEnv.PrepareRecordingDirectory(recordingRoot);
    Check(Directory.Exists(recordingPath), "Fresh installation creates recording directory");
    var existingRecording = Path.Combine(recordingPath, "existing.mp4");
    File.WriteAllText(existingRecording, "recording");
    Check(MajdataViewX.Base.MajEnv.PrepareRecordingDirectory(recordingRoot) == recordingPath &&
        File.ReadAllText(existingRecording) == "recording", "Existing recordings survive directory preparation");
}
finally { if (Directory.Exists(recordingRoot)) Directory.Delete(recordingRoot, true); }

var resourceRoot = Path.Combine(Path.GetTempPath(), "majdata-apk-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(resourceRoot);
try
{
    string CreateArchive(string name, params (string Path, string Content)[] files)
    {
        var path = Path.Combine(resourceRoot, name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(file.Path).Open());
            writer.Write(file.Content);
        }
        return path;
    }

    var apk = CreateArchive("base.apk",
        ("assets/Skin/nested/tap.png", "tap"), ("assets/Skin/nested/tap.png.meta", "meta"),
        ("assets/SFX/tap.wav", "sound"), ("assets/Other/file", "other"));
#if UNITY_ANDROID
    UnityEngine.Application.dataPath = apk;
    UnityEngine.Application.streamingAssetsPath = "jar:file://" + apk + "!/assets";
    UnityEngine.Application.persistentDataPath = Path.Combine(resourceRoot, "persistent");
    typeof(MajdataViewX.Base.MajEnv).GetMethod("InitializeBaseResources",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, null);
    Check(File.Exists(Path.Combine(UnityEngine.Application.persistentDataPath, "Skin/nested/tap.png")) &&
        File.Exists(Path.Combine(UnityEngine.Application.persistentDataPath, "SFX/tap.wav")),
        "Android startup extracts resources from APK into persistent storage");
#endif
    var skin = Path.Combine(resourceRoot, "Skin");
    var sfx = Path.Combine(resourceRoot, "SFX");
    Check(MajdataViewX.Base.MajEnv.ExtractBaseResource(apk, "Skin", skin) &&
        File.ReadAllText(Path.Combine(skin, "nested/tap.png")) == "tap", "APK nested skin extraction");
    Check(!File.Exists(Path.Combine(skin, "nested/tap.png.meta")), "APK extraction skips Unity metadata");
    Check(MajdataViewX.Base.MajEnv.ExtractBaseResource(apk, "SFX", sfx) &&
        File.ReadAllText(Path.Combine(sfx, "tap.wav")) == "sound", "APK sound extraction");
    File.WriteAllText(Path.Combine(sfx, "tap.wav"), "custom");
    Check(MajdataViewX.Base.MajEnv.ExtractBaseResource(apk, "SFX", sfx) &&
        File.ReadAllText(Path.Combine(sfx, "tap.wav")) == "custom", "APK extraction preserves custom resources");
    var missing = Path.Combine(resourceRoot, "Missing");
    Check(!MajdataViewX.Base.MajEnv.ExtractBaseResource(apk, "Missing", missing) &&
        !Directory.Exists(missing), "Missing APK resources do not leave an empty installation");

    var invalidApk = CreateArchive("invalid.apk",
        ("assets/Skin/valid.png", "partial"), ("assets/Skin/../escape", "invalid"));
    var retry = Path.Combine(resourceRoot, "Retry");
    var rejected = false;
    try { MajdataViewX.Base.MajEnv.ExtractBaseResource(invalidApk, "Skin", retry); }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected && !Directory.Exists(retry) &&
        Directory.GetDirectories(resourceRoot, "Retry.tmp-*").Length == 0,
        "Failed APK extraction cleans partial resources");
    Check(MajdataViewX.Base.MajEnv.ExtractBaseResource(apk, "Skin", retry),
        "APK extraction retries after failure");
}
finally { Directory.Delete(resourceRoot, true); }

foreach (var json in new[] { "{\"type\":6}", " \r\n\t{\"type\":6}" })
    Check(WireFrame.IsJson(Encoding.UTF8.GetBytes(json)), "Legacy JSON frame classification");
Check(!WireFrame.IsJson(Array.Empty<byte>()), "Empty frame classification");
Check(!WireFrame.IsJson(new byte[] { 1, 0, 2 }), "Binary frame classification");

var settings = new MajdataViewX.Types.MajSetting.MajViewSetting
{
    AbsolutePerfect = true, WideHands = true, ExportWidth = 1920,
    ExportHeight = 1080, ExportCodec = MajdataViewX.Types.Enums.ExportCodec.HEVC
};
var request = new MajWsRequest
{
    Type = MajWsRequestType.Play, PlayMode = PlaybackMode.Preview,
    ViewSetting = settings, Speed = 0.75f, Offset = -0.125f, ClockCount = 4
};
var encoded = WsJson.Serialize(request);
var decoded = WsJson.Deserialize<MajWsRequest>(encoded)!;
Check((int)decoded.PlayMode == 3, "Preview enum compatibility");
Check(decoded.ViewSetting!.WideHands && decoded.ViewSetting.AbsolutePerfect, "Fork autoplay settings");
Check(decoded.ViewSetting.ExportWidth == 1920 && (int)decoded.ViewSetting.ExportCodec == 1, "Export controls compatibility");
Check(decoded.Speed == 0.75f && decoded.Offset == -0.125f && decoded.ClockCount == 4, "Timing controls round trip");
var keys = JObject.Parse(encoded);
Check(keys["playMode"]!.Value<int>() == 3 && keys["viewSetting"]!["wideHands"]!.Value<bool>(), "Editor JSON wire keys");
var server = new PacketSink();
((IMajProtocolServer)server).Handle(new SimaiRequest
{
    content = "(120){4}1,2,3,4,E", offset = 0.25,
    title = "Compatibility", artist = "Test", difficultyValue = "12", designer = "Test", difficultyIndex = 4
}.ToBytes());
Check(server.Content == "(120){4}1,2,3,4,E" && server.Offset == 0.25, "Binary Simai routing");
((IMajProtocolServer)server).Handle(new PlayRequest { position = 1.5, speed = 0.75f, record = true }.ToBytes());
Check(server.Record && server.Position == 1.5, "Binary Play routing");

unsafe SimaiChart Parse(string text)
{
    var source = Encoding.UTF8.GetBytes(text);
    fixed (byte* pointer = source) return SimaiChart.Parse(pointer, source.Length);
}
using (var chart = Parse("(120){4}1,2h[4:1],C1h[4:1],1-5[4:1],E"))
{
    Check(chart.Timings.Length > 0 && chart.Notes.Length >= 4, "Cimai mixed chart parsing");
    Check(chart.SlideParts.Length > 0, "Cimai structured slide parts");
    foreach (var timing in chart.Timings)
        Check((ulong)timing.NotesFirst + timing.NotesCount <= (ulong)chart.Notes.Length, "Cimai timing bounds");
}
using (var chart = Parse("(120){4}" + string.Join('/', Enumerable.Repeat("1", 160_000)) + ",E"))
    Check(chart.Notes.Length == 160_000, "Cimai 160,000 stacked notes");

Check(Bass.Init(0, 44100), $"BASS no-sound initialization: {Bass.LastError}");
var temp = Path.Combine(Path.GetTempPath(), "majdata-compat-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    foreach (var (extension, codec) in new[] { ("wav", "pcm_s16le"), ("mp3", "libmp3lame"), ("ogg", "libvorbis"), ("opus", "libopus"), ("m4a", "aac") })
    {
        var file = Path.Combine(temp, "track." + extension);
        var info = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-ac", "2", "-c:a", codec, file })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Check(process.ExitCode == 0, $"Audio fixture {extension}: {errors}");
        using var sample = new AudioSample(file);
        Check(sample.Length > 1.9 && sample.Length < 2.2, $"{extension} length: {sample.Length}");
        sample.CurrentSec = 0.75;
        Check(Math.Abs(sample.CurrentSec - 0.75) < 0.04, $"{extension} seek: {sample.CurrentSec}");
        sample.Volume = 0.4f;
        Check(Math.Abs(sample.Volume - 0.4f) < 0.001, $"{extension} volume");
        Console.WriteLine($"PASS audio {extension}: length/seek/volume");
    }
}
finally
{
    Bass.Free();
    Directory.Delete(temp, true);
}
Console.WriteLine($"PASS: {checks} compatibility checks");

sealed class PacketSink : IMajProtocolServer
{
    public string? Content;
    public double Offset, Position;
    public bool Record;
    public void OnHandshakeRequestReceived(HandshakeRequest req) { }
    public void OnFilesRequestReceived(FilesRequest req) { }
    public void OnSimaiRequestReceived(SimaiRequest req) { Content = req.content; Offset = req.offset; }
    public void OnPlayRequestReceived(PlayRequest req) { Position = req.position; Record = req.record; }
    public void OnPauseRequestReceived(PauseRequest req) { }
    public void OnOptionsRequestReceived(OptionsRequest req) { }
    public void OnStateRequestReceived(StateRequest req) { }
    public void OnUnloadRequestReceived(UnloadRequest req) { }
}
