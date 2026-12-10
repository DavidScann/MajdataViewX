namespace UnityEngine
{
    // The harness exercises the actual decoder and protocol code without starting Unity.
    public static class Debug
    {
        public static void Log(object value) { }
        public static void LogError(object value) => System.Console.Error.WriteLine(value);
        public static void LogWarning(object value) => System.Console.Error.WriteLine(value);
    }

    public static class Application
    {
        public static string dataPath { get; set; } = System.AppContext.BaseDirectory;
        public static string streamingAssetsPath { get; set; } = System.AppContext.BaseDirectory;
        public static string persistentDataPath { get; set; } = System.AppContext.BaseDirectory;
    }

    public enum RuntimeInitializeLoadType { BeforeSceneLoad }

    [System.AttributeUsage(System.AttributeTargets.Method)]
    public sealed class RuntimeInitializeOnLoadMethodAttribute : System.Attribute
    {
        public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType loadType) { }
    }
}
