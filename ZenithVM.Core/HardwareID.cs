using System;
using System.Text;
using System.Security.Cryptography;

namespace ZenithVM.Core.System
{
    public class HardwareID
    {
        public static string GetFingerprint()
        {
            // Mocking HWID to avoid System.Management dependency in this environment
            string id = "CPU-VOID-999-ECLIPSE-TITAN";
            using (var sha256 = SHA256.Create())
            {
                byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(id));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string GetProcessorId()
        {
            try {
                // Mo phong viec lay ID CPU
                return "CPU-ZENITH-" + Environment.ProcessorCount;
            } catch { return "CPU-UNKNOWN"; }
        }

        private static string GetMotherboardSerial()
        {
            return "MB-999-VOID"; // Mo phong
        }

        private static string GetBiosId()
        {
            return "BIOS-ULTRA-VM"; // Mo phong
        }
    }
}
