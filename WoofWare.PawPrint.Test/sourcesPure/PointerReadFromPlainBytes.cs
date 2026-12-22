// A pointer read out of memory no pointer was ever stored in. Its value is the bits that are there:
// all zero is the null pointer, and anything else is the pointer a cast from that integer gives.

using System;
using System.Runtime.InteropServices;

unsafe struct Node
{
    public Node* Next;
    public int V;
}

unsafe struct Nested
{
    public long Before;
    public Node Inner;
    public void* After;
}

[StructLayout(LayoutKind.Explicit)]
unsafe struct IntegerOrPointer
{
    [FieldOffset(0)]
    public void* Pointer;

    [FieldOffset(0)]
    public long Integer;
}

unsafe class Program
{
    // The low bits of a plausible address, one with the sign bit set, and all ones.
    private static readonly long[] Patterns = { 0x1234, unchecked((long)0x8000000000001000UL), -1 };

    // `nodes` is two nodes of memory that is all zero.
    private static int ZeroedNodes(Node* nodes)
    {
        if (nodes->Next != null) return 1;
        if (nodes->V != 0) return 2;
        if (nodes[1].Next != null) return 3;
        if ((nint)nodes[1].Next != 0) return 4;

        // The whole struct, rather than its field.
        Node copy = nodes[1];
        if (copy.Next != null) return 5;
        if (copy.V != 0) return 6;

        // The list ends at the node whose `Next` was never written.
        nodes[0].V = 3;
        nodes[0].Next = nodes + 1;
        nodes[1].V = 4;
        int sum = 0;
        int count = 0;
        for (Node* n = nodes; n != null; n = n->Next)
        {
            sum += n->V;
            count++;
        }

        if (sum != 7) return 7;
        if (count != 2) return 8;

        return 0;
    }

    // `nested` is memory that is all zero.
    private static int ZeroedNested(Nested* nested)
    {
        if (nested->Inner.Next != null) return 1;
        if (nested->After != null) return 2;

        Nested copy = *nested;
        if (copy.Inner.Next != null) return 3;
        if (copy.After != null) return 4;
        if (copy.Before != 0) return 5;

        return 0;
    }

    // `slots` is two pointers of memory that is all zero.
    private static int ZeroedSlots(void** slots)
    {
        if (slots[0] != null) return 1;
        if (slots[1] != null) return 2;

        // Two null pointers are equal however each was made.
        void* stored = null;
        if (slots[1] != stored) return 3;

        return 0;
    }

    // `words` is two words of memory.
    private static int PlainIntegers(long* words)
    {
        for (int i = 0; i < Patterns.Length; i++)
        {
            long bits = Patterns[i];
            words[1] = bits;

            void* direct = ((void**)words)[1];
            if ((long)direct != bits) return 1;
            if (direct != (void*)bits) return 2;
            if (direct == null) return 3;

            words[0] = bits;
            Node* viaField = ((Node*)words)->Next;
            if ((long)viaField != bits) return 4;
            if (viaField != (Node*)bits) return 5;
            if ((long)(viaField + 1) != unchecked(bits + sizeof(Node))) return 6;
        }

        return 0;
    }

    private static int Union()
    {
        IntegerOrPointer u = default;
        u.Integer = 0x1234;
        if ((long)u.Pointer != 0x1234) return 1;
        u.Integer = 0;
        if (u.Pointer != null) return 2;

        return 0;
    }

    static int Main(string[] args)
    {
        int result;

        Node* nativeNodes = (Node*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(Node)));
        result = ZeroedNodes(nativeNodes);
        NativeMemory.Free(nativeNodes);
        if (result != 0) return 10 + result;

        Node* stackNodes = stackalloc Node[2];
        result = ZeroedNodes(stackNodes);
        if (result != 0) return 20 + result;

        Nested* nativeNested = (Nested*)NativeMemory.AllocZeroed((nuint)sizeof(Nested));
        result = ZeroedNested(nativeNested);
        NativeMemory.Free(nativeNested);
        if (result != 0) return 30 + result;

        Nested* stackNested = stackalloc Nested[1];
        result = ZeroedNested(stackNested);
        if (result != 0) return 40 + result;

        void** nativeSlots = (void**)NativeMemory.AllocZeroed((nuint)(2 * sizeof(void*)));
        result = ZeroedSlots(nativeSlots);
        NativeMemory.Free(nativeSlots);
        if (result != 0) return 50 + result;

        void** stackSlots = stackalloc void*[2];
        result = ZeroedSlots(stackSlots);
        if (result != 0) return 60 + result;

        long* nativeWords = (long*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(long)));
        result = PlainIntegers(nativeWords);
        NativeMemory.Free(nativeWords);
        if (result != 0) return 70 + result;

        long* stackWords = stackalloc long[2];
        result = PlainIntegers(stackWords);
        if (result != 0) return 80 + result;

        fixed (long* arrayWords = new long[2])
        {
            result = ZeroedSlots((void**)arrayWords);
            if (result != 0) return 90 + result;
            result = PlainIntegers(arrayWords);
            if (result != 0) return 100 + result;
        }

        result = Union();
        if (result != 0) return 110 + result;

        return 0;
    }
}
