namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Which SHAKE a test case is of.
type ShakeName =
    | Shake128 = 0
    | Shake256 = 1

/// SHAKE128 and SHAKE256 against answers recorded from real .NET 10.0.15 on Linux, on which every OpenSSL
/// in `OpenSslVersion` agrees wherever it has the entry point. Some hosts have no SHAKE to compare with
/// directly.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestShake =

    let private strength (name : ShakeName) : ShakeStrength =
        match name with
        | ShakeName.Shake128 -> ShakeStrength.Bits128
        | ShakeName.Shake256 -> ShakeStrength.Bits256
        | other -> failwith $"unknown SHAKE %O{other}"

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private data (length : int) : byte[] =
        Array.init length (fun i -> byte (((i * 31 + (i >>> 5)) ^^^ 0x5A) &&& 0xFF))

    let private feed (piece : int) (message : byte[]) (state : ShakeState) : ShakeState =
        (state, Array.chunkBySize piece message)
        ||> Array.fold (fun state chunk -> Shake.update (ImmutableArray.CreateRange chunk) state)

    let private readAll (length : int) (state : ShakeState) : byte[] =
        fst (Shake.read length (Shake.output state)) |> Seq.toArray

    /// Every length of message from nothing to several blocks, and of output from nothing to several:
    /// each output of `n` bytes is of a message of `n`, the output before it and one byte more, and what
    /// was recorded is the SHA-256 of the last. The message is fed in pieces of up to 200 bytes.
    [<TestCase(ShakeName.Shake128, "3b0057ef1331fd38fc538c43e9c176bd300a3aea407370442dc3d93beffbd2f1")>]
    [<TestCase(ShakeName.Shake256, "b2e4a2aa8620269d5b2a78c30bcda1f5512ee207d10cfb4396f73e871f4105b6")>]
    let ``every length of message and output has the recorded bytes`` (name : ShakeName, last : string) : unit =
        let message (previous : byte[]) (length : int) : byte[] =
            if length = 0 then [||] else Array.append previous (data 1)

        ([||], [ 0..600 ])
        ||> List.fold (fun previous length ->
            let message = message previous length
            message.Length |> shouldEqual length

            Shake.empty (strength name)
            |> feed (1 + 37 * length % 200) message
            |> readAll length
        )
        |> SHA256.HashData
        |> hex
        |> shouldEqual last

    /// The first 32 bytes of output for the empty message, as NIST publishes them.
    [<TestCase(ShakeName.Shake128, "7f9c2ba4e88f827d616045507605853ed73b8093f6efbc88eb1a6eacfa66ef26")>]
    [<TestCase(ShakeName.Shake256, "46b9dd2b0ba88d13233b3feb743eeb243fcd52ea62b81b82b50c27646ed5762f")>]
    let ``the empty message has the published output`` (name : ShakeName, expected : string) : unit =
        Shake.empty (strength name) |> readAll 32 |> hex |> shouldEqual expected

    [<Test>]
    let ``neither how a message is fed nor how its output is read changes the output`` () : unit =
        let property
            (isWide : bool)
            (message : byte[])
            (PositiveInt piece : PositiveInt)
            (reads : NonNegativeInt list)
            : unit
            =
            let strength =
                if isWide then
                    ShakeStrength.Bits256
                else
                    ShakeStrength.Bits128

            let reads = reads |> List.map (fun (NonNegativeInt n) -> n)
            let whole = Shake.empty strength |> feed (max 1 message.Length) message

            let pieces, _ =
                (([], Shake.output (feed piece message (Shake.empty strength))), reads)
                ||> List.fold (fun (pieces, output) length ->
                    let bytes, output = Shake.read length output
                    bytes.Length |> shouldEqual length
                    Seq.toArray bytes :: pieces, output
                )

            pieces
            |> List.rev
            |> Array.concat
            |> shouldEqual (readAll (List.sum reads) whole)

        // A read that stops exactly at the end of a block, with more after it, from everywhere in the block.
        for isWide in [ false ; true ] do
            let strength =
                if isWide then
                    ShakeStrength.Bits256
                else
                    ShakeStrength.Bits128

            let blockSize = Shake.blockSize strength

            for first in 0..blockSize do
                [ first ; blockSize - first ; 1 ; blockSize ]
                |> List.map NonNegativeInt
                |> property isWide (data 10) (PositiveInt 3)

        let reads : Gen<NonNegativeInt list> =
            Gen.elements [ 0 ; 1 ; 7 ; 8 ; 100 ; 135 ; 136 ; 137 ; 167 ; 168 ; 169 ; 400 ]
            |> Gen.map NonNegativeInt
            |> Gen.listOf

        let inputs =
            Gen.zip
                (Gen.zip (ArbMap.defaults.ArbFor<bool> ()).Generator (ArbMap.defaults.ArbFor<byte[]> ()).Generator)
                (Gen.zip (ArbMap.defaults.ArbFor<PositiveInt> ()).Generator reads)

        Prop.forAll
            (Arb.fromGen inputs)
            (fun ((isWide, message), (piece, reads)) -> property isWide message piece reads)
        |> Check.QuickThrowOnFailure

    let private withOpenSsl (version : OpenSslVersion) (name : string) (source : string) : IlMachineState =
        LinuxCoreLibFlavour.runOnLinuxFrameworkWith
            (fun kernel ->
                { kernel with
                    OpenSslVersion = version
                }
            )
            name
            (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
            source

    /// Everything `System.Security.Cryptography` reaches: a byte written before the last output says
    /// whether `Read` worked or threw `PlatformNotSupportedException`.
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

    static byte[] Data(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + (i >> 5)) ^ 0x5A);
        }
        return data;
    }

    static bool StartsWith(byte[] whole, byte[] prefix)
    {
        if (whole.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (whole[i] != prefix[i]) return false;
        }
        return true;
    }

    static unsafe void Emit(byte[] bytes)
    {
        fixed (byte* p = bytes)
        {
            if (Write((IntPtr)1, p, bytes.Length) != bytes.Length) throw new Exception("short write");
        }
    }

    public static int Main(string[] args)
    {
        if (!ALGORITHM.IsSupported) return 1;
        byte[] data = Data(1000);

        // EvpDigestXOFOneShot, for more than two blocks of output.
        byte[] whole = ALGORITHM.HashData(data, 400);
        Emit(whole);
        Emit(ALGORITHM.HashData(Array.Empty<byte>(), 40));

        // An output's length does not change its bytes, whether or not it ends with a block (of 168
        // bytes or 136).
        foreach (int length in new int[] { 0, 1, 135, 136, 137, 167, 168, 169 })
        {
            byte[] shorter = ALGORITHM.HashData(data, length);
            if (shorter.Length != length || !StartsWith(whole, shorter)) return 2;
        }

        // EvpMdCtxCreate, an EvpDigestUpdate for each read, then EvpDigestFinalXOF.
        using (MemoryStream stream = new MemoryStream(data))
        {
            if (!StartsWith(whole, ALGORITHM.HashData(stream, 200))) return 3;
        }

        using (ALGORITHM running = new ALGORITHM())
        {
            running.AppendData(data.AsSpan(0, 100));

            // EvpDigestCurrentXOF leaves the context running, and EvpMdCtxCopyEx forks it.
            byte[] prefix = running.GetCurrentHash(300);
            if (running.GetCurrentHash(0).Length != 0) return 4;
            Emit(prefix);
            using (ALGORITHM clone = running.Clone())
            {
                running.AppendData(data.AsSpan(100));
                if (!StartsWith(prefix, clone.GetHashAndReset(300))) return 5;
            }
            if (!StartsWith(whole, running.GetHashAndReset(400))) return 6;

            // A finalisation for no bytes at all still ends the message.
            running.AppendData(data.AsSpan(0, 50));
            if (running.GetHashAndReset(0).Length != 0) return 7;
            running.AppendData(data.AsSpan(0, 100));
            if (!StartsWith(prefix, running.GetHashAndReset(300))) return 8;
        }

        using (ALGORITHM read = new ALGORITHM())
        {
            read.AppendData(data);
            byte[] first;
            try
            {
                first = read.Read(10);
            }
            catch (PlatformNotSupportedException)
            {
                // The context is as it was.
                Emit(new byte[] { 0 });
                return StartsWith(whole, read.GetHashAndReset(400)) ? 0 : 9;
            }

            Emit(new byte[] { 1 });
            if (!StartsWith(whole, first)) return 10;

            // Reading carries on from where the last read stopped.
            byte[] all = new byte[400];
            first.CopyTo(all, 0);
            int done = first.Length;
            foreach (int length in new int[] { 0, 126, 0, 32, 1, 200, 31 })
            {
                byte[] next = read.Read(length);
                if (next.Length != length) return 11;
                next.CopyTo(all, done);
                done += length;
            }
            if (done != 400 || !StartsWith(whole, all)) return 12;

            read.Reset();
            read.AppendData(data);
            if (read.Read(0).Length != 0) return 13;
            if (!StartsWith(whole, read.Read(400))) return 14;
        }

        return 0;
    }
}
"""

    /// The SHA-256 of what the guest writes on each version. `Read` needs OpenSSL's `EVP_DigestSqueeze`.
    let private recorded : TestCaseData list =
        let throws =
            [
                ShakeName.Shake128, "5afb8be91479d06b87c9318567a3bda134dc7f1350ec840e574a88b110bb5b60"
                ShakeName.Shake256, "58a0a9a5b4c529a8fae3d31407ba37d6b3f035e37364bd8f5e03573b9dd2cfe3"
            ]

        let reads =
            [
                ShakeName.Shake128, "315705880cf4efc46a485667d8190fd9259a074114423f31654697e700d8905e"
                ShakeName.Shake256, "cee10737a60ffc5961daba64176bcfd6dd4147ce73035c2768ac596b53c1fa62"
            ]

        [
            OpenSslVersion.V1_1_1w, throws
            OpenSslVersion.V3_0_2, throws
            OpenSslVersion.V3_0_22, throws
            OpenSslVersion.V3_5_10, reads
            OpenSslVersion.V3_6_5, reads
        ]
        |> List.collect (fun (version, expected) ->
            expected
            |> List.map (fun (name, output) -> TestCaseData (version, name, output))
        )

    [<TestCaseSource(nameof recorded)>]
    let ``SHAKE through the OpenSSL natives gives the recorded output``
        (version : OpenSslVersion, name : ShakeName, output : string)
        : unit
        =
        let terminalState =
            guestSource.Replace ("ALGORITHM", string<ShakeName> name)
            |> withOpenSsl version $"%O{name}%O{version}.cs"

        terminalState.LatchedExitCode |> shouldEqual 0

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> SHA256.HashData
        |> hex
        |> shouldEqual output

    /// What CoreLib's callers cannot see: what the shim's C (`pal_evp.c`) screens, that exactly the bytes
    /// asked for are written, and a copy of a context part of the way through its output. Real .NET exits
    /// with 0 on both versions.
    let private handRolledSource =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSHAKE")] static extern IntPtr EvpShake();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCopyEx")] static extern IntPtr EvpMdCtxCopyEx(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxDestroy")] static extern void EvpMdCtxDestroy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestUpdate")] static extern int EvpDigestUpdate(IntPtr ctx, byte* d, int cnt);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestFinalXOF")] static extern int EvpDigestFinalXOF(IntPtr ctx, byte* md, uint len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestCurrentXOF")] static extern int EvpDigestCurrentXOF(IntPtr ctx, byte* md, uint len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestXOFOneShot")] static extern int EvpDigestXOFOneShot(IntPtr type, byte* source, int sourceSize, byte* md, uint len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestSqueeze")] static extern int EvpDigestSqueeze(IntPtr ctx, byte* md, uint len, int* haveFeature);

    static bool All(byte* p, int from, int to, byte value)
    {
        for (int i = from; i < to; i++)
        {
            if (p[i] != value) return false;
        }
        return true;
    }

    static bool Same(byte* p, byte* q, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (p[i] != q[i]) return false;
        }
        return true;
    }

    public static int Main(string[] args)
    {
        // The shim binds libcrypto's functions here, and crashes if used before it.
        if (EnsureOpenSslInitialized() != 0) return 35;
        IntPtr shake = EvpShake();
        if (shake == IntPtr.Zero) return 1;

        byte* source = stackalloc byte[3];
        source[0] = 1;
        source[1] = 2;
        source[2] = 3;
        byte* expected = stackalloc byte[64];
        byte* md = stackalloc byte[64];
        for (int i = 0; i < 64; i++) { expected[i] = 0xEE; md[i] = 0xEE; }

        // What the shim screens in a one-shot answers 0 and writes nothing.
        if (EvpDigestXOFOneShot(IntPtr.Zero, source, 3, md, 32) != 0) return 2;
        if (EvpDigestXOFOneShot(shake, source, -1, md, 32) != 0) return 3;
        if (EvpDigestXOFOneShot(shake, source, 3, null, 32) != 0) return 4;
        if (EvpDigestXOFOneShot(shake, source, 3, null, 0) != 1) return 5;
        if (EvpDigestXOFOneShot(shake, source, 3, md, 0) != 1) return 6;
        if (!All(md, 0, 64, 0xEE)) return 7;

        // Exactly the bytes asked for are written.
        if (EvpDigestXOFOneShot(shake, source, 3, expected, 40) != 1) return 8;
        if (All(expected, 0, 40, 0xEE) || !All(expected, 40, 64, 0xEE)) return 9;

        IntPtr ctx = EvpMdCtxCreate(shake);
        if (EvpDigestUpdate(ctx, source, 3) != 1) return 10;

        // A null buffer for a positive length is -1 here, and the context is left running.
        if (EvpDigestCurrentXOF(IntPtr.Zero, md, 32) != 0) return 11;
        if (EvpDigestCurrentXOF(IntPtr.Zero, null, 32) != 0) return 12;
        if (EvpDigestCurrentXOF(ctx, null, 32) != -1) return 13;
        if (EvpDigestFinalXOF(ctx, null, 32) != -1) return 14;
        if (EvpDigestFinalXOF(IntPtr.Zero, null, 32) != -1) return 15;
        if (EvpDigestCurrentXOF(ctx, null, 0) != 1) return 16;
        if (!All(md, 0, 64, 0xEE)) return 17;
        if (EvpDigestCurrentXOF(ctx, md, 32) != 1) return 18;
        if (!Same(md, expected, 32) || !All(md, 32, 64, 0xEE)) return 19;

        // What the shim screens in a squeeze leaves the flag alone too.
        int haveFeature = 7;
        if (EvpDigestSqueeze(IntPtr.Zero, md, 16, &haveFeature) != 0) return 20;
        if (EvpDigestSqueeze(ctx, null, 16, &haveFeature) != 0) return 21;
        if (haveFeature != 7) return 22;
        if (EvpDigestSqueeze(ctx, md, 16, null) != 0) return 23;

        IntPtr copy = EvpMdCtxCopyEx(ctx);
        for (int i = 0; i < 64; i++) md[i] = 0xEE;
        int squeezed = EvpDigestSqueeze(copy, null, 0, &haveFeature);
        if (haveFeature == 0)
        {
            if (squeezed != 0) return 24;
            if (EvpDigestSqueeze(copy, md, 16, &haveFeature) != 0 || haveFeature != 0) return 25;
            if (!All(md, 0, 64, 0xEE)) return 26;
        }
        else
        {
            if (haveFeature != 1 || squeezed != 1) return 27;
            if (EvpDigestSqueeze(copy, md, 16, &haveFeature) != 1) return 28;

            // A copy taken part of the way through reads on independently.
            IntPtr half = EvpMdCtxCopyEx(copy);
            if (EvpDigestSqueeze(copy, md + 16, 24, &haveFeature) != 1) return 29;
            if (!Same(md, expected, 40) || !All(md, 40, 64, 0xEE)) return 30;
            if (EvpDigestSqueeze(half, md, 24, &haveFeature) != 1) return 31;
            if (!Same(md, expected + 16, 24)) return 32;
            EvpMdCtxDestroy(half);
        }
        EvpMdCtxDestroy(copy);

        for (int i = 0; i < 64; i++) md[i] = 0xEE;
        if (EvpDigestFinalXOF(ctx, md, 40) != 1) return 33;
        if (!Same(md, expected, 40) || !All(md, 40, 64, 0xEE)) return 34;
        EvpMdCtxDestroy(ctx);
        return 0;
    }
}
"""

    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the shim's C does``
        ([<Values(ShakeName.Shake128, ShakeName.Shake256)>] name : ShakeName, [<Values>] canSqueeze : bool)
        : unit
        =
        let version =
            if canSqueeze then
                OpenSslVersion.V3_5_10
            else
                OpenSslVersion.V1_1_1w

        let terminalState =
            handRolledSource.Replace ("SHAKE", string<ShakeName> name)
            |> withOpenSsl version $"%O{name}HandRolled.cs"

        terminalState.LatchedExitCode |> shouldEqual 0

    /// Calls CoreLib does not make, and that OpenSSL does not define or whose answer differs between versions.
    let private refused : TestCaseData list =
        [
            "the size of a digest with no size", "EvpMdSize(shake);", [ "CryptoNative_EvpMdSize" ; "SHAKE128" ]
            "a digest of no stated length",
            "uint size; EvpDigestFinalEx(ctx, md, &size);",
            [ "CryptoNative_EvpDigestFinalEx" ; "SHAKE128" ]
            "a one-shot digest of no stated length",
            "uint size; EvpDigestOneShot(shake, md, 3, md, &size);",
            [ "CryptoNative_EvpDigestOneShot" ; "SHAKE128" ]
            "an HMAC", "HmacCreate(md, 3, shake);", [ "CryptoNative_HmacCreate" ; "SHAKE128" ]
            "a length for a digest that has its own",
            "EvpDigestFinalXOF(EvpMdCtxCreate(EvpSha256()), md, 32);",
            [ "CryptoNative_EvpDigestFinalXOF" ; "SHA-256" ]
            "a one-shot length for a digest that has its own",
            "EvpDigestXOFOneShot(EvpSha256(), md, 3, md, 32);",
            [ "CryptoNative_EvpDigestXOFOneShot" ; "SHA-256" ]
            "more output than a span can hold",
            "EvpDigestFinalXOF(ctx, md, 0x80000000);",
            [ "CryptoNative_EvpDigestFinalXOF" ; "2147483648" ]
            "output after the end",
            "EvpDigestFinalXOF(ctx, md, 32); EvpDigestFinalXOF(ctx, md, 32);",
            [ "CryptoNative_EvpDigestFinalXOF" ; "already been finalised" ]
            "input after reading",
            "EvpDigestSqueeze(ctx, md, 32, &have); EvpDigestUpdate(ctx, md, 3);",
            [ "CryptoNative_EvpDigestUpdate" ; "EVP_DigestSqueeze" ]
            "an end after reading",
            "EvpDigestSqueeze(ctx, md, 32, &have); EvpDigestFinalXOF(ctx, md, 32);",
            [ "CryptoNative_EvpDigestFinalXOF" ; "EVP_DigestSqueeze" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``a call with no one answer is refused by name`` (call : string, expected : string list) : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpShake128")] static extern IntPtr EvpShake128();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdSize")] static extern int EvpMdSize(IntPtr md);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestUpdate")] static extern int EvpDigestUpdate(IntPtr ctx, byte* d, int cnt);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestFinalEx")] static extern int EvpDigestFinalEx(IntPtr ctx, byte* md, uint* s);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestOneShot")] static extern int EvpDigestOneShot(IntPtr type, byte* source, int sourceSize, byte* md, uint* mdSize);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestFinalXOF")] static extern int EvpDigestFinalXOF(IntPtr ctx, byte* md, uint len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestXOFOneShot")] static extern int EvpDigestXOFOneShot(IntPtr type, byte* source, int sourceSize, byte* md, uint len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDigestSqueeze")] static extern int EvpDigestSqueeze(IntPtr ctx, byte* md, uint len, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacCreate")] static extern IntPtr HmacCreate(byte* key, int keyLen, IntPtr md);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr shake = EvpShake128();
        IntPtr ctx = EvpMdCtxCreate(shake);
        byte* md = stackalloc byte[64];
        int have = 0;
        CALL
        return have;
    }
}
"""

        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                source.Replace ("CALL", call)
                |> withOpenSsl OpenSslVersion.V3_5_10 "ShakeRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
