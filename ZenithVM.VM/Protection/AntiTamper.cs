using System;
using System.IO;
using System.Security.Cryptography;

namespace ZenithVM.VM.Protection
{
    public class AntiTamper
    {
        private static string? _originalHash;

        /// <summary>
        /// Khoi tao kiem tra tinh toan ven.
        /// Thuc hien quet ma hash cua file thuc thi ngay khi khoi chay.
        /// </summary>
        public static void Initialize(string assemblyPath)
        {
            _originalHash = ComputeHash(assemblyPath);
        }

        /// <summary>
        /// Kiem tra xem file co bi sua doi (patched) hay khong.
        /// Neu phat hien sai khac, VM se tu huy.
        /// </summary>
        public static void CheckIntegrity(string currentPath)
        {
            if (string.IsNullOrEmpty(_originalHash))
                throw new InvalidOperationException("AntiTamper is not initialized.");

            string currentHash = ComputeHash(currentPath);
            if (currentHash != _originalHash)
            {
                // Phat hien patching hoac cracking tool
                Environment.FailFast("ZenithVM Integrity Violation: Executable has been tampered.");
            }
        }

        private static string ComputeHash(string path)
        {
            using (var sha256 = SHA256.Create())
            {
                using (var stream = File.OpenRead(path))
                {
                    byte[] hash = sha256.ComputeHash(stream);
                    return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                }
            }
        }
    }
}
