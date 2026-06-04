namespace ZenithVM.Shared
{
    public enum ZenOpcode : byte
    {
        NOP = 0x00,
        
        // Stack Operations
        POP = 0x01,
        DUP = 0x02,
        
        // Constants
        LDC_I4 = 0x03,
        LDSTR = 0x04,
        LDNULL = 0x05,

        // Arguments & Locals
        LDARG = 0x06,
        STARG = 0x07,
        LDLOC = 0x08,
        STLOC = 0x09,

        // Arithmetic
        ADD = 0x0A,
        SUB = 0x0B,
        MUL = 0x0C,
        DIV = 0x0D,
        REM = 0x0E,
        AND = 0x0F,
        OR = 0x10,
        XOR = 0x11,
        NOT = 0x12,
        NEG = 0x21,
        SHL = 0x1D,
        SHR = 0x1E,
        SHR_UN = 0x1F,
        DIV_UN = 0x22,

        // Comparison
        CEQ = 0x13,
        CGT = 0x14,
        CLT = 0x15,

        // Branching
        BR = 0x16,
        BR_TRUE = 0x17,
        BR_FALSE = 0x18,

        // Execution Flow
        RET = 0x19,
        CALL = 0x1A,
        CALLVIRT = 0x1B,
        NEWOBJ = 0x1C,
        LDLEN = 0x20,
        NEWARR = 0x23,
        SWITCH = 0x24,

        // Fields
        LDFLD = 0x25,
        STFLD = 0x26,
        LDSFLD = 0x27,
        STSFLD = 0x28,

        // Conversion
        CONV_I4 = 0x29,
        CONV_U4 = 0x2A,
        CONV_I8 = 0x2B,
        CONV_U8 = 0x2C,
        LDC_I8 = 0x2D,
        LDELEM_U1 = 0x2E,
        LDTOKEN = 0x2F,
        BLT = 0x30,
        BLT_UN = 0x31,
        BLE = 0x32,
        BLE_UN = 0x33,
        BGT = 0x34,
        BGT_UN = 0x35,
        BGE = 0x36,
        BGE_UN = 0x37,
        CONV_U1 = 0x38,
        STELEM_REF = 0x39,
        BEQ = 0x3A,
        BNE_UN = 0x3B,
        BOX = 0x3C,
        CASTCLASS = 0x3D,
        ISINST = 0x3E,
        LDELEM_REF = 0x3F,
        STELEM_I1 = 0x40,
        LDARGA = 0x41,
        LDLOCA = 0x42,
        LDFLDA = 0x43,
        LDELEMA = 0x44,
        LDIND_I4 = 0x45,
        STIND_I4 = 0x46,
        INITOBJ = 0x47,
        CONV_U = 0x48,
        LDELEM = 0x49,
        LDIND_U1 = 0x4A,
        LDIND_U4 = 0x4B,
        LDIND_I = 0x4C,
        LDC_R4 = 0x4D,
        LDC_R8 = 0x4E,
        CGT_UN = 0x4F,
        CLT_UN = 0x50,
        STELEM = 0x51,
        LDOBJ = 0x52,
        STOBJ = 0x53,
        STIND_I1 = 0x54,
        STIND_I = 0x55,
        CONV_R4 = 0x56,
        CONV_R8 = 0x57,
        THROW = 0x58,
        REM_UN = 0x59,
        LDIND_U2 = 0x5A,
        LDIND_I8 = 0x5B,
        STIND_I8 = 0x5C,
        UNBOX_ANY = 0x5D,
        CONV_I = 0x5E,
        CONV_U2 = 0x5F,
        CONV_R_UN = 0x60,
        STIND_I2 = 0x61,
        CONV_I1 = 0x62,
        CONV_I2 = 0x63,
        LDELEM_I4 = 0x64,
        LDELEM_I = 0x65,
        STELEM_I4 = 0x66,
        LDELEM_U4 = 0x67,
        MKREFANY = 0x68,
        REFANYTYPE = 0x69,
        LEAVE = 0x6A,
        ENDFINALLY = 0x6B,
        RETHROW = 0x6C,
        SIZEOF = 0x6D,
        LDFTN = 0x6E,
        LDVIRTFTN = 0x6F,
        
        // Special
        EXIT = 0xFF
    }
}
