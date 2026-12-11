using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// System.Native's out-parameters are C stores (`*sent = 0;`): they overwrite
// the whole slot without reading what it held. Each check here hands a shim a
// slot whose previous value came from a pointer, and asks it to store through
// that slot after failing, on a descriptor nothing has open or on an argument it
// refuses. The value the slot held must make no difference to the store.
//
// The slots are locals, `stackalloc`ed slots, elements of pinned arrays, and
// fields of structs and objects, some reached by a byte offset or from a sibling rather than
// by name, pointer-typed slots, and slots of a different type from the C
// parameter. They are all 64 bits wide: an `int`
// cannot hold a pointer's value here, because PawPrint refuses to truncate a
// pointer to 32 bits.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
class Program
{
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct IOVector
    {
        public byte* Base;
        public nuint Count;
    }

    // `MessageHeader`, as `pal_networking.h` lays it out.
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct MessageHeader
    {
        public byte* SocketAddress;
        public IOVector* IOVectors;
        public byte* ControlBuffer;
        public int SocketAddressLen;
        public int IOVectorCount;
        public int ControlBufferLen;
        public int Flags;
    }

    struct Pair
    {
        public IntPtr X;
        public IntPtr Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    class Holder
    {
        public long X;
        public long Y;
    }

    unsafe struct Slot
    {
        public byte* P;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SendMessage")]
    static extern unsafe int SendMessage(IntPtr socket, MessageHeader* messageHeader, int flags, long* sent);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Socket")]
    static extern unsafe int Socket(int addressFamily, int socketType, int protocolType, IntPtr* createdSocket);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Accept")]
    static extern unsafe int Accept(IntPtr socket, byte* socketAddress, int* socketAddressLen, IntPtr* acceptedSocket);

    // Interop.Error, as `pal_error_common.h` numbers it.
    const int PalEAFNOSUPPORT = 0x10005;
    const int PalEBADF = 0x10008;

    // No descriptor this guest opens is anywhere near this.
    static readonly IntPtr Closed = (IntPtr)9999;

    static unsafe int Main(string[] args)
    {
        byte* payload = stackalloc byte[4];
        for (int i = 0; i < 4; i++) payload[i] = (byte)(40 + i);

        var vector = new IOVector { Base = payload, Count = 4 };
        var header = new MessageHeader { IOVectors = &vector, IOVectorCount = 1 };

        // 1. SendMessage's `int64_t* sent`, over a `long` holding a pointer.
        long sent64 = (long)&header;
        if (SendMessage(Closed, &header, 0, &sent64) != PalEBADF) return 1;
        if (sent64 != 0) return 2;

        // 2. Socket's `intptr_t* createdSocket`, over an `IntPtr` holding a
        // pointer: an address family the shim does not convert stores -1
        // there before the call reaches any kernel.
        IntPtr created = (IntPtr)(&header);
        if (Socket(0x7FFF, 1, 6, &created) != PalEAFNOSUPPORT) return 3;
        if (created != (IntPtr)(-1)) return 4;

        // 3. Accept's `intptr_t* acceptedSocket`, over an `IntPtr` holding a
        // pointer: the shim stores -1 there on any failure of `accept4`.
        byte* address = stackalloc byte[128];
        int addressLen = 128;
        IntPtr accepted = (IntPtr)(&vector);
        if (Accept(Closed, address, &addressLen, &accepted) != PalEBADF) return 5;
        if (accepted != (IntPtr)(-1)) return 6;

        // 4. Socket again, over a `stackalloc`ed slot holding a pointer.
        IntPtr* stackSlot = stackalloc IntPtr[1];
        *stackSlot = (IntPtr)(&vector);
        if (Socket(0x7FFF, 1, 6, stackSlot) != PalEAFNOSUPPORT) return 7;
        if (*stackSlot != (IntPtr)(-1)) return 8;

        // 5. Accept again, over an element of a pinned array holding a
        // pointer, with a neighbour on either side that the store leaves alone.
        var slots = new IntPtr[] { (IntPtr)17, (IntPtr)(&header), (IntPtr)19 };
        fixed (IntPtr* slot = slots)
        {
            if (Accept(Closed, address, &addressLen, slot + 1) != PalEBADF) return 9;
        }

        if (slots[0] != (IntPtr)17 || slots[1] != (IntPtr)(-1) || slots[2] != (IntPtr)19) return 10;

        // 6. Socket again, over a field of a `stackalloc`ed struct, whose
        // other field the store leaves alone.
        Pair* stackPair = stackalloc Pair[1];
        *stackPair = new Pair { X = (IntPtr)23, Y = (IntPtr)(&header) };
        if (Socket(0x7FFF, 1, 6, &stackPair->Y) != PalEAFNOSUPPORT) return 11;
        if (stackPair->X != (IntPtr)23 || stackPair->Y != (IntPtr)(-1)) return 12;

        // 7. Socket again, over a field of a local struct, reached by a byte
        // offset from the struct's address rather than by naming the field.
        var pair = new Pair { X = (IntPtr)(&vector), Y = (IntPtr)(&header) };
        if (Socket(0x7FFF, 1, 6, (IntPtr*)((byte*)&pair + sizeof(IntPtr))) != PalEAFNOSUPPORT) return 13;
        if (pair.X != (IntPtr)(&vector) || pair.Y != (IntPtr)(-1)) return 14;

        // 8. SendMessage's `int64_t* sent` again, over an `IntPtr` holding a
        // pointer: the store is the C's, whatever type the guest gave the slot.
        IntPtr sentSlot = (IntPtr)(&header);
        if (SendMessage(Closed, &header, 0, (long*)&sentSlot) != PalEBADF) return 15;
        if (sentSlot != IntPtr.Zero) return 16;

        // 9. Socket again, over a field reached from its sibling, as
        // `Unsafe.Add` from the first field reaches the second.
        var siblings = new Pair { X = (IntPtr)29, Y = (IntPtr)(&header) };
        if (Socket(0x7FFF, 1, 6, (IntPtr*)Unsafe.AsPointer(ref Unsafe.Add(ref siblings.X, 1))) != PalEAFNOSUPPORT) return 17;
        if (siblings.X != (IntPtr)29 || siblings.Y != (IntPtr)(-1)) return 18;

        // 10. SendMessage and Socket over elements of a pinned array of
        // pointers: the C's zero leaves a null pointer, and its -1 the address
        // whose bits are all ones.
        var pointers = new byte*[] { (byte*)&header, (byte*)&vector };
        fixed (byte** slot = pointers)
        {
            if (SendMessage(Closed, &header, 0, (long*)slot) != PalEBADF) return 19;
            if (Socket(0x7FFF, 1, 6, (IntPtr*)(slot + 1)) != PalEAFNOSUPPORT) return 20;
        }

        if (pointers[0] != null || pointers[1] != (byte*)(-1)) return 21;

        // 11. SendMessage again, over a field of an object reached from its
        // sibling by `Unsafe.Add`, with the object pinned.
        var holder = new Holder { X = 31, Y = (long)&header };
        fixed (long* x = &holder.X)
        {
            var y = (long*)Unsafe.AsPointer(ref Unsafe.Add(ref holder.X, 1));
            if (SendMessage(Closed, &header, 0, y) != PalEBADF) return 22;
        }

        if (holder.X != 31 || holder.Y != 0) return 23;

        // 12. SendMessage again, over the one pointer field of a struct in a
        // pinned array: the field and the struct are the same eight bytes.
        var slotArray = new Slot[] { new Slot { P = (byte*)&vector }, new Slot { P = (byte*)&header } };
        fixed (Slot* slotPointer = slotArray)
        {
            if (SendMessage(Closed, &header, 0, (long*)&slotPointer[1].P) != PalEBADF) return 24;
        }

        if (slotArray[0].P != (byte*)&vector || slotArray[1].P != null) return 25;

        // The payload the failed send was given is untouched.
        for (int i = 0; i < 4; i++)
        {
            if (payload[i] != 40 + i) return 26;
        }

        return 0;
    }
}
