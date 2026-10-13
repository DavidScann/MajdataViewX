#nullable enable

using System.IO;
using UnityEngine;

namespace MajdataViewX.Utils
{
    public static class TexLoader
    {
        public static Texture2D LoadTexture(string path, int maxDimension = 0)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!File.Exists(path))
                return tex;
            var bytes = File.ReadAllBytes(path);
            tex.LoadImage(bytes);
            if (maxDimension > 0 && (tex.width > maxDimension || tex.height > maxDimension))
                tex = DownscaleBilinear(tex, maxDimension);
            return tex;
        }

        public static Sprite LoadSprite(string path, int maxDimension = 0)
        {
            var tex = LoadTexture(path, maxDimension);
            return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f));
        }

        private static Texture2D DownscaleBilinear(Texture2D source, int maxDimension)
        {
            var scale = Mathf.Min(
                (float)maxDimension / source.width,
                (float)maxDimension / source.height);
            var targetWidth = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
            var targetHeight = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
            var downscaled = new Texture2D(targetWidth, targetHeight, TextureFormat.RGBA32, false);
            for (var y = 0; y < targetHeight; y++)
            {
                var v = (y + 0.5f) / targetHeight;
                for (var x = 0; x < targetWidth; x++)
                {
                    var u = (x + 0.5f) / targetWidth;
                    downscaled.SetPixel(x, y, source.GetPixelBilinear(u, v));
                }
            }
            downscaled.Apply(false, false);
            Object.Destroy(source);
            return downscaled;
        }
    }
}
