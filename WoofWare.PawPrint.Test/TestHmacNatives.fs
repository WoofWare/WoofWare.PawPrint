namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// The OpenSSL HMAC natives, reached the way `System.Security.Cryptography` reaches them on Linux:
/// `HMACSHA256.HashData` and its siblings through `CryptoNative_HmacOneShot`, and `ComputeHash` and
/// `IncrementalHash` through a context.
///
/// Linux-flavour only, for the reason `TestEvpDigestNatives` gives.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHmacNatives =

    type Algorithm =
        {
            /// The digest's name as the BCL spells it in `HMAC<name>` and as a `HashAlgorithmName`.
            Name : string
            Host : byte[] -> byte[] -> byte[]
        }

        override this.ToString () = this.Name

    let private algorithms : Algorithm list =
        [
            {
                Name = "MD5"
                Host = fun key message -> HMACMD5.HashData (key, message)
            }
            {
                Name = "SHA1"
                Host = fun key message -> HMACSHA1.HashData (key, message)
            }
            {
                Name = "SHA256"
                Host = fun key message -> HMACSHA256.HashData (key, message)
            }
            {
                Name = "SHA384"
                Host = fun key message -> HMACSHA384.HashData (key, message)
            }
            {
                Name = "SHA512"
                Host = fun key message -> HMACSHA512.HashData (key, message)
            }
        ]

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// The guest's message and keys, regenerated here.
    let private guestData (length : int) : byte[] =
        Array.init length (fun i -> byte (((i * 31 + (i >>> 5)) ^^^ 0x5A) &&& 0xFF))

    /// The guest for one algorithm: `ALGORITHM` stands for the digest's name. It writes each MAC to
    /// stdout.
    let guestSource =
        """
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    // Raw write(2) rather than Console, so that the only machinery between the MAC and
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

    static unsafe void Emit(byte[] mac)
    {
        fixed (byte* p = mac)
        {
            if (Write((IntPtr)1, p, mac.Length) != mac.Length) throw new Exception("short write");
        }
    }

    public static int Main(string[] args)
    {
        byte[] data = Data(5000);
        byte[] shortKey = Data(20);
        byte[] longKey = Data(200);

        // HmacOneShot, whose key and source are null when they are empty.
        Emit(HMACALGORITHM.HashData(shortKey, data));
        Emit(HMACALGORITHM.HashData(longKey, data));
        Emit(HMACALGORITHM.HashData(Array.Empty<byte>(), Array.Empty<byte>()));

        // HmacCreate, an HmacUpdate for each read, HmacFinal and HmacReset; then the same context
        // again.
        using (HMACALGORITHM hmac = new HMACALGORITHM(longKey))
        {
            using (MemoryStream stream = new MemoryStream(data)) Emit(hmac.ComputeHash(stream));
            Emit(hmac.ComputeHash(shortKey));
        }

        // HmacCurrent leaves the context running, and HmacCopy forks it.
        using (IncrementalHash running = IncrementalHash.CreateHMAC(HashAlgorithmName.ALGORITHM, shortKey))
        {
            running.AppendData(data, 0, 100);
            Emit(running.GetCurrentHash());
            using (IncrementalHash clone = running.Clone())
            {
                running.AppendData(data, 100, data.Length - 100);
                Emit(clone.GetHashAndReset());
            }
            Emit(running.GetHashAndReset());
        }

        // HmacCreate with an empty key, and HmacFinal with no update.
        using (IncrementalHash empty = IncrementalHash.CreateHMAC(HashAlgorithmName.ALGORITHM, Array.Empty<byte>()))
        {
            Emit(empty.GetHashAndReset());
        }

        return 0;
    }
}
"""

    [<TestCaseSource(nameof algorithms)>]
    let ``an HMAC through the OpenSSL natives agrees with the host on the linux-x64 CoreLib``
        (algorithm : Algorithm)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"HmacNatives%s{algorithm.Name}.cs"
                frameworkDir
                (guestSource.Replace ("ALGORITHM", algorithm.Name))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let data = guestData 5000
        let shortKey = guestData 20
        let longKey = guestData 200
        let empty = Array.empty<byte>

        let expected =
            [
                algorithm.Host shortKey data
                algorithm.Host longKey data
                algorithm.Host empty empty
                algorithm.Host longKey data
                algorithm.Host longKey shortKey
                algorithm.Host shortKey data.[0..99]
                algorithm.Host shortKey data.[0..99]
                algorithm.Host shortKey data
                algorithm.Host empty empty
            ]
            |> Array.concat

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// A guest that declares the HMAC imports itself. `BODY` is `Main`'s, in which `sha256` is an
    /// `EVP_MD`, and `key` and `data` point to three bytes each.
    let private handRolled =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMd5")] static extern IntPtr EvpMd5();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacCreate")] static extern IntPtr HmacCreate(byte* key, int keyLen, IntPtr md);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacDestroy")] static extern void HmacDestroy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacReset")] static extern int HmacReset(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacUpdate")] static extern int HmacUpdate(IntPtr ctx, byte* data, int len);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacFinal")] static extern int HmacFinal(IntPtr ctx, byte* md, int* len);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacCurrent")] static extern int HmacCurrent(IntPtr ctx, byte* md, int* len);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacCopy")] static extern IntPtr HmacCopy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_HmacOneShot")] static extern int HmacOneShot(IntPtr type, byte* key, int keySize, byte* source, int sourceSize, byte* md, int* mdSize);

    // HMAC-SHA-256 of "abc" and of "abcabc", under the key "key".
    static readonly byte[] Once = new byte[] { ONCE };
    static readonly byte[] Twice = new byte[] { TWICE };
    // HMAC-MD5 of "abc", under the same key.
    static readonly byte[] Md5 = new byte[] { MD5 };

    static byte[] Scratch()
    {
        byte[] buffer = new byte[64];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = 0xEE;
        return buffer;
    }

    // The rest of a 64-byte buffer is left alone.
    static bool Holds(byte[] buffer, byte[] expected)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != (i < expected.Length ? expected[i] : 0xEE)) return false;
        }
        return true;
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr sha256 = EvpSha256();
        byte[] keyBytes = new byte[] { (byte)'k', (byte)'e', (byte)'y' };
        byte[] dataBytes = new byte[] { (byte)'a', (byte)'b', (byte)'c' };
        byte[] output = Scratch();
        fixed (byte* key = keyBytes)
        fixed (byte* data = dataBytes)
        fixed (byte* md = output)
        {
BODY
        }
        return 0;
    }
}
"""

    let private handRolledWith (body : string) : string =
        let ascii (text : string) : byte[] = Text.Encoding.ASCII.GetBytes text

        let initialiser (mac : byte[]) : string =
            mac
            |> Array.map (fun b -> $"0x%02x{b}")
            |> String.concat ", "
            |> sprintf "{ %s }"

        let key = ascii "key"

        handRolled
            .Replace("{ ONCE }", initialiser (HMACSHA256.HashData (key, ascii "abc")))
            .Replace("{ TWICE }", initialiser (HMACSHA256.HashData (key, ascii "abcabc")))
            .Replace("{ MD5 }", initialiser (HMACMD5.HashData (key, ascii "abc")))
            .Replace ("BODY", body)

    /// What CoreLib's callers cannot see: the length written through `len`, the bytes beyond the MAC,
    /// and the arguments the shim's own C (`pal_hmac.c`) screens. Every check has its own exit code.
    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the shim's C and OpenSSL's contract say`` () : unit =
        let source =
            handRolledWith
                """
            IntPtr ctx = HmacCreate(key, 3, sha256);
            if (ctx == IntPtr.Zero) return 1;
            if (HmacUpdate(ctx, data, 3) != 1) return 2;
            if (HmacUpdate(ctx, null, 0) != 1) return 3;
            if (HmacUpdate(ctx, data, -1) != 0) return 4;

            // Screened: 0, and nothing is written or finalised.
            int length = -1;
            if (HmacFinal(ctx, md, null) != 0) return 5;
            if (HmacCurrent(ctx, md, null) != 0) return 6;
            if (HmacFinal(ctx, md, &length) != 0) return 7;
            if (HmacCurrent(ctx, md, &length) != 0) return 8;
            if (length != -1) return 9;
            if (!Holds(output, new byte[0])) return 10;

            length = 64;
            if (HmacCurrent(ctx, md, &length) != 1) return 11;
            if (length != 32) return 12;
            if (!Holds(output, Once)) return 13;

            // A copy continues independently.
            IntPtr copy = HmacCopy(ctx);
            if (copy == IntPtr.Zero || copy == ctx) return 14;
            if (HmacUpdate(ctx, data, 3) != 1) return 15;
            byte[] second = Scratch();
            fixed (byte* p = second)
            {
                length = 32;
                if (HmacFinal(ctx, p, &length) != 1) return 16;
                if (length != 32) return 17;
                if (!Holds(second, Twice)) return 18;

                if (HmacFinal(copy, p, &length) != 1) return 19;
                if (!Holds(second, Once)) return 20;
            }

            // A reset keeps the key.
            if (HmacReset(ctx) != 1) return 21;
            if (HmacUpdate(ctx, data, 3) != 1) return 22;
            byte[] third = Scratch();
            fixed (byte* p = third)
            {
                if (HmacFinal(ctx, p, &length) != 1) return 23;
            }
            if (!Holds(third, Once)) return 24;

            byte[] fourth = Scratch();
            fixed (byte* p = fourth)
            {
                length = 7;
                if (HmacOneShot(sha256, null, 3, data, 3, p, &length) != -1) return 25;
                if (length != 7) return 26;
                if (!Holds(fourth, new byte[0])) return 27;

                // HMAC writes the whole MAC, whatever it is told of the room.
                if (HmacOneShot(sha256, key, 3, data, 3, p, &length) != 1) return 28;
                if (length != 32) return 29;
                if (!Holds(fourth, Once)) return 30;
            }

            HmacDestroy(copy);
            HmacDestroy(ctx);
            HmacDestroy(IntPtr.Zero);
"""

        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "HmacHandRolled.cs" source

        terminalState.LatchedExitCode |> shouldEqual 0

        for handle in [ HmacCtxHandle 1L ; HmacCtxHandle 2L ] do
            OpenSslObjectTable.isLive handle terminalState.Hmacs |> shouldEqual false

    /// Calls no caller in CoreLib makes, whose answers were measured on real .NET 10 with OpenSSL
    /// 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5, which all agree. Every check has its own exit code.
    let private answered : TestCaseData list =
        [
            "a bad length, whatever the context is",
            """
            foreach (IntPtr notAContext in new IntPtr[] { IntPtr.Zero, (IntPtr)1, sha256 })
            {
                int length = -1;
                if (HmacUpdate(notAContext, data, -1) != 0) return 1;
                if (HmacFinal(notAContext, md, null) != 0) return 2;
                if (HmacCurrent(notAContext, md, null) != 0) return 3;
                if (HmacFinal(notAContext, md, &length) != 0) return 4;
                if (HmacCurrent(notAContext, md, &length) != 0) return 5;
                if (length != -1) return 6;
            }
            if (!Holds(output, new byte[0])) return 7;
"""

            "a one-shot with nowhere to put the MAC",
            """
            foreach (int room in new int[] { 64, 7, 0, -5 })
            {
                int length = room;
                if (HmacOneShot(sha256, key, 3, data, 3, null, &length) != 1) return 1;
                if (length != 32) return 2;
            }
"""

            "HMAC-MD5 told of a buffer shorter than the MAC",
            """
            IntPtr ctx = HmacCreate(key, 3, EvpMd5());
            if (HmacUpdate(ctx, data, 3) != 1) return 1;
            int length = 7;
            if (HmacCurrent(ctx, md, &length) != 1) return 2;
            if (length != 16) return 3;
            if (!Holds(output, Md5)) return 4;
            for (int i = 0; i < output.Length; i++) output[i] = 0xEE;
            length = 0;
            if (HmacFinal(ctx, md, &length) != 1) return 5;
            if (length != 16) return 6;
            if (!Holds(output, Md5)) return 7;
"""
        ]
        |> List.map (fun (name, body) -> TestCaseData(body).SetArgDisplayNames name)

    [<TestCaseSource(nameof answered)>]
    let ``a call CoreLib never makes is answered as real .NET answers it`` (body : string) : unit =
        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "HmacAnswered.cs" (handRolledWith body)

        terminalState.LatchedExitCode |> shouldEqual 0

    /// Calls whose answer the shim leaves to OpenSSL or to undefined behaviour, each with what the
    /// refusal must name.
    let private refused : TestCaseData list =
        [
            "a short buffer", "int length = 31; HmacFinal(ctx, md, &length);", [ "CryptoNative_HmacFinal" ; "31" ]
            "a null output", "int length = 32; HmacFinal(ctx, null, &length);", [ "CryptoNative_HmacFinal" ; "md" ]
            "a null context", "HmacReset(IntPtr.Zero);", [ "CryptoNative_HmacReset" ; "null" ]
            // Handles count up from 1, so this has the bits of the live context.
            "a forged context", "HmacDestroy((IntPtr)1);", [ "CryptoNative_HmacDestroy" ]
            "an EVP_MD as a context", "HmacDestroy(sha256);", [ "CryptoNative_HmacDestroy" ; "EVP_MD" ]
            "a context as an EVP_MD", "HmacCreate(key, 3, ctx);", [ "CryptoNative_HmacCreate" ; "HMAC_CTX" ]
            "a negative key length", "HmacCreate(key, -1, sha256);", [ "CryptoNative_HmacCreate" ; "keyLen" ]
            "a null EVP_MD", "HmacCreate(key, 3, IntPtr.Zero);", [ "CryptoNative_HmacCreate" ; "null EVP_MD" ]
            "a destroyed context", "HmacDestroy(ctx); HmacReset(ctx);", [ "CryptoNative_HmacReset" ; "not live" ]
        ]
        |> List.map (fun (name, call, named) -> TestCaseData(call, named).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what the shim does not define is refused by name`` (call : string) (named : string list) : unit =
        let source =
            handRolledWith $"            IntPtr ctx = HmacCreate(key, 3, sha256);\n            %s{call}\n"

        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel "HmacRefused.cs" source
                |> ignore<IlMachineState>
            )

        for text in named do
            exn.Message |> shouldContainText text
