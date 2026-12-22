namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// The OpenSSL EVP digest natives (`libSystem.Security.Cryptography.Native.OpenSsl`), reached
/// the way `System.Security.Cryptography` reaches them on Linux, taking SHA-256 as the
/// example: `SHA256.Create().ComputeHash`
/// through `LiteHash` (`EvpMdCtxCreate`, one `EvpDigestUpdate` per stream read,
/// `EvpDigestFinalEx`, `EvpDigestReset`, `EvpMdCtxDestroy`), `SHA256.HashData` through
/// `EvpDigestOneShot`, and `IncrementalHash` through `EvpDigestCurrent` and `EvpMdCtxCopyEx`.
///
/// Linux-flavour only: the macOS build of that assembly goes to CryptoKit instead, so on a
/// macOS host these paths exist only in the pinned linux-x64 pack.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEvpDigestNatives =

    /// The guest's message, regenerated here rather than shared: 10000 bytes, which is
    /// 16 bytes over a whole number of blocks, whether those are 64 bytes or 128, so the padding
    /// runs on a part-filled block. `ComputeHash(Stream)` reads in whole multiples of the block, so
    /// it is the `IncrementalHash` section below — whose first append is 100 bytes — that makes an
    /// `EvpDigestUpdate` start inside a block and so carries pending bytes between calls.
    let private guestData () : byte[] =
        Array.init 10000 (fun i -> byte (((i * 31 + (i >>> 5)) ^^^ 0x5A) &&& 0xFF))

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// The host's digests of `guestData ()`, of its first 100 bytes, and of nothing. Pinned as
    /// literals as well as recomputed below, so that a change to the generator on one side
    /// cannot silently move the expectation with it.
    type Pinned =
        {
            /// The algorithm's name as the BCL spells both its class and its `HashAlgorithmName`.
            Name : string
            Host : byte[] -> byte[]
            Whole : string
            Prefix : string
            Empty : string
        }

        override this.ToString () = this.Name

    let private pinned : Pinned list =
        [
            {
                Name = "MD5"
                Host = MD5.HashData
                Whole = "69e6e1cbef06ebaa56c7636767390a1b"
                Prefix = "af9f4648d2948a273e2f3a33e27ac42a"
                Empty = "d41d8cd98f00b204e9800998ecf8427e"
            }
            {
                Name = "SHA1"
                Host = SHA1.HashData
                Whole = "15f8433c77291cc87b7f19719ff15cb8c90c412e"
                Prefix = "92fcacd99d592388e1f1470ac5615be8b14423ee"
                Empty = "da39a3ee5e6b4b0d3255bfef95601890afd80709"
            }
            {
                Name = "SHA256"
                Host = SHA256.HashData
                Whole = "a6e27cfd5a637ced279a6e2bdf85c44eb7b653085e70e3fad583628345243f0a"
                Prefix = "598d642f4df8b16ceeb30a60da07a5927d544465279ef9a9e86f05669f530653"
                Empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
            }
            {
                Name = "SHA384"
                Host = SHA384.HashData
                Whole =
                    "6775fe64aa26c57328afe2dc907a50e6c47c9e19e66a6ddae23b9b25c4e6c6f264b791ca5448eb3f1f44e38390a3a901"
                Prefix =
                    "6d1ebf60b80dbd708803f398880cf7ead0b4d8870c9b0fbc4cc8068408c300ba57d2e91a4c486563bb27c357688e651e"
                Empty =
                    "38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b"
            }
            {
                Name = "SHA512"
                Host = SHA512.HashData
                Whole =
                    "1485d2eab64d8fe05ae9320f3db91a696e29b249a0baca4e9bdedfbfafc9e6db4aa2d31ce00d16a722ad88667eaa0286ef439784d71f1814aff0136f697bba15"
                Prefix =
                    "b929f242c9a80ed97dc1cbd5cd12fe7ce0610254f7ded32c75703156d7be4e05152206ace3eb1d386664d914701fd5f6c76174b67230e24dde4dcdc1610e358f"
                Empty =
                    "cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e"
            }
        ]

    [<TestCaseSource(nameof pinned)>]
    let ``the pinned expectations are the host's digests of the guest's message`` (pinned : Pinned) : unit =
        let data = guestData ()
        hex (pinned.Host data) |> shouldEqual pinned.Whole
        hex (pinned.Host data.[0..99]) |> shouldEqual pinned.Prefix
        hex (pinned.Host Array.empty<byte>) |> shouldEqual pinned.Empty

    /// The guest for one algorithm: `ALGORITHM` stands for its name.
    let private guestSource =
        """
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    // Raw write(2) rather than Console, so that the only machinery between the digest and
    // the assertion is the one under test.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    static byte[] Data()
    {
        byte[] data = new byte[10000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + (i >> 5)) ^ 0x5A);
        }
        return data;
    }

    static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    static unsafe bool Emit(byte[] digest)
    {
        fixed (byte* p = digest)
        {
            return Write((IntPtr)1, p, digest.Length) == digest.Length;
        }
    }

    public static int Main(string[] args)
    {
        byte[] data = Data();

        // ComputeHash(Stream) reads a bufferful at a time: one EvpDigestUpdate per read, then
        // EvpDigestFinalEx and EvpDigestReset; Dispose reaches EvpMdCtxDestroy.
        byte[] streamed;
        using (ALGORITHM hash = ALGORITHM.Create())
        using (MemoryStream stream = new MemoryStream(data))
        {
            streamed = hash.ComputeHash(stream);
        }

        // EvpDigestOneShot.
        byte[] oneShot = ALGORITHM.HashData(data);

        // EvpDigestFinalEx with no update at all.
        byte[] empty;
        using (ALGORITHM hash = ALGORITHM.Create())
        using (MemoryStream stream = new MemoryStream(Array.Empty<byte>()))
        {
            empty = hash.ComputeHash(stream);
        }

        // EvpDigestCurrent leaves the context running; EvpMdCtxCopyEx forks it; a context
        // reset after EvpDigestFinalEx starts over.
        byte[] prefixCurrent;
        byte[] cloneFinal;
        byte[] whole;
        byte[] afterReset;
        using (IncrementalHash running = IncrementalHash.CreateHash(HashAlgorithmName.ALGORITHM))
        {
            running.AppendData(data, 0, 100);
            prefixCurrent = running.GetCurrentHash();
            using (IncrementalHash clone = running.Clone())
            {
                running.AppendData(data, 100, data.Length - 100);
                cloneFinal = clone.GetHashAndReset();
            }
            whole = running.GetHashAndReset();
            running.AppendData(data, 0, 100);
            afterReset = running.GetHashAndReset();
        }

        if (!Same(oneShot, streamed)) return 1;
        if (!Same(whole, streamed)) return 2;
        if (!Same(cloneFinal, prefixCurrent)) return 3;
        if (!Same(afterReset, prefixCurrent)) return 4;

        if (!Emit(streamed)) return 5;
        if (!Emit(oneShot)) return 6;
        if (!Emit(empty)) return 7;
        if (!Emit(prefixCurrent)) return 8;

        // The first byte of the streamed digest, so that the exit code alone already
        // distinguishes a wrong digest from a right one 255 times out of 256.
        return streamed[0];
    }
}
"""

    [<TestCaseSource(nameof pinned)>]
    let ``a digest through the EVP digest natives agrees with the host on the linux-x64 CoreLib``
        (pinned : Pinned)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"EvpDigestNatives%s{pinned.Name}.cs"
                frameworkDir
                (guestSource.Replace ("ALGORITHM", pinned.Name))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)

        // The guest's failure codes are 1 to 8, so a digest starting with one could not be told
        // from a failure.
        let expectedExitCode = int (Convert.FromHexString pinned.Whole).[0]
        expectedExitCode |> shouldBeGreaterThan 8
        terminalState.LatchedExitCode |> shouldEqual expectedExitCode

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (pinned.Whole + pinned.Whole + pinned.Empty + pinned.Prefix)

    /// Asking for an algorithm that is not modelled must stop the run naming that algorithm,
    /// rather than answer with another's `EVP_MD` or with a null one, which .NET 10's CoreLib
    /// reads as an OpenSSL without the algorithm and .NET 11's does not check for.
    [<Test>]
    let ``an unmodelled algorithm is refused by name on the linux-x64 CoreLib`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let source =
            """
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args)
    {
        byte[] digest = SHA3_256.HashData(new byte[] { 1, 2, 3 });
        return digest[0];
    }
}
"""

        let exn =
            Assert.Catch (fun () ->
                runOnLinuxFramework "EvpDigestUnmodelled.cs" frameworkDir source
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_EvpSha3_256"
        exn.Message |> shouldContainText "SHA3-256"

    /// Runs a guest on the default kernel, on the pinned pack of that kernel's flavour. The guests
    /// that use this declare every import themselves, so they need no particular flavour of
    /// `System.Security.Cryptography`.
    let private runOnDefaultKernel (name : string) (source : string) : IlMachineState =
        let image = Roslyn.compile [ source ]
        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        match ExpectRun.ended (Program.run loggerFactory (Some name) peImage (HostConfig.Default dotnetRuntimes)) with
        | RunOutcome.NormalExit (terminalState, _, _) -> terminalState
        | other -> failwith $"Expected the guest to exit normally, got %O{other}"

    /// What CoreLib's callers cannot see. `LiteHash.Finalize` and `OneShotHashProvider.HashData`
    /// both discard the length the shim writes through `s`/`mdSize` and report the size they
    /// already knew, so only a hand-rolled P/Invoke observes that write, the bytes beyond the
    /// digest being left alone, `GetMaxMdSize`, a zero-length update through a null pointer,
    /// and the nulls and negative size the shim's own C (`pal_evp.c`) screens. Every check has
    /// its own exit code.
    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the shim's C and OpenSSL's contract say`` () : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_GetMaxMdSize")] static extern int GetMaxMdSize();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdSize")] static extern int EvpMdSize(IntPtr md);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCopyEx")] static extern IntPtr EvpMdCtxCopyEx(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxDestroy")] static extern void EvpMdCtxDestroy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestReset")] static extern int EvpDigestReset(IntPtr ctx, IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestUpdate")] static extern int EvpDigestUpdate(IntPtr ctx, byte* d, int cnt);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestFinalEx")] static extern int EvpDigestFinalEx(IntPtr ctx, byte* md, uint* s);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestCurrent")] static extern int EvpDigestCurrent(IntPtr ctx, byte* md, uint* s);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestOneShot")] static extern int EvpDigestOneShot(IntPtr type, byte* source, int sourceSize, byte* md, uint* mdSize);

    // "abc" is FIPS 180-4's own worked example; "abcd" is pinned from the host's
    // SHA256.HashData.
    static readonly byte[] AbcDigest = new byte[]
    {
        0xba, 0x78, 0x16, 0xbf, 0x8f, 0x01, 0xcf, 0xea, 0x41, 0x41, 0x40, 0xde, 0x5d, 0xae, 0x22, 0x23,
        0xb0, 0x03, 0x61, 0xa3, 0x96, 0x17, 0x7a, 0x9c, 0xb4, 0x10, 0xff, 0x61, 0xf2, 0x00, 0x15, 0xad,
    };
    static readonly byte[] AbcdDigest = new byte[]
    {
        0x88, 0xd4, 0x26, 0x6f, 0xd4, 0xe6, 0x33, 0x8d, 0x13, 0xb8, 0x45, 0xfc, 0xf2, 0x89, 0x57, 0x9d,
        0x20, 0x9c, 0x89, 0x78, 0x23, 0xb9, 0x21, 0x7d, 0xa3, 0xe1, 0x61, 0x93, 0x6f, 0x03, 0x15, 0x89,
    };

    static bool IsDigest(byte[] buffer, byte[] expected)
    {
        for (int i = 0; i < 32; i++)
        {
            if (buffer[i] != expected[i]) return false;
        }
        // The shim writes exactly the digest: the rest of a 64-byte buffer is untouched.
        for (int i = 32; i < buffer.Length; i++)
        {
            if (buffer[i] != 0xEE) return false;
        }
        return true;
    }

    static byte[] Scratch()
    {
        byte[] buffer = new byte[64];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = 0xEE;
        return buffer;
    }

    static int Update(IntPtr ctx, string text)
    {
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(text);
        fixed (byte* p = bytes)
        {
            return EvpDigestUpdate(ctx, p, bytes.Length);
        }
    }

    public static int Main(string[] args)
    {
        if (GetMaxMdSize() != 64) return 1;

        IntPtr sha256 = EvpSha256();
        if (sha256 == IntPtr.Zero) return 2;
        if (EvpMdSize(sha256) != 32) return 3;

        IntPtr ctx = EvpMdCtxCreate(sha256);
        if (ctx == IntPtr.Zero) return 4;

        if (Update(ctx, "abc") != 1) return 5;

        // A zero-length update through a null pointer is what an empty span pins to.
        if (EvpDigestUpdate(ctx, null, 0) != 1) return 6;

        // Current: the digest so far, and the context keeps running.
        byte[] current = Scratch();
        uint currentLength = 0xFFFFFFFF;
        fixed (byte* p = current)
        {
            if (EvpDigestCurrent(ctx, p, &currentLength) != 1) return 7;
        }
        if (currentLength != 32) return 8;
        if (!IsDigest(current, AbcDigest)) return 9;

        // A copy forks the computation.
        IntPtr copy = EvpMdCtxCopyEx(ctx);
        if (copy == IntPtr.Zero || copy == ctx) return 10;
        if (Update(ctx, "d") != 1) return 11;

        byte[] copied = Scratch();
        uint copiedLength = 0xFFFFFFFF;
        fixed (byte* p = copied)
        {
            if (EvpDigestFinalEx(copy, p, &copiedLength) != 1) return 12;
        }
        if (copiedLength != 32) return 13;
        if (!IsDigest(copied, AbcDigest)) return 14;

        byte[] final = Scratch();
        uint finalLength = 0xFFFFFFFF;
        fixed (byte* p = final)
        {
            if (EvpDigestFinalEx(ctx, p, &finalLength) != 1) return 15;
        }
        if (finalLength != 32) return 16;
        if (!IsDigest(final, AbcdDigest)) return 17;

        // Reset starts over on the same handle.
        if (EvpDigestReset(ctx, sha256) != 1) return 18;
        if (Update(ctx, "abc") != 1) return 19;
        byte[] again = Scratch();
        uint againLength = 0xFFFFFFFF;
        fixed (byte* p = again)
        {
            if (EvpDigestFinalEx(ctx, p, &againLength) != 1) return 20;
        }
        if (againLength != 32) return 21;
        if (!IsDigest(again, AbcDigest)) return 22;

        // One shot.
        byte[] source = System.Text.Encoding.ASCII.GetBytes("abcd");
        byte[] oneShot = Scratch();
        uint oneShotLength = 0xFFFFFFFF;
        fixed (byte* s = source)
        fixed (byte* p = oneShot)
        {
            if (EvpDigestOneShot(sha256, s, source.Length, p, &oneShotLength) != 1) return 23;
        }
        if (oneShotLength != 32) return 24;
        if (!IsDigest(oneShot, AbcdDigest)) return 25;

        // What the shim screens before OpenSSL sees it: each answers 0 and writes nothing.
        byte[] screened = Scratch();
        uint screenedLength = 0xFFFFFFFF;
        fixed (byte* s = source)
        fixed (byte* p = screened)
        {
            if (EvpDigestOneShot(IntPtr.Zero, s, source.Length, p, &screenedLength) != 0) return 26;
            if (EvpDigestOneShot(sha256, s, -1, p, &screenedLength) != 0) return 27;
            if (EvpDigestOneShot(sha256, s, source.Length, null, &screenedLength) != 0) return 28;
            if (EvpDigestOneShot(sha256, s, source.Length, p, null) != 0) return 29;
            if (EvpDigestCurrent(IntPtr.Zero, p, &screenedLength) != 0) return 30;
            // The type is not looked at when another argument already settles the answer.
            if (EvpDigestOneShot(ctx, s, -1, p, &screenedLength) != 0) return 34;
            if (EvpDigestOneShot(ctx, s, source.Length, null, &screenedLength) != 0) return 35;
            if (EvpDigestOneShot(ctx, s, source.Length, p, null) != 0) return 36;
        }
        if (screenedLength != 0xFFFFFFFF) return 31;
        foreach (byte b in screened)
        {
            if (b != 0xEE) return 32;
        }
        if (EvpMdCtxCopyEx(IntPtr.Zero) != IntPtr.Zero) return 33;

        EvpMdCtxDestroy(copy);
        EvpMdCtxDestroy(ctx);
        EvpMdCtxDestroy(IntPtr.Zero);

        return 0;
    }
}
"""

        let terminalState = runOnDefaultKernel "EvpDigestHandRolled.cs" source
        terminalState.LatchedExitCode |> shouldEqual 0

        EvpDigestRegistry.isLive (EvpMdCtxHandle 1L) terminalState.EvpDigests
        |> shouldEqual false

        EvpDigestRegistry.isLive (EvpMdCtxHandle 2L) terminalState.EvpDigests
        |> shouldEqual false

    /// An `EVP_MD_CTX` is an opaque address, not a number the guest may invent. Handles count
    /// up from 1, so `(IntPtr)1` collides exactly with the first context a run mints — and must
    /// still be refused, because on a real run that integer addresses nothing and freeing
    /// through it would be a wild pointer rather than a free of that context.
    [<Test>]
    let ``a forged EVP_MD_CTX is refused even when its bits match a live context`` () : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxDestroy")] static extern void EvpMdCtxDestroy(IntPtr ctx);

    public static int Main(string[] args)
    {
        // Mints handle 1, so the invented pointer below has exactly its bits.
        EvpMdCtxCreate(EvpSha256());
        EvpMdCtxDestroy((IntPtr)1);
        return 0;
    }
}
"""

        let exn =
            Assert.Catch (fun () -> runOnDefaultKernel "EvpDigestForgedCtx.cs" source |> ignore<IlMachineState>)

        exn.Message |> shouldContainText "CryptoNative_EvpMdCtxDestroy"

    /// The `EVP_MD` is opaque for the same reason: `EVP_sha256()` returns the address of one of
    /// libcrypto's own statics, and no integer a guest computes is that address.
    [<Test>]
    let ``a forged EVP_MD is refused`` () : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);

    public static int Main(string[] args)
    {
        EvpMdCtxCreate((IntPtr)0x4D44534841323536L);
        return 0;
    }
}
"""

        let exn =
            Assert.Catch (fun () -> runOnDefaultKernel "EvpDigestForgedMd.cs" source |> ignore<IlMachineState>)

        exn.Message |> shouldContainText "CryptoNative_EvpMdCtxCreate"
