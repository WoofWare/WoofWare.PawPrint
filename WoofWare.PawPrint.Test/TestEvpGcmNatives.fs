namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// The OpenSSL EVP natives for AES-GCM, reached the way `System.Security.Cryptography.AesGcm` reaches
/// them on Linux.
///
/// Linux-flavour only, for the reason `TestEvpDigestNatives` gives.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEvpGcmNatives =

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// The guest for one size of key: `KEYBYTES` stands for its length. It writes each ciphertext and
    /// tag to stdout, and checks decryption for itself.
    let private guestSource =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    // Raw write(2) rather than Console, so that the only machinery between the ciphertext and
    // the assertion is the one under test.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    static byte[] Data(int length, int step)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * step + (i >> 4));
        return data;
    }

    static unsafe void Emit(byte[] bytes)
    {
        if (bytes.Length == 0) return;
        fixed (byte* p = bytes)
        {
            if (Write((IntPtr)1, p, bytes.Length) != bytes.Length) throw new Exception("short write");
        }
    }

    static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static bool RoundTrips(AesGcm gcm, byte[] nonce, byte[] text, byte[] associated, int tagSize)
    {
        byte[] ciphertext = new byte[text.Length];
        byte[] tag = new byte[tagSize];
        gcm.Encrypt(nonce, text, ciphertext, tag, associated);
        Emit(ciphertext);
        Emit(tag);
        byte[] back = new byte[text.Length];
        gcm.Decrypt(nonce, ciphertext, tag, back, associated);
        return Same(back, text);
    }

    public static int Main(string[] args)
    {
        if (!AesGcm.IsSupported) return 1;

        byte[] text = Data(100, 7);
        byte[] associated = Data(21, 5);

        // One object, and so one context, for every message.
        using (AesGcm gcm = new AesGcm(Data(KEYBYTES, 3), 16))
        {
            if (!RoundTrips(gcm, Data(12, 11), text, associated, 16)) return 2;
            if (!RoundTrips(gcm, Data(12, 13), text, null, 16)) return 3;
            if (!RoundTrips(gcm, Data(12, 17), Array.Empty<byte>(), associated, 16)) return 4;
            if (!RoundTrips(gcm, Data(12, 19), Array.Empty<byte>(), null, 16)) return 5;

            // A forgery is rejected, and what was decrypted is wiped.
            byte[] ciphertext = new byte[text.Length];
            byte[] tag = new byte[16];
            gcm.Encrypt(Data(12, 23), text, ciphertext, tag, associated);
            tag[15] ^= 1;
            byte[] back = Data(text.Length, 1);
            try
            {
                gcm.Decrypt(Data(12, 23), ciphertext, tag, back, associated);
                return 6;
            }
            catch (AuthenticationTagMismatchException)
            {
            }
            if (!Same(back, new byte[text.Length])) return 7;

            // The context survives it.
            if (!RoundTrips(gcm, Data(12, 29), text, associated, 16)) return 8;
        }

        using (AesGcm gcm = new AesGcm(Data(KEYBYTES, 3), 12))
        {
            if (!RoundTrips(gcm, Data(12, 11), text, associated, 12)) return 9;
        }

        return 0;
    }
}
"""

    [<TestCase 16>]
    [<TestCase 24>]
    [<TestCase 32>]
    let ``AesGcm through the EVP cipher natives agrees with the host on the linux-x64 CoreLib``
        (keyBytes : int)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"EvpGcmNatives%d{keyBytes}.cs"
                frameworkDir
                (guestSource.Replace ("KEYBYTES", string<int> keyBytes))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let data (length : int) (step : int) : byte[] =
            Array.init length (fun i -> byte (i * step + (i >>> 4)))

        let text = data 100 7
        let associated = data 21 5
        // Apple's library gives only whole tags. A shorter one is the start of it.
        use host = new AesGcm (data keyBytes 3, 16)

        let encrypt (nonceStep : int) (text : byte[]) (associated : byte[]) (tagSize : int) : byte[] =
            let ciphertext = Array.zeroCreate<byte> text.Length
            let tag = Array.zeroCreate<byte> 16
            host.Encrypt (data 12 nonceStep, text, ciphertext, tag, associated)
            Array.append ciphertext tag.[0 .. tagSize - 1]

        let expected =
            [
                encrypt 11 text associated 16
                encrypt 13 text [||] 16
                encrypt 17 [||] associated 16
                encrypt 19 [||] [||] 16
                encrypt 29 text associated 16
                encrypt 11 text associated 12
            ]
            |> Array.concat

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// A guest that declares the cipher imports itself. `BODY` is `Main`'s, in which `ctx` has an
    /// AES-128-GCM key and no nonce.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Cbc")] static extern IntPtr EvpAes128Cbc();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Gcm")] static extern IntPtr EvpAes128Gcm();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreate2")] static extern IntPtr Create(IntPtr type, byte* key, int keyLength, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreatePartial")] static extern IntPtr CreatePartial(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetKeyAndIV")] static extern int SetKeyAndIV(IntPtr ctx, byte* key, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetGcmNonceLength")] static extern int SetNonceLength(IntPtr ctx, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherUpdate")] static extern int Update(IntPtr ctx, byte* output, int* outl, byte* input, int inl);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherFinalEx")] static extern int Final(IntPtr ctx, byte* output, int* outl);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherGetGcmTag")] static extern int GetTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetGcmTag")] static extern int SetTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherDestroy")] static extern void Destroy(IntPtr ctx);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte[] zeros = new byte[16];
        byte[] buffer = new byte[64];
        byte[] tags = new byte[16];
        int length = -1;
        fixed (byte* zero = zeros)
        fixed (byte* p = buffer)
        fixed (byte* tag = tags)
        {
            IntPtr ctx = CreatePartial(EvpAes128Gcm());
            if (ctx == IntPtr.Zero) return 1;
            if (SetKeyAndIV(ctx, zero, null, -1) != 1) return 2;
            if (SetNonceLength(ctx, 12) != 1) return 3;
BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    /// What CoreLib's callers cannot see: associated data and text may come in pieces, an update may
    /// write over its own input, and a rejected tag leaves `*outl` alone.
    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the shim's C and OpenSSL's contract say`` () : unit =
        let literal (bytes : byte[]) : string =
            bytes |> Array.map (fun b -> $"0x%02x{b}") |> String.concat ", "

        use host = new AesGcm (Array.zeroCreate<byte> 16, 16)
        let expected = Array.zeroCreate<byte> 30
        let expectedTag = Array.zeroCreate<byte> 16

        host.Encrypt (
            Array.zeroCreate<byte> 12,
            Array.zeroCreate<byte> 30,
            expected,
            expectedTag,
            Array.zeroCreate<byte> 15
        )

        let source =
            handRolled
                $"""
            byte[] expected = new byte[] {{ %s{literal expected} }};
            byte[] expectedTag = new byte[] {{ %s{literal expectedTag} }};

            if (SetKeyAndIV(ctx, null, zero, 1) != 1) return 4;
            if (Update(ctx, null, &length, zero, 10) != 1 || length != 10) return 5;
            if (Update(ctx, null, &length, zero, 5) != 1 || length != 5) return 6;
            if (Update(ctx, null, &length, null, 0) != 1 || length != 0) return 7;
            if (Update(ctx, p, &length, p, 7) != 1 || length != 7) return 8;
            if (Update(ctx, p + 7, &length, p + 7, 23) != 1 || length != 23) return 9;
            for (int i = 0; i < 30; i++) if (buffer[i] != expected[i]) return 10;
            if (Final(ctx, null, &length) != 1 || length != 0) return 11;
            if (GetTag(ctx, tag, 16) != 1) return 12;
            for (int i = 0; i < 16; i++) if (tags[i] != expectedTag[i]) return 13;

            // The same context, the other way.
            if (SetKeyAndIV(ctx, null, zero, 0) != 1) return 14;
            if (SetTag(ctx, tag, 16) != 1) return 15;
            if (Update(ctx, null, &length, zero, 15) != 1) return 16;
            if (Update(ctx, p, &length, p, 30) != 1 || length != 30) return 17;
            for (int i = 0; i < 30; i++) if (buffer[i] != 0) return 18;
            if (Final(ctx, null, &length) != 1 || length != 0) return 19;

            // A tag for something else.
            if (SetKeyAndIV(ctx, null, zero, 0) != 1) return 20;
            if (Update(ctx, p, &length, p, 30) != 1) return 21;
            if (SetTag(ctx, tag, 16) != 1) return 22;
            length = 77;
            if (Final(ctx, null, &length) != 0 || length != 77) return 23;

            Destroy(ctx);
"""

        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "EvpGcmHandRolled.cs" source

        terminalState.LatchedExitCode |> shouldEqual 0

        OpenSslObjectTable.isLive (EvpCipherCtxHandle 1L) terminalState.EvpCiphers
        |> shouldEqual false

    /// Calls whose answer the shim leaves to OpenSSL or to undefined behaviour, each with what the
    /// refusal must name.
    let private refused : TestCaseData list =
        [
            "an update without a nonce", "Update(ctx, p, &length, p, 16);", [ "CryptoNative_EvpCipherUpdate" ; "nonce" ]
            "a second message under one nonce",
            "SetKeyAndIV(ctx, null, zero, 1); Final(ctx, p, &length); Update(ctx, p, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "nonce" ]
            "associated data after the text",
            "SetKeyAndIV(ctx, null, zero, 1); Update(ctx, p, &length, p, 1); Update(ctx, null, &length, p, 1);",
            [ "CryptoNative_EvpCipherUpdate" ; "associated data" ]
            "a partial overlap",
            "SetKeyAndIV(ctx, null, zero, 1); Update(ctx, p + 1, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "another nonce length",
            "SetNonceLength(ctx, 16);",
            [ "CryptoNative_EvpCipherSetGcmNonceLength" ; "ivLength" ]
            "a nonce length after the nonce",
            "SetKeyAndIV(ctx, null, zero, 1); SetNonceLength(ctx, 12);",
            [ "CryptoNative_EvpCipherSetGcmNonceLength" ; "nonce" ]
            "a nonce length after a message",
            "SetKeyAndIV(ctx, null, zero, 1); Final(ctx, p, &length); SetNonceLength(ctx, 12);",
            [ "CryptoNative_EvpCipherSetGcmNonceLength" ; "nonce" ]
            "a key with no such direction",
            "SetKeyAndIV(ctx, zero, null, 2);",
            [ "CryptoNative_EvpCipherSetKeyAndIV" ; "enc" ]
            "a nonce without a direction",
            "SetKeyAndIV(ctx, null, zero, -1);",
            [ "CryptoNative_EvpCipherSetKeyAndIV" ; "enc" ]
            "a nonce before the key",
            "SetKeyAndIV(CreatePartial(EvpAes128Gcm()), null, zero, 1);",
            [ "CryptoNative_EvpCipherSetKeyAndIV" ; "key" ]
            "neither a key nor a nonce",
            "SetKeyAndIV(ctx, null, null, 1);",
            [ "CryptoNative_EvpCipherSetKeyAndIV" ; "neither" ]
            "a tag before the final",
            "SetKeyAndIV(ctx, null, zero, 1); GetTag(ctx, tag, 16);",
            [ "CryptoNative_EvpCipherGetGcmTag" ; "finalised" ]
            "the tag of a decryption",
            "SetKeyAndIV(ctx, null, zero, 0); SetTag(ctx, tag, 16); Final(ctx, p, &length); GetTag(ctx, tag, 16);",
            [ "CryptoNative_EvpCipherGetGcmTag" ; "decrypt" ]
            "too long a tag",
            "SetKeyAndIV(ctx, null, zero, 1); Final(ctx, p, &length); GetTag(ctx, tag, 17);",
            [ "CryptoNative_EvpCipherGetGcmTag" ; "tagLength" ]
            "a tag for an encryption to check",
            "SetKeyAndIV(ctx, null, zero, 1); SetTag(ctx, tag, 16);",
            [ "CryptoNative_EvpCipherSetGcmTag" ; "encrypt" ]
            "a decryption with no tag to check",
            "SetKeyAndIV(ctx, null, zero, 0); Final(ctx, p, &length);",
            [ "CryptoNative_EvpCipherFinalEx" ; "tag" ]
            "GCM through Create2",
            "Create(EvpAes128Gcm(), zero, 128, zero, 1);",
            [ "CryptoNative_EvpCipherCreate2" ; "GCM" ]
            "CBC through CreatePartial",
            "CreatePartial(EvpAes128Cbc());",
            [ "CryptoNative_EvpCipherCreatePartial" ; "CBC" ]
            "a CBC context's GCM tag",
            "GetTag(Create(EvpAes128Cbc(), zero, 128, zero, 1), tag, 16);",
            [ "CryptoNative_EvpCipherGetGcmTag" ; "GCM" ]
        ]
        |> List.map (fun (name, call, named) -> TestCaseData(call, named).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what the shim does not define is refused by name`` (call : string) (named : string list) : unit =
        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel "EvpGcmRefused.cs" (handRolled $"            %s{call}\n")
                |> ignore<IlMachineState>
            )

        for text in named do
            exn.Message |> shouldContainText text

    /// A guest that gives a context its key, declaring the direction as a `type'` that `definition`
    /// defines.
    let private declaringDirection (type' : string) (definition : string) : string =
        """
using System;
using System.Runtime.InteropServices;

DEFINITION

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Gcm")] static extern IntPtr EvpAes128Gcm();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreatePartial")] static extern IntPtr CreatePartial(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetKeyAndIV")] static extern int SetKeyAndIV(IntPtr ctx, byte* key, byte* iv, TYPE enc);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte* key = stackalloc byte[16];
        return SetKeyAndIV(CreatePartial(EvpAes128Gcm()), key, null, default) == 1 ? 0 : 1;
    }
}
"""
            .Replace("DEFINITION", definition)
            .Replace ("TYPE", type')

    [<TestCase("int", "")>]
    [<TestCase("EvpCipherDirection", "enum EvpCipherDirection { }")>]
    [<TestCase("Way", "enum Way { }")>]
    let ``the direction may be any enum over int`` (type' : string, definition : string) : unit =
        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "EvpGcmDirection.cs" (declaringDirection type' definition)

        terminalState.LatchedExitCode |> shouldEqual 0

    [<TestCase("long", "")>]
    [<TestCase("EvpCipherDirection", "enum EvpCipherDirection : long { }")>]
    [<TestCase("EvpCipherDirection", "struct EvpCipherDirection { public int Value; }")>]
    let ``a direction that is not passed as an int is refused, whatever its name``
        (type' : string, definition : string)
        : unit
        =
        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel
                    "EvpGcmDirectionRefused.cs"
                    (declaringDirection type' definition)
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "Program::SetKeyAndIV"
        exn.Message |> shouldContainText "enum over int"
