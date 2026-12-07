using System;
using System.IO;
using System.Threading;
using MajdataPlay.FFmpeg;
using MajdataPlay.FFmpeg.Internal;
using UnityEngine;

public static class MediaValidation
{
    public static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), "majdata-video-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var format in new[] { VideoEncodingFormat.H264, VideoEncodingFormat.HEVC, VideoEncodingFormat.AV1 })
            {
                var video = Path.Combine(folder, format + ".mp4");
                var options = new EncoderOptions
                {
                    Width = 64, Height = 64, FrameRate = 30, MaximumSoftwareThreads = 2,
                    Format = format, PreferredEncoderType = VideoEncoderType.Software,
                    BitRate = 400_000, MaximumBitRate = 600_000
                };
                using (var encoder = new FFmpegVideoEncoder(options))
                {
                    encoder.Open(video, CancellationToken.None);
                    var pixels = new byte[64 * 64 * 4];
                    for (var frame = 0; frame < 30; frame++)
                    {
                        for (var pixel = 0; pixel < pixels.Length; pixel += 4)
                        {
                            pixels[pixel] = (byte)(frame * 7);
                            pixels[pixel + 1] = (byte)((pixel / 4) % 255);
                            pixels[pixel + 2] = 120;
                            pixels[pixel + 3] = 255;
                        }
                        encoder.Encode(pixels, frame, false);
                    }
                    encoder.Complete();
                    if (encoder.EncodedFrames != 30) throw new InvalidOperationException("Encoder lost frames: " + format);
                }
                var count = 0;
                using (var decoder = new FFmpegVideoDecoder(new DecoderOptions { ThreadCount = 2, ConversionThreadCount = 1 }))
                {
                    decoder.Open(video, CancellationToken.None);
                    double last = -1;
                    while (true)
                    {
                        using var frame = decoder.ReadFrame();
                        if (frame == null) break;
                        if (frame.Width != 64 || frame.Height != 64 || frame.DataSize != 64 * 64 * 4 || frame.PresentationTime < last)
                            throw new InvalidOperationException("Decoded pixels/timestamps invalid: " + format);
                        last = frame.PresentationTime;
                        if (++count > 100) throw new InvalidOperationException("Decoder did not drain");
                    }
                    if (count != 30) throw new InvalidOperationException($"Decoded {count}/30 frames: {format}");
                    decoder.Seek(0.5);
                    using var sought = decoder.ReadFrame();
                    if (sought == null || Math.Abs(sought.PresentationTime - 0.5) > 0.1)
                        throw new InvalidOperationException("Video seek failed: " + format);
                }
                var outputPath = Path.Combine(folder, format + ".muxed.mp4");
                var samples = new float[44100 * 2];
                for (var i = 0; i < 44100; i++)
                    samples[i * 2] = samples[i * 2 + 1] = 0.1f * (float)Math.Sin(i * 2 * Math.PI * 440 / 44100);
                var audio = new byte[samples.Length * sizeof(float)];
                Buffer.BlockCopy(samples, 0, audio, 0, audio.Length);
                using (var pcm = new MemoryStream(audio))
                using (var output = File.Create(outputPath))
                    FFmpegMediaMuxer.Mux(video, pcm, 44100, 2, output, MediaContainerFormat.MP4, TimeSpan.Zero);
                if (new FileInfo(outputPath).Length <= 0) throw new InvalidOperationException("Mux output empty: " + format);
                Debug.Log($"[media-validation] PASS: {format}: 30 encoded/decoded frames, seek, audio mux");
            }
        }
        finally { Directory.Delete(folder, true); }
    }
}
