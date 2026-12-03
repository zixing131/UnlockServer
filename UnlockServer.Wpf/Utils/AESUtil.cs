using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace UnlockServer
{
    public class AESUtil
    {
        private static readonly byte[] BaseKey = new byte[32] { 1, 2, 5, 4, 1, 2, 5, 9, 7, 1, 5, 1, 4, 1, 2, 1, 4, 5, 1, 4, 7, 8, 5, 2, 1, 4, 5, 7, 8, 5, 1, 2 };

        internal static byte[] GetOrCreateKey(string iniPath)
        {
            var existing = ReadKey(iniPath);
            if (existing != null) return existing;

            var key = new byte[32];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(key);
            var stored = AESEncrypt(Convert.ToBase64String(key), BaseKey);
            if (!OperateIniFile.WriteIniData("setting", "base", stored, iniPath))
                throw new IOException("无法保存配置密钥。");
            return key;
        }

        private static byte[] ReadKey(string iniPath)
        {
            if (!File.Exists(iniPath)) return null;
            var stored = OperateIniFile.ReadIniData("setting", "base", "", iniPath);
            return string.IsNullOrEmpty(stored) ? null : Convert.FromBase64String(AESDecrypt(stored, BaseKey));
        }

        public static string AESEncrypt(string encryptStr, byte[] key = null)
        {
            var input = Encoding.UTF8.GetBytes(encryptStr);
            using (var aes = new RijndaelManaged
            {
                Key = key ?? GetOrCreateKey(OperateIniFile.IniFileName), Mode = CipherMode.ECB, Padding = PaddingMode.PKCS7
            })
            using (var encryptor = aes.CreateEncryptor())
                return Convert.ToBase64String(encryptor.TransformFinalBlock(input, 0, input.Length));
        }

        public static string AESDecrypt(string encryptStr, byte[] key = null)
        {
            var input = Convert.FromBase64String(encryptStr);
            key = key ?? ReadKey(OperateIniFile.IniFileName);
            if (key == null) throw new CryptographicException("配置缺少解密密钥。");

            using (var aes = new RijndaelManaged { Key = key, Mode = CipherMode.ECB, Padding = PaddingMode.PKCS7 })
            using (var decryptor = aes.CreateDecryptor())
                return Encoding.UTF8.GetString(decryptor.TransformFinalBlock(input, 0, input.Length));
        }
    }
}
