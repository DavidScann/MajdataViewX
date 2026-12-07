namespace MajdataViewX.Utils
{
    internal static class WireFrame
    {
        public static bool IsJson(byte[] data)
        {
            foreach (var value in data)
            {
                if (value is 9 or 10 or 13 or 32) continue;
                return value == (byte)'{';
            }
            return false;
        }
    }
}
