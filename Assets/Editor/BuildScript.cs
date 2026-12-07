using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class BuildScript
{
    public static void Build()
    {
        var targetStr = Environment.GetEnvironmentVariable("BUILD_TARGET") ?? "StandaloneLinux64";
        var target = targetStr switch
        {
            "StandaloneWindows" => BuildTarget.StandaloneWindows,
            "StandaloneWindows64" => BuildTarget.StandaloneWindows64,
            "StandaloneOSX" => BuildTarget.StandaloneOSX,
            _ => BuildTarget.StandaloneLinux64
        };
        var outputPath = Environment.GetEnvironmentVariable("BUILD_OUTPUT_PATH") ?? "build/Linux/MajdataViewX";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

        // Linux follows upstream CoreCLR. Other targets keep their existing backend.
        var namedTarget = NamedBuildTarget.Standalone;
        var useCoreClr = target == BuildTarget.StandaloneLinux64;
        var useIl2Cpp = target == BuildTarget.StandaloneOSX;
        PlayerSettings.SetScriptingBackend(
            namedTarget,
            useCoreClr ? (ScriptingImplementation)Enum.Parse(typeof(ScriptingImplementation), "CoreCLR", true)
                : useIl2Cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);

        if (useIl2Cpp)
        {
            // IL2CPP compiler config: "release" (no LTO, ~30s link) or "master" (full LTO, ~5min link, single-threaded)
            // Default to "release" for fast iteration; set IL2CPP_CONFIG=master for production builds.
            var il2cppConfig = Environment.GetEnvironmentVariable("IL2CPP_CONFIG");
            if (string.IsNullOrEmpty(il2cppConfig) || il2cppConfig == "release")
            {
                PlayerSettings.SetIl2CppCompilerConfiguration(
                    namedTarget,
                    Il2CppCompilerConfiguration.Release);
            }
            else if (il2cppConfig == "master")
            {
                PlayerSettings.SetIl2CppCompilerConfiguration(
                    namedTarget,
                    Il2CppCompilerConfiguration.Master);
            }
        }

        var options = new BuildPlayerOptions
        {
            scenes = new[]
            {
                "Assets/Scenes/Game.unity"
            },
            locationPathName = outputPath,
            target = target,
            targetGroup = BuildTargetGroup.Standalone,
        };
        var report = BuildPipeline.BuildPlayer(options);
        if (report.summary.result != BuildResult.Succeeded)
            throw new Exception($"Build failed: {report.summary.result}");
        Debug.Log($"Build succeeded: {outputPath}");
    }
}
