namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What a `SystemNative_*` transfer does when its bytes would run past the end
/// of the storage its buffer names.
///
/// Not the same question as the address screen in `TestUserBufferFault`, and
/// not one a kernel asks: `access_ok` bounds a range against the *address
/// space*, never against the guest's own allocation, so a real kernel serves an
/// over-long transfer by touching whatever follows the buffer. PawPrint's
/// address space is a graph of typed cells with nothing following anything, so
/// it refuses and names the syscall.
///
/// Every storage kind a buffer can name is exercised twice: once with transfers
/// that exactly fill it, which is what would break if an extent were computed a
/// byte short, and once with one that cannot.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestBufferRangeFit =

    /// A file of 32 bytes, so that a transfer bounded by the file is still
    /// larger than any buffer below.
    let private seed : KernelConfig =
        { KernelConfig.Default with
            FileSystem =
                Map.ofList
                    [
                        DirectoryEntryName.parseOrFail "test seed" "f",
                        SeedEntry.file (
                            System.Text.Encoding.UTF8.GetBytes (System.String ('x', 32))
                            |> ImmutableArray.CreateRange
                        )
                    ]
        }

    /// Raw P/Invokes: the BCL's own wrappers pass real spans, so no managed call
    /// site can hand a syscall a buffer smaller than the count beside it.
    let private guest (body : string) : string =
        $"""
using System;
using System.Runtime.InteropServices;

struct Quad {{ public byte A; public byte B; public byte C; public byte D; }}

unsafe struct IOVector {{ public byte* Base; public UIntPtr Count; }}

class Boxed {{ public byte A; public byte B; public byte C; public byte D; }}

class Program
{{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Open", SetLastError = true)]
    static extern unsafe IntPtr Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_PRead", SetLastError = true)]
    static extern unsafe int PRead(IntPtr fd, byte* buffer, int bufferSize, long offset);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_PReadV", SetLastError = true)]
    static extern unsafe long PReadV(IntPtr fd, IOVector* vectors, int vectorCount, long fileOffset);

    static unsafe long ReadVector(IntPtr fd, byte* buffer, int count)
    {{
        var vector = new IOVector {{ Base = buffer, Count = (UIntPtr)count }};
        return PReadV(fd, &vector, 1, 0);
    }}

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Read", SetLastError = true)]
    static extern unsafe int Read(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_FTruncate", SetLastError = true)]
    static extern int FTruncate(IntPtr fd, long length);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write", SetLastError = true)]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetNonCryptographicallySecureRandomBytes")]
    static extern unsafe void RandomBytes(byte* buffer, int bufferLength);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetCryptographicallySecureRandomBytes", SetLastError = true)]
    static extern unsafe int SecureRandomBytes(byte* buffer, int bufferLength);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Close", SetLastError = true)]
    static extern int Close(IntPtr fd);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Pipe", SetLastError = true)]
    static extern unsafe int Pipe(int* pipeFds, int flags);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_FcntlSetIsNonBlocking", SetLastError = true)]
    static extern int SetIsNonBlocking(IntPtr fd, int isNonBlocking);

    static Quad Static;

    static unsafe IntPtr OpenPath(string name)
    {{
        byte* path = stackalloc byte[16];
        for (int i = 0; i < name.Length; i++) path[i] = (byte)name[i];
        path[name.Length] = 0;
        return Open(path, 0, 0);
    }}

    /// Both directions through a buffer of exactly `capacity` bytes, at every
    /// length up to and including that capacity.
    static unsafe bool Fills(IntPtr f, byte* buffer, int capacity)
    {{
        for (int n = 0; n <= capacity; n++)
        {{
            if (PRead(f, buffer, n, 0) != n) return false;
            if (Write(1, buffer, n) != n) return false;
        }}
        return true;
    }}

    /// Only the outbound direction, for storage a guest cannot write to.
    static unsafe bool Drains(byte* buffer, int capacity)
    {{
        for (int n = 0; n <= capacity; n++)
        {{
            if (Write(1, buffer, n) != n) return false;
        }}
        return true;
    }}

    static unsafe bool ThroughArgument(IntPtr f, Quad argument)
    {{
        return Fills(f, &argument.A, 4);
    }}

    static unsafe void OverrunArgument(IntPtr f, Quad argument)
    {{
        PRead(f, &argument.A, 100, 0);
    }}

    static unsafe int Main(string[] args)
    {{
{body}
    }}
}}
"""

    let private exitCodeOf (outcome : RunOutcome) : int =
        match outcome with
        | RunOutcome.NormalExit (state, _, _)
        | RunOutcome.ProcessExit (state, _, _) -> state.LatchedExitCode
        | other -> failwith $"expected the guest to terminate cleanly, got %O{other}"

    let private run (name : string) (body : string) : RunOutcome =
        let image = Roslyn.compile [ guest body ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf seed.UnixPlatform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        BoundedRun.run
            loggerFactory
            name
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel = seed
                    }
            }
        |> ExpectRun.ended

    /// Transfers that exactly fill their buffer, for every storage kind a buffer
    /// can name. An extent computed a byte short would fail the last iteration
    /// of each loop.
    [<Test>]
    let ``a transfer that exactly fills its buffer is served`` () : unit =
        let body =
            """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;

        byte* block = stackalloc byte[8];
        for (int i = 0; i < 8; i++) block[i] = 0;
        if (!Fills(f, block, 8)) return 10;

        int[] array = new int[2];
        fixed (int* p = array) { if (!Fills(f, (byte*)p, 8)) return 11; }

        byte local = 0;
        if (!Fills(f, &local, 1)) return 12;

        if (!ThroughArgument(f, default)) return 13;

        fixed (byte* p = &Static.A) { if (!Fills(f, p, 4)) return 14; }

        byte* heap = (byte*)NativeMemory.AllocZeroed(8);
        if (!Fills(f, heap, 8)) return 15;
        NativeMemory.Free(heap);

        Boxed boxed = new Boxed();
        fixed (byte* p = &boxed.A) { if (!Fills(f, p, 4)) return 16; }

        // A string's characters plus the null terminator CoreCLR's string
        // layout reserves, which is addressable and so part of the storage.
        fixed (char* p = "hi") { if (!Drains((byte*)p, 6)) return 17; }

        // A UTF-8 literal is static PE data rather than a heap allocation.
        fixed (byte* p = "abcd"u8) { if (!Drains(p, 4)) return 18; }

        return 0;
"""

        run "BufferRangeFits.cs" body |> exitCodeOf |> shouldEqual 0

    /// What is required to fit is what actually moves, not what was asked for.
    /// A read bounded by the end of the file transfers less than the count
    /// beside it, and a kernel copies only what it transfers — so a request
    /// larger than the buffer is served, provided the transfer is not.
    [<Test>]
    let ``only the bytes that move have to fit`` () : unit =
        let body =
            """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;

        byte* block = stackalloc byte[4];
        for (int i = 0; i < 4; i++) block[i] = 0;

        // Four bytes remain in the file, and four is what the buffer holds.
        if (PRead(f, block, 100, 28) != 4) return 10;
        // Nothing remains, so nothing is copied and the buffer is untouched.
        if (PRead(f, block, 100, 32) != 0) return 11;

        return 0;
"""

        run "BufferRangeTransferOnly.cs" body |> exitCodeOf |> shouldEqual 0

    /// Why a guest that reuses minipal's `/dev/urandom` descriptor is parked on
    /// .NET 11, whose minipal opens none while `getrandom` succeeds.
    let private minipalDescriptorIsNet10s : string =
        "PawPrint models .NET 10's minipal, which reads /dev/urandom through a descriptor it opens on first use; .NET 11's tries getrandom first and opens no descriptor while that succeeds, so this guest's descriptor reuse does not apply. Un-park once ProcessRandom models .NET 11's minipal (issue #2471)."

    /// A secure random fill moves nothing once the guest has closed minipal's
    /// descriptor, so a buffer too small for the count is not overrun, and the
    /// call fails with EBADF as the shim's does.
    [<Test>]
    let ``a secure random fill that moves nothing needs no room`` () : unit =
        ParkedOn.check [ EmulatedRuntime.Net11 ] minipalDescriptorIsNet10s

        let body =
            """
        // minipal opens its descriptor at its first secure call, at the lowest
        // free number.
        IntPtr lowest = OpenPath("f");
        if (lowest == new IntPtr(-1)) return 1;
        if (Close(lowest) != 0) return 2;

        byte* block = stackalloc byte[16];
        if (SecureRandomBytes(block, 16) != 0) return 3;
        if (Close(lowest) != 0) return 4;

        byte* small = stackalloc byte[4];
        if (SecureRandomBytes(small, 8) != -1) return 5;
        if (Marshal.GetLastPInvokeError() != 9) return 6;

        // Nor does it matter that the count is more than a host array holds.
        byte* big = (byte*)NativeMemory.Alloc((nuint)int.MaxValue);
        if (SecureRandomBytes(big, int.MaxValue) != -1) return 7;
        if (Marshal.GetLastPInvokeError() != 9) return 8;
        return 0;
"""

        run "SecureRandomClosedDescriptor.cs" body |> exitCodeOf |> shouldEqual 0

    /// What must fit is what a secure random fill moves, and that is all
    /// PawPrint has to hold: a read of four bytes followed by a failure is
    /// served into a buffer of eight, however many bytes were asked for.
    [<Test>]
    let ``a secure random fill cut short need hold only what moved`` () : unit =
        ParkedOn.check [ EmulatedRuntime.Net11 ] minipalDescriptorIsNet10s

        let body =
            """
        IntPtr lowest = OpenPath("f");
        if (lowest == new IntPtr(-1)) return 1;
        if (Close(lowest) != 0) return 2;

        // minipal opens its descriptor at the lowest free number; hand that
        // number to the read end of a nonblocking pipe holding four bytes.
        byte* scratch = stackalloc byte[16];
        if (SecureRandomBytes(scratch, 16) != 0) return 3;
        if (Close(lowest) != 0) return 4;
        int* fds = stackalloc int[2];
        if (Pipe(fds, 0) != 0) return 5;
        if ((IntPtr)fds[0] != lowest) return 6;

        byte* payload = stackalloc byte[4];
        payload[0] = 0x11; payload[1] = 0x22; payload[2] = 0x33; payload[3] = 0x44;
        if (Write((IntPtr)fds[1], payload, 4) != 4) return 7;
        if (SetIsNonBlocking((IntPtr)fds[0], 1) != 0) return 8;

        byte* buffer = stackalloc byte[8];
        for (int i = 0; i < 8; i++) buffer[i] = 0x99;
        if (SecureRandomBytes(buffer, int.MaxValue) != -1) return 9;
        // EAGAIN
        if (Marshal.GetLastPInvokeError() != 11) return 10;
        for (int i = 0; i < 4; i++) if (buffer[i] != payload[i]) return 11;
        for (int i = 4; i < 8; i++) if (buffer[i] != 0x99) return 12;
        return 0;
"""

        run "SecureRandomCutShort.cs" body |> exitCodeOf |> shouldEqual 0

    /// The non-secure fill XORs its mask over the buffer only once the secure
    /// read under it returns, and with `/dev/null` on minipal's descriptor that
    /// read answers 0 for ever. So the endless read is what is refused, though
    /// the buffer has no room for the mask either.
    [<Test>]
    let ``a non-secure fill whose secure read never returns is refused for that, not for its mask`` () : unit =
        ParkedOn.check [ EmulatedRuntime.Net11 ] minipalDescriptorIsNet10s

        let body =
            """
        IntPtr lowest = OpenPath("f");
        if (lowest == new IntPtr(-1)) return 1;
        if (Close(lowest) != 0) return 2;

        // minipal opens its descriptor at the lowest free number; put
        // /dev/null at that number.
        byte* scratch = stackalloc byte[16];
        if (SecureRandomBytes(scratch, 16) != 0) return 3;
        if (Close(lowest) != 0) return 4;
        if (OpenPath("/dev/null") != lowest) return 5;

        byte* small = stackalloc byte[4];
        RandomBytes(small, 8);
        return 0;
"""

        let exn =
            Assert.Catch (fun () -> run "NonSecureRandomEndlessRead.cs" body |> ignore<RunOutcome>)

        exn.Message |> shouldContainText "answered 0"

    /// A read's bytes are built only once the buffer is known to hold them, so a
    /// read of a file as long as a file can be, into a 16-byte buffer, is
    /// refused without the host building the ~2 GiB the read would move.
    [<TestCase("PRead(f, small, int.MaxValue, 0)", "SystemNative_PRead")>]
    [<TestCase("Read(f, small, int.MaxValue)", "SystemNative_Read")>]
    [<TestCase("ReadVector(f, small, int.MaxValue)", "SystemNative_PReadV")>]
    let ``a large read into a small buffer is refused before its bytes are built``
        (call : string, entryPoint : string)
        =
        let body =
            $"""
        byte* path = stackalloc byte[4];
        path[0] = (byte)'b'; path[1] = (byte)'i'; path[2] = (byte)'g'; path[3] = 0;
        // PAL_O_CREAT | PAL_O_RDWR, mode 0600.
        IntPtr f = Open(path, 0x22, 0x180);
        if (f == new IntPtr(-1)) return 1;
        // Lengthening leaves a hole, so the file holds no bytes until a read
        // builds them.
        if (FTruncate(f, Array.MaxLength) != 0) return 2;

        byte* small = stackalloc byte[16];
        %s{call};
        return 0;
"""

        let before = System.GC.GetAllocatedBytesForCurrentThread ()

        let exn =
            Assert.Catch (fun () -> run $"LargeReadIntoSmallBuffer%s{entryPoint}.cs" body |> ignore<RunOutcome>)

        let allocated = System.GC.GetAllocatedBytesForCurrentThread () - before

        exn.Message |> shouldContainText entryPoint
        // One read moves at most Linux's MAX_RW_COUNT, 0x7ffff000.
        exn.Message |> shouldContainText "would write 2147479552 bytes"
        exn.Message |> shouldContainText "spans 16 bytes"
        // Building the read's bytes would allocate about 2 GiB.
        allocated |> shouldBeSmallerThan (1L <<< 30)

    /// A buffer whose coordinate within its storage cannot be derived is let
    /// past rather than refused: only an overrun that has actually been
    /// established is worth reporting. `(byte*)123` names no storage at all, so
    /// it fails where it always did — at the write, not at the range check.
    [<Test>]
    let ``a buffer naming no storage is not reported as an overrun`` () : unit =
        let body =
            """
        byte* wild = (byte*)123;
        RandomBytes(wild, 4);
        return 0;
"""

        let exn =
            Assert.Catch (fun () -> run "BufferRangeUnresolvable.cs" body |> ignore<RunOutcome>)

        if exn.Message.Contains "leaves the storage the buffer names" then
            failwith
                $"the range check reported an overrun for a pointer that names no storage, so it is refusing what it has not established: %s{exn.Message}"

    /// One row per storage kind: the transfer cannot fit, and the refusal names
    /// the syscall, the storage, and both numbers.
    ///
    /// The counts are far larger than any buffer here, so a storage whose exact
    /// size depends on padding is still unambiguously overrun; the two rows
    /// whose extent is fixed by the allocation itself assert that number.
    let private overrunCases : obj array seq =
        seq {
            yield
                [|
                    "BufferRangeOverrunStackMemory.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        byte* block = stackalloc byte[8];
        PRead(f, block, 100, 0);
        return 0;
"""
                    // The read is bounded by the 32-byte file, so the count
                    // reported is the transfer rather than the request.
                    [
                        "SystemNative_PRead"
                        "would write 32 bytes"
                        "stack memory block"
                        "spans 8 bytes"
                    ]
                |]

            yield
                [|
                    "BufferRangeOverrunArray.cs"
                    """
        int[] array = new int[2];
        fixed (int* p = array) { Write(1, (byte*)p, 100); }
        return 0;
"""
                    [
                        "SystemNative_Write"
                        "would read 100 bytes"
                        "storage of array"
                        "spans 8 bytes"
                    ]
                |]

            yield
                [|
                    "BufferRangeOverrunLocal.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        byte local = 0;
        PRead(f, &local, 100, 0);
        return 0;
"""
                    [ "SystemNative_PRead" ; "variable" ; "spans 1 byte" ]
                |]

            yield
                [|
                    "BufferRangeOverrunArgument.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        OverrunArgument(f, default);
        return 0;
"""
                    [ "SystemNative_PRead" ; "argument" ; "spans 4 bytes" ]
                |]

            yield
                [|
                    "BufferRangeOverrunStaticField.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        fixed (byte* p = &Static.A) { PRead(f, p, 100, 0); }
        return 0;
"""
                    [ "SystemNative_PRead" ; "static field" ; "spans 4 bytes" ]
                |]

            yield
                [|
                    "BufferRangeOverrunNativeMemory.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        byte* heap = (byte*)NativeMemory.AllocZeroed(8);
        PRead(f, heap, 100, 0);
        return 0;
"""
                    [ "SystemNative_PRead" ; "native memory block" ; "spans 8 bytes" ]
                |]

            yield
                [|
                    "BufferRangeOverrunHeapObject.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        Boxed boxed = new Boxed();
        fixed (byte* p = &boxed.A) { PRead(f, p, 100, 0); }
        return 0;
"""
                    [ "SystemNative_PRead" ; "storage of heap object" ; "spans 4 bytes" ]
                |]

            yield
                [|
                    "BufferRangeOverrunString.cs"
                    """
        fixed (char* p = "hi") { Write(1, (byte*)p, 100); }
        return 0;
"""
                    [ "SystemNative_Write" ; "character storage of string" ; "spans 6 bytes" ]
                |]

            // The other end of the storage. A buffer displaced before the thing
            // it points into fits by arithmetic — one byte short of eight still
            // leaves room for four — and is out of bounds all the same.
            yield
                [|
                    "BufferRangeOverrunBelow.cs"
                    """
        IntPtr f = OpenPath("f");
        if (f == new IntPtr(-1)) return 1;
        int[] array = new int[2];
        fixed (int* p = array) { PRead(f, (byte*)p - 1, 4, 0); }
        return 0;
"""
                    [ "SystemNative_PRead" ; "starting at byte -1" ; "storage of array" ]
                |]

            // The count is refused before the bytes that would overrun the
            // buffer are built, however large it is: a draw of int.MaxValue
            // bytes is more than one host array can hold.
            yield
                [|
                    "BufferRangeOverrunSecureRandom.cs"
                    """
        byte* block = stackalloc byte[16];
        SecureRandomBytes(block, int.MaxValue);
        return 0;
"""
                    // What must fit is what minipal's first read of
                    // /dev/urandom moves, which Linux caps at MAX_RW_COUNT.
                    [
                        "SystemNative_GetCryptographicallySecureRandomBytes"
                        "would write 2147479552 bytes"
                        "stack memory block"
                        "spans 16 bytes"
                    ]
                |]

            yield
                [|
                    "BufferRangeOverrunNonSecureRandom.cs"
                    """
        byte* block = stackalloc byte[16];
        RandomBytes(block, int.MaxValue);
        return 0;
"""
                    // The secure read under the mask overruns first, at its
                    // first read's MAX_RW_COUNT bytes, before the mask is XORed
                    // over the whole buffer.
                    [
                        "SystemNative_GetNonCryptographicallySecureRandomBytes"
                        "would write 2147479552 bytes"
                        "stack memory block"
                        "spans 16 bytes"
                    ]
                |]
        }

    [<TestCaseSource(nameof overrunCases)>]
    let ``a transfer that cannot fit its buffer is refused`` (name : string) (body : string) (expected : string list) =
        let exn = Assert.Catch (fun () -> run name body |> ignore<RunOutcome>)

        for fragment in expected do
            exn.Message |> shouldContainText fragment

    /// A random fill through a buffer whose size is not known cannot be bounded
    /// by it, so a count longer than one host array can hold is refused by name
    /// before any byte is built, rather than dying of the host's
    /// `OutOfMemoryException`. A freed block is such a buffer: its storage is
    /// gone, so the range check lets it past to fail at the access.
    [<TestCase("SecureRandomBytes", "SystemNative_GetCryptographicallySecureRandomBytes")>]
    [<TestCase("RandomBytes", "SystemNative_GetNonCryptographicallySecureRandomBytes")>]
    let ``a random fill longer than a host array is refused by name`` (callee : string, entryPoint : string) =
        let body =
            $"""
        byte* freed = (byte*)NativeMemory.Alloc(16);
        NativeMemory.Free(freed);
        %s{callee}(freed, int.MaxValue);
        return 0;
"""

        let exn =
            Assert.Catch (fun () -> run $"RandomOverHostArray%s{callee}.cs" body |> ignore<RunOutcome>)

        exn.Message |> shouldContainText entryPoint
        exn.Message |> shouldContainText (string System.Array.MaxLength)
