using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ManagedBass;
using UnityEngine;

namespace MajdataViewX.Base
{
    public static class MajEnv
    {
#if UNITY_EDITOR
        // 编辑器下，指向项目根目录（Assets 的上一级）
        public static readonly string MajBase = new DirectoryInfo(Application.dataPath).Parent!.FullName;
#elif UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX
        public static string MajBase => new DirectoryInfo(Application.dataPath).Parent!.FullName;
#elif UNITY_STANDALONE_OSX
        // 打包后，Application.dataPath 的上一级在 Windows 下是 exe 目录
        // 但为了兼顾 Mac 等平台，用 AppContext 或者是 dataPath 的物理同级更安全
        public static string MajBase => System.AppDomain.CurrentDomain.BaseDirectory;
#else // Android / iOS / ...
        public static string MajBase => Application.persistentDataPath;
#endif

        public static string GetPath(string relativePath) =>
            Path.Combine(MajBase, relativePath);

        /// <summary>
        ///     首次启动时需要释放到 MajBase 的资源目录。
        ///     这些目录在 StreamingAssets 里，打包后位于安装目录（Android 上在 APK 内），
        /// </summary>
        private static readonly string[] BaseResourceDirectories = { "Skin", "SFX" };

        /// <summary>
        ///     初次启动初始化：把 StreamingAssets 的资源复制到 MajBase。
        ///     目标目录已存在则跳过，因此用户替换过的资源不会被覆盖。
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InitializeBaseResources()
        {
            try
            {
                foreach (var directoryName in BaseResourceDirectories)
                    EnsureBaseResource(directoryName);
            }
            catch (Exception e)
            {
                Debug.LogError($"[MajEnv] 释放基础资源失败: {e}");
            }
        }

        private static void EnsureBaseResource(string directoryName)
        {
            var destination = GetPath(directoryName);
            if (Directory.Exists(destination))
                return;

#if UNITY_ANDROID && !UNITY_EDITOR
            // Android StreamingAssets live under assets/ in the APK/OBB.
            if (!ExtractBaseResource(Application.dataPath, directoryName, destination))
            {
                Debug.LogWarning($"[MajEnv] StreamingAssets 中不存在 {directoryName}，跳过释放");
                return;
            }
#else
            var source = Path.Combine(Application.streamingAssetsPath, directoryName);
            if (!Directory.Exists(source))
            {
                Debug.LogWarning($"[MajEnv] StreamingAssets 中不存在 {directoryName}，跳过释放");
                return;
            }

            CopyDirectory(source, destination);
#endif
            Debug.Log($"[MajEnv] 已释放基础资源 {directoryName} -> {destination}");
        }

        internal static bool ExtractBaseResource(string archivePath, string directoryName, string destination)
        {
            if (Directory.Exists(destination)) return true;

            var prefix = "assets/" + directoryName + "/";
            var staging = Path.GetFullPath(destination) + ".tmp-" + Guid.NewGuid().ToString("N");
            var stagingPrefix = staging + Path.DirectorySeparatorChar;
            var extracted = false;
            try
            {
                using var archiveStream = File.OpenRead(archivePath);
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) ||
                        entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                        Path.GetExtension(entry.FullName).Equals(".meta", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var relativePath = entry.FullName.Substring(prefix.Length);
                    var target = Path.GetFullPath(Path.Combine(staging, relativePath));
                    if (!target.StartsWith(stagingPrefix, StringComparison.Ordinal))
                        throw new InvalidDataException("Resource entry is outside its directory: " + entry.FullName);

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var input = entry.Open();
                    using var output = File.Create(target);
                    input.CopyTo(output);
                    extracted = true;
                }

                // Publish only a complete resource set, so a failed extraction
                // can be retried on the next startup.
                if (extracted) Directory.Move(staging, destination);
                return extracted;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));

            foreach (var file in Directory.GetFiles(source))
            {
                // .meta 只对 Unity 工程自身有意义，MajBase 下用不到
                if (Path.GetExtension(file).Equals(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;

                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
            }
        }

        public static string MmfAudioTimePath => GetPath("majdata_time.dat");

        public const string PlayheadShmName = "majdata_playhead";
        public static string RecordingDirectory => GetPath("Record");

        public static string PrepareRecordingDirectory() => PrepareRecordingDirectory(MajBase);

        internal static string PrepareRecordingDirectory(string baseDirectory)
        {
            var directory = Path.Combine(baseDirectory, "Record");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
