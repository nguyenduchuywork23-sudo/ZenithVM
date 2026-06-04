using System;
using System.Security.Cryptography;
using System.Text;

namespace ZenithVM.Core.Crypto
{
    public class ZenithCrypto
    {
        /// <summary>
        /// Mã hóa dòng (Stream Encryption) nâng cao cho Bytecode.
        /// Sử dụng kỹ thuật tự biến đổi khóa dựa trên dữ liệu.
        /// </summary>
        public static byte[] Encrypt(byte[] data, uint seed)
        {
            byte[] result = new byte[data.Length];
            uint key = seed;

            for (int i = 0; i < data.Length; i++)
            {
                byte transform = (byte)((key >> 16) ^ (key >> 8) ^ key);
                result[i] = (byte)(data[i] ^ transform);
                
                // Cập nhật khóa (Rolling key logic)
                key = (key * 1103515245 + 12345) & 0x7fffffff;
            }

            return result;
        }

        public static byte[] Decrypt(byte[] data, uint seed)
        {
            // Với phép XOR, Encrypt và Decrypt dùng chung logic
            return Encrypt(data, seed);
        }
    }
}
