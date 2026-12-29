using System;
using System.IO;
using System.Text;
using Serilog;

namespace OpenUtau.Core.Util {
    public static class Base64
    {
        public static string Base64EncodeInt12(int[] data)
        {
            var base64 = new StringBuilder();
            for (int i = 0; i < data.Length;)
            {
                int value = data[i++] & 0xfff;
                base64.Append(intToBase64[value >> 6]).Append(intToBase64[value & 63]);
                int start = i;
                while (i < data.Length && (data[i] & 0xfff) == value) i++;
                if (i > start) base64.Append('#').Append(i - start).Append('#');
            }
            return base64.ToString();
        }

        private const string intToBase64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

        public static void Base64ToFile(string base64str,string filePath) {
            try {
                byte[] bytes = Convert.FromBase64String(base64str);

                // Write to file
                File.WriteAllBytes(filePath, bytes);

            } catch (Exception ex) {
                Log.Error($"{ex}");
            }
        }
    }
}
