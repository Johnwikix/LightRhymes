using ICSharpCode.SharpZipLib.Zip.Compression.Streams;
using System.Text;

namespace Lyricify.Lyrics.Decrypter.Qrc
{
    public class Decrypter
    {
        private readonly static byte[] QQKey = Encoding.ASCII.GetBytes("!@#)(*$%123ZXC!@!@#)(NHL");

        public const int DefaultMaxDecompressedBytes = 16 * 1024 * 1024;

        /// <summary>
        /// 解密 QRC 歌词
        /// </summary>
        /// <param name="encryptedLyrics">加密的歌词</param>
        /// <returns>解密后的 QRC 歌词</returns>
        public static string? DecryptLyrics(string encryptedLyrics) => DecryptLyrics(encryptedLyrics, DefaultMaxDecompressedBytes);

        public static string? DecryptLyrics(string encryptedLyrics, int maxDecompressedBytes)
        {
            var encryptedTextByte = HexStringToByteArray(encryptedLyrics); // parse text to bytes array
            if (encryptedTextByte.Length == 0 || encryptedTextByte.Length % 8 != 0)
                throw new FormatException("QRC encrypted payload length must be a positive multiple of 8 bytes.");
            byte[] data = new byte[encryptedTextByte.Length];
            byte[][][] schedule = new byte[3][][];
            for (int i = 0; i < 3; i++)
            {
                schedule[i] = new byte[16][];
                for (int j = 0; j < 16; j++)
                {
                    schedule[i][j] = new byte[6];
                }
            }
            DESHelper.TripleDESKeySetup(QQKey, schedule, DESHelper.DECRYPT);
            for (int i = 0; i < encryptedTextByte.Length; i += 8)
            {
                var temp = new byte[8];
                DESHelper.TripleDESCrypt(encryptedTextByte[i..], temp, schedule);
                for (int j = 0; j < 8; j++)
                {
                    data[i + j] = temp[j];
                }
            }

            Span<byte> unzip = SharpZipLibDecompress(data, maxDecompressedBytes);

            // 移除字符串头部的 BOM 标识 (如果有)
            var utf8Bom = Encoding.UTF8.GetPreamble();
            if (unzip.Length >= utf8Bom.Length && unzip[..utf8Bom.Length].SequenceEqual(utf8Bom))
            {
                unzip = unzip[utf8Bom.Length..];
            }

            var result = Encoding.UTF8.GetString(unzip);
            return result;
        }

        protected static byte[] SharpZipLibDecompress(byte[] data) => SharpZipLibDecompress(data, DefaultMaxDecompressedBytes);

        protected static byte[] SharpZipLibDecompress(byte[] data, int maxDecompressedBytes)
        {
            using var compressed = new MemoryStream(data);
            using var decompressed = new MemoryStream();
            using var inputStream = new InflaterInputStream(compressed);
            var buffer = new byte[8192];
            int read;
            while ((read = inputStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (decompressed.Length + read > maxDecompressedBytes)
                    throw new InvalidDataException("QRC decompression exceeds the lyric size limit.");
                decompressed.Write(buffer, 0, read);
            }

            return decompressed.ToArray();
        }

        protected static byte[] HexStringToByteArray(string hexString)
        {
            int length = hexString.Length;
            if (length % 2 != 0)
                throw new FormatException("QRC hex string must have an even length.");
            byte[] bytes = new byte[length / 2];
            for (int i = 0; i < length; i += 2)
            {
                bytes[i / 2] = Convert.ToByte(hexString.Substring(i, 2), 16);
            }
            return bytes;
        }
    }
}