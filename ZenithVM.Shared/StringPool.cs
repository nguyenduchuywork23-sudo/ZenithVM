using System;
using System.Collections.Generic;
using System.Text;
using ZenithVM.Shared.Crypto;

namespace ZenithVM.Shared
{
    /// <summary>
    /// He thong quan ly chuoi ky tu duoc ao hoa va ma hoa.
    /// </summary>
    public class StringPool
    {
        private readonly List<byte[]> _encryptedStrings = new List<byte[]>();
        private readonly uint _globalKey;

        public StringPool(uint key)
        {
            _globalKey = key;
        }

        public int AddString(string s)
        {
            byte[] raw = Encoding.UTF8.GetBytes(s);
            byte[] encrypted = ZenithCrypto.Encrypt(raw, _globalKey);
            _encryptedStrings.Add(encrypted);
            return _encryptedStrings.Count - 1;
        }

        public string? GetString(int index)
        {
            if (index < 0 || index >= _encryptedStrings.Count) return null;
            byte[] decrypted = ZenithCrypto.Decrypt(_encryptedStrings[index], _globalKey);
            return Encoding.UTF8.GetString(decrypted);
        }
    }
}
