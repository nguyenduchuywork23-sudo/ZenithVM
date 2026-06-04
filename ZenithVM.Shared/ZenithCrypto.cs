using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ZenithVM.Shared.Crypto
{
    public class ZenithCrypto
    {
        public static byte[] Encrypt(byte[] data, uint seed)
        {
            byte[] result = new byte[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                byte rollingKey = (byte)(seed ^ (i & 0xFF));
                result[i] = (byte)(data[i] ^ rollingKey);
            }
            return result;
        }

        public static byte[] Decrypt(byte[] data, uint seed)
        {
            return Encrypt(data, seed); // XOR is symmetric
        }
    }
}
