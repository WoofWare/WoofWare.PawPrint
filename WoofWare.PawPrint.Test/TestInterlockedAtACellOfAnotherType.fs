namespace WoofWare.PawPrint.Test

open System.IO
open System.Reflection
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// An `Interlocked` operation whose byref points into storage of another type than its own, as
/// `Interlocked.Exchange(ref *(int*)p, v)` with `p` a `byte*` does. Real .NET reads and writes
/// exactly the bytes the operation's own type names, wherever the byref points. PawPrint performs
/// the operation where the byref names a storage cell of its own type, and at an address in
/// `stackalloc` or native memory that the byref puts no type of its own on. It refuses each of these
/// rather than perform it at the cell's width; `sourcesPure/InterlockedOnACellOfItsOwnType.cs` and
/// `sourcesPure/InterlockedAtRawMemory.cs` are what it does perform.
///
/// Each guest returns 0 if the operation read and wrote exactly its own type's bytes, and runs on
/// real .NET first to show that it does there. Each takes its pointer from a local, as a guest
/// that has been handed a `byte*` does.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestInterlockedAtACellOfAnotherType =

    /// A guest whose `Main` is `body`. Every struct starts with a `long`, so that the field after
    /// it is eight-byte aligned: real .NET on arm64 raises `DataMisalignedException` for a
    /// misaligned atomic access, and these guests are not about that.
    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

unsafe class Program
{
    struct Bytes { public long Align; public byte B0, B1, B2, B3, B4, B5, B6, B7; }
    struct Int16s { public long Align; public short A, B; }
    struct Int32s { public long Align; public int A, B; }
    struct Int64s { public long Align; public long A; }
    struct NativeInts { public long Align; public nint A; }
    struct Doubles { public long Align; public double A; }
    struct SBytes { public long Align; public sbyte A, B; }
    enum Medium { A = 1, B = 0x11223344 }

    static Bytes Counting()
    {
        Bytes s = default;
        s.B0 = 0x81; s.B1 = 0x82; s.B2 = 0x83; s.B3 = 0x84; s.B4 = 0x85; s.B5 = 0x86; s.B6 = 0x87; s.B7 = 0x88;
        return s;
    }

    static int Main()
    {
        unchecked
        {
{{body}}
        }
    }
}
"""

    let private bodies : Map<string, string> =
        [
            // The access is wider than the cell.
            "ExchangeInt32AtBytes",
            """
            Bytes s = Counting();
            byte* p = (byte*)&s.B0;
            if (Interlocked.Exchange(ref *(int*)p, 0x11223344) != (int)0x84838281) return 1;
            if (s.B0 != 0x44 || s.B1 != 0x33 || s.B2 != 0x22 || s.B3 != 0x11 || s.B4 != 0x85) return 2;
            return 0;
"""
            "CompareExchangeInt64AtInt32s",
            """
            Int32s s = default; s.A = (int)0x84838281; s.B = 0x08070605;
            byte* p = (byte*)&s.A;
            if (Interlocked.CompareExchange(ref *(long*)p, 0x1122334455667788L, 0x0807060584838281L) != 0x0807060584838281L) return 1;
            if (s.A != 0x55667788 || s.B != 0x11223344) return 2;
            return 0;
"""
            "AddInt32AtInt16s",
            """
            Int16s s = default; s.A = (short)0x8281; s.B = 0x0403;
            byte* p = (byte*)&s.A;
            if (Interlocked.Add(ref *(int*)p, 1) != 0x04038282) return 1;
            if (s.A != (short)0x8282 || s.B != 0x0403) return 2;
            return 0;
"""
            "AndInt32AtBytes",
            """
            Bytes s = Counting();
            byte* p = (byte*)&s.B0;
            if (Interlocked.And(ref *(int*)p, 0x0F0F0F0F) != (int)0x84838281) return 1;
            if (s.B0 != 0x01 || s.B1 != 0x02 || s.B2 != 0x03 || s.B3 != 0x04 || s.B4 != 0x85) return 2;
            return 0;
"""
            "ExchangeNativeIntAtInt32s",
            """
            Int32s s = default; s.A = (int)0x84838281; s.B = 0x08070605;
            byte* p = (byte*)&s.A;
            if (Interlocked.Exchange(ref *(nint*)p, (nint)0x1122334455667788L) != (nint)0x0807060584838281L) return 1;
            if (s.A != 0x55667788 || s.B != 0x11223344) return 2;
            return 0;
"""
            "ExchangeEnumAtBytes",
            """
            Bytes s = Counting();
            byte* p = (byte*)&s.B0;
            if ((int)Interlocked.Exchange(ref *(Medium*)p, Medium.B) != (int)0x84838281) return 1;
            if (s.B0 != 0x44 || s.B1 != 0x33 || s.B2 != 0x22 || s.B3 != 0x11 || s.B4 != 0x85) return 2;
            return 0;
"""
            "CompareExchangeNativeIntAtInt32s",
            """
            Int32s s = default; s.A = (int)0x84838281; s.B = 0x08070605;
            byte* p = (byte*)&s.A;
            if (Interlocked.CompareExchange(ref *(nint*)p, (nint)0x1122334455667788L, (nint)0x0807060584838281L) != (nint)0x0807060584838281L) return 1;
            if (s.A != 0x55667788 || s.B != 0x11223344) return 2;
            return 0;
"""
            // The access is narrower than the cell.
            "ExchangeByteAtInt32",
            """
            Int32s s = default; s.A = 0x04030281; s.B = 0x08070605;
            byte* p = (byte*)&s.A;
            if (Interlocked.Exchange(ref *(byte*)p, (byte)0x7F) != 0x81) return 1;
            if (s.A != 0x0403027F || s.B != 0x08070605) return 2;
            return 0;
"""
            "CompareExchangeInt32AtInt64",
            """
            Int64s s = default; s.A = 0x0807060584838281L;
            byte* p = (byte*)&s.A;
            if (Interlocked.CompareExchange(ref *(int*)p, 0x11223344, (int)0x84838281) != (int)0x84838281) return 1;
            if (s.A != 0x0807060511223344L) return 2;
            return 0;
"""
            // The access is as wide as the cell, which is of another type.
            "ExchangeByteAtSByte",
            """
            SBytes s = default; s.A = (sbyte)0x81; s.B = 0x02;
            byte* p = (byte*)&s.A;
            if (Interlocked.Exchange(ref *(byte*)p, (byte)0x7F) != 0x81) return 1;
            if (s.A != 0x7F || s.B != 0x02) return 2;
            return 0;
"""
            "OrInt64AtDouble",
            """
            Doubles s = default; s.A = BitConverter.Int64BitsToDouble(0x0102030405060708L);
            byte* p = (byte*)&s.A;
            if (Interlocked.Or(ref *(long*)p, 0x10L) != 0x0102030405060708L) return 1;
            if (BitConverter.DoubleToInt64Bits(s.A) != 0x0102030405060718L) return 2;
            return 0;
"""
            "ExchangeInt64AtNativeInt",
            """
            NativeInts s = default; s.A = (nint)0x0807060584838281L;
            byte* p = (byte*)&s.A;
            if (Interlocked.Exchange(ref *(long*)p, 0x1122334455667788L) != 0x0807060584838281L) return 1;
            if (s.A != (nint)0x1122334455667788L) return 2;
            return 0;
"""
            // `stackalloc` memory has no type of its own, and an operation through a pointer into it
            // is performed. A pointer taken from a field of a struct there still names that field,
            // whatever it is cast to, so the second exchange is at a cell of another type.
            "ExchangeInt32AtAByteFieldInStackalloc",
            """
            byte* p = stackalloc byte[16];
            if (Interlocked.Exchange(ref *(int*)(p + 8), 0x11223344) != 0) return 1;
            Bytes* s = (Bytes*)p;
            if (Interlocked.Exchange(ref *(int*)&s->B0, 0) != 0x11223344) return 2;
            if (*(int*)(p + 8) != 0) return 3;
            return 0;
"""
            "CompareExchangeInt64AtAnInt32FieldInNativeMemory",
            """
            Int32s* s = (Int32s*)NativeMemory.AllocZeroed(16);
            s->A = (int)0x84838281; s->B = 0x08070605;
            if (Interlocked.CompareExchange(ref *(long*)&s->A, 0x1122334455667788L, 0x0807060584838281L) != 0x0807060584838281L) return 1;
            if (s->A != 0x55667788 || s->B != 0x11223344) return 2;
            NativeMemory.Free(s);
            return 0;
"""
            // A local holds the cell of the last store as wide as it, and an assignment to the local
            // keeps that cell's type. So after a `byte` is stored in a `bool` local, the local is a
            // cell of another type than its own.
            "ExchangeBooleanAtALocalAByteWasStoredIn",
            """
            bool b = false;
            Unsafe.Write<byte>(&b, 0);
            b = true;
            if (!Interlocked.Exchange(ref b, false)) return 1;
            if (b) return 2;
            return 0;
"""
            // A store of the operation's own width through the same pointer writes the four bytes
            // and leaves each field a byte, so the operation after it is still at a `byte` cell.
            "ExchangeInt32AtBytesAnInt32WasStoredThrough",
            """
            Bytes s = Counting();
            int* p = (int*)&s.B0;
            Unsafe.Write<int>(p, 0x12345678);
            if (s.B0 != 0x78 || s.B1 != 0x56 || s.B2 != 0x34 || s.B3 != 0x12 || s.B4 != 0x85) return 3;
            if (Interlocked.Exchange(ref *p, 0x11223344) != 0x12345678) return 1;
            if (s.B0 != 0x44 || s.B1 != 0x33 || s.B2 != 0x22 || s.B3 != 0x11 || s.B4 != 0x85) return 2;
            return 0;
"""
            // A null reference is eight zero bytes, so these read one from a zero `long` and leave
            // it zero.
            "ExchangeReferenceAtInt64",
            """
            Int64s s = default;
            byte* p = (byte*)&s.A;
            if (Interlocked.Exchange<object>(ref Unsafe.AsRef<object>(p), null) != null) return 1;
            if (s.A != 0) return 2;
            return 0;
"""
            "CompareExchangeReferenceAtInt64",
            """
            Int64s s = default;
            byte* p = (byte*)&s.A;
            if (Interlocked.CompareExchange<object>(ref Unsafe.AsRef<object>(p), null, null) != null) return 1;
            if (s.A != 0) return 2;
            return 0;
"""
        ]
        |> Map.ofList

    let private runRefused (name : string) (image : byte[]) : GuestFailureException =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        Assert.Throws<GuestFailureException> (fun () ->
            BoundedRun.runWith
                loggerFactory
                BoundedRun.defaultMaxSteps
                name
                (Some name)
                peImage
                (HostConfig.Default (
                    FrameworkUnderTest.assembliesFor
                        (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                        GuestApplication.InMemory
                ))
            |> ExpectRun.ended
            |> ignore<RunOutcome>
        )

    [<TestCase "ExchangeInt32AtBytes">]
    [<TestCase "CompareExchangeInt64AtInt32s">]
    [<TestCase "AddInt32AtInt16s">]
    [<TestCase "AndInt32AtBytes">]
    [<TestCase "ExchangeNativeIntAtInt32s">]
    [<TestCase "ExchangeEnumAtBytes">]
    [<TestCase "CompareExchangeNativeIntAtInt32s">]
    [<TestCase "ExchangeByteAtInt32">]
    [<TestCase "CompareExchangeInt32AtInt64">]
    [<TestCase "ExchangeByteAtSByte">]
    [<TestCase "OrInt64AtDouble">]
    [<TestCase "ExchangeInt64AtNativeInt">]
    [<TestCase "ExchangeInt32AtAByteFieldInStackalloc">]
    [<TestCase "CompareExchangeInt64AtAnInt32FieldInNativeMemory">]
    [<TestCase "ExchangeBooleanAtALocalAByteWasStoredIn">]
    [<TestCase "ExchangeInt32AtBytesAnInt32WasStoredThrough">]
    [<TestCase "ExchangeReferenceAtInt64">]
    [<TestCase "CompareExchangeReferenceAtInt64">]
    let ``an operation at a cell of another type is its own width on real .NET, and is refused``
        (name : string)
        : unit
        =
        let image = Roslyn.compile [ source bodies.[name] ]

        RealRuntime.executeWithRealRuntime [||] image
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

        let exc = runRefused $"%s{name}.cs" image

        exc.Message |> shouldContainText "refusing an atomic access"

    [<Test>]
    let ``every guest is run`` () : unit =
        let run =
            (MethodBase.GetCurrentMethod ()).DeclaringType.GetMethods ()
            |> Seq.collect (fun m -> m.GetCustomAttributes (typeof<TestCaseAttribute>, false))
            |> Seq.map (fun attribute -> (attribute :?> TestCaseAttribute).Arguments.[0] :?> string)
            |> Set.ofSeq

        run |> shouldEqual (bodies |> Map.keys |> Set.ofSeq)
