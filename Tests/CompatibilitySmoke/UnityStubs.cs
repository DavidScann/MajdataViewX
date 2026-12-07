namespace UnityEngine
{
    // The harness exercises the actual decoder and protocol code without starting Unity.
    public static class Debug
    {
        public static void Log(object value) { }
        public static void LogError(object value) => System.Console.Error.WriteLine(value);
    }
}
