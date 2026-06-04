using System;
using System.Collections.Generic;
using ZenithVM.Shared;

namespace ZenithVM.Protector
{
    public class MutationEngine
    {
        private static readonly Random _rnd = new Random();

        public static void InjectJunk(List<byte> bytecode, Dictionary<ZenOpcode, byte> isaMap)
        {
            // Use NOP if available
            foreach(var kv in isaMap)
            {
                if (kv.Key.ToString() == "NOP")
                {
                    bytecode.Add(kv.Value);
                    break;
                }
            }
        }

        public static void ObfuscateConstant(List<byte> bytecode, int value, Dictionary<ZenOpcode, byte> isaMap)
        {
            // Use PUSH_I4 (0x01) or whatever the first opcode is
            foreach(var kv in isaMap)
            {
                if (kv.Key.ToString().Contains("PUSH"))
                {
                    bytecode.Add(kv.Value);
                    bytecode.AddRange(BitConverter.GetBytes(value));
                    break;
                }
            }
        }
    }
}
