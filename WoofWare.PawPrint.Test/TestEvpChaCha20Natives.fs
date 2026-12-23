namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// The OpenSSL EVP natives for ChaCha20-Poly1305, reached the way
/// `System.Security.Cryptography.ChaCha20Poly1305` reaches them on Linux.
///
/// Linux-flavour only, for the reason `TestEvpDigestNatives` gives. `TestEvpGcmNatives` covers what every
/// authenticated cipher's context has in common.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEvpChaCha20Natives =

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// Writes each ciphertext and tag to stdout, and checks decryption for itself.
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

    static bool RoundTrips(ChaCha20Poly1305 cipher, byte[] nonce, byte[] text, byte[] associated)
    {
        byte[] ciphertext = new byte[text.Length];
        byte[] tag = new byte[16];
        cipher.Encrypt(nonce, text, ciphertext, tag, associated);
        Emit(ciphertext);
        Emit(tag);
        byte[] back = new byte[text.Length];
        cipher.Decrypt(nonce, ciphertext, tag, back, associated);
        return Same(back, text);
    }

    public static int Main(string[] args)
    {
        if (!ChaCha20Poly1305.IsSupported) return 1;

        byte[] text = Data(100, 7);
        byte[] associated = Data(21, 5);

        // One object, and so one context, for every message.
        using (ChaCha20Poly1305 cipher = new ChaCha20Poly1305(Data(32, 3)))
        {
            if (!RoundTrips(cipher, Data(12, 11), text, associated)) return 2;
            if (!RoundTrips(cipher, Data(12, 13), text, null)) return 3;
            if (!RoundTrips(cipher, Data(12, 17), Array.Empty<byte>(), associated)) return 4;
            if (!RoundTrips(cipher, Data(12, 19), Array.Empty<byte>(), null)) return 5;

            // A forgery is rejected, and what was decrypted is wiped.
            byte[] ciphertext = new byte[text.Length];
            byte[] tag = new byte[16];
            cipher.Encrypt(Data(12, 23), text, ciphertext, tag, associated);
            tag[15] ^= 1;
            byte[] back = Data(text.Length, 1);
            try
            {
                cipher.Decrypt(Data(12, 23), ciphertext, tag, back, associated);
                return 6;
            }
            catch (AuthenticationTagMismatchException)
            {
            }
            if (!Same(back, new byte[text.Length])) return 7;

            // The output may be written over the input.
            byte[] both = Data(text.Length, 7);
            cipher.Encrypt(Data(12, 31), both, both, tag, associated);
            Emit(both);
            Emit(tag);
            cipher.Decrypt(Data(12, 31), both, tag, both, associated);
            if (!Same(both, text)) return 9;

            // The context survives it all.
            if (!RoundTrips(cipher, Data(12, 29), text, associated)) return 8;
        }

        return 0;
    }
}
"""

    [<Test>]
    let ``ChaCha20Poly1305 through the EVP cipher natives agrees with the host on the linux-x64 CoreLib`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework "EvpChaCha20Natives.cs" frameworkDir guestSource

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let data (length : int) (step : int) : byte[] =
            Array.init length (fun i -> byte (i * step + (i >>> 4)))

        let text = data 100 7
        let associated = data 21 5
        use host = new ChaCha20Poly1305 (data 32 3)

        let encrypt (nonceStep : int) (text : byte[]) (associated : byte[]) : byte[] =
            let ciphertext = Array.zeroCreate<byte> text.Length
            let tag = Array.zeroCreate<byte> 16
            host.Encrypt (data 12 nonceStep, text, ciphertext, tag, associated)
            Array.append ciphertext tag

        let expected =
            [
                encrypt 11 text associated
                encrypt 13 text [||]
                encrypt 17 [||] associated
                encrypt 19 [||] [||]
                encrypt 31 text associated
                encrypt 29 text associated
            ]
            |> Array.concat

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// A guest that declares the cipher imports itself. `BODY` is `Main`'s, in which `ctx` has a key of
    /// zeros and no nonce.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpChaCha20Poly1305")] static extern IntPtr EvpChaCha20Poly1305();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Cbc")] static extern IntPtr EvpAes128Cbc();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreate2")] static extern IntPtr Create(IntPtr type, byte* key, int keyLength, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreatePartial")] static extern IntPtr CreatePartial(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetKeyAndIV")] static extern int SetKeyAndIV(IntPtr ctx, byte* key, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetGcmNonceLength")] static extern int SetNonceLength(IntPtr ctx, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherUpdate")] static extern int Update(IntPtr ctx, byte* output, int* outl, byte* input, int inl);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherFinalEx")] static extern int Final(IntPtr ctx, byte* output, int* outl);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherGetGcmTag")] static extern int GetGcmTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetGcmTag")] static extern int SetGcmTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherGetAeadTag")] static extern int GetTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherSetAeadTag")] static extern int SetTag(IntPtr ctx, byte* tag, int length);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherDestroy")] static extern void Destroy(IntPtr ctx);

    static bool Is(byte* bytes, string expected)
    {
        for (int i = 0; i < expected.Length / 2; i++)
        {
            int high = expected[2 * i], low = expected[2 * i + 1];
            high = high >= 'a' ? high - 'a' + 10 : high - '0';
            low = low >= 'a' ? low - 'a' + 10 : low - '0';
            if (bytes[i] != high * 16 + low) return false;
        }
        return true;
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte[] zeros = new byte[32];
        byte[] buffer = new byte[128];
        byte[] tags = new byte[16];
        int length = -1;
        fixed (byte* zero = zeros)
        fixed (byte* p = buffer)
        fixed (byte* tag = tags)
        {
            IntPtr ctx = CreatePartial(EvpChaCha20Poly1305());
            if (ctx == IntPtr.Zero) return 1;
            if (SetKeyAndIV(ctx, zero, null, -1) != 1) return 2;
BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    /// The ciphertext and tag here, and each answer, are what the real shim gave on linux-arm64 with
    /// OpenSSL 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5. The two entry points that give a tag are one to
    /// OpenSSL, as are the two that set one, so either serves either cipher.
    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the real shim did`` () : unit =
        let source =
            handRolled
                """
            const string Ciphertext = "9f07e7be5551387a98ba977c732d080dcb0f29a048e3656912c6533e32ee7aed29b721769ce64e43d57133b074d839d531ed1f28510afb45ace10a1f4b794d6f2d09a0e663266ce1ae7ed1081968a0758e718e997bd362c6b0c34634a9a0b35d01273768";
            const string Tag = "6b5debd67bb8962de4a8c434cc76d388";

            if (SetNonceLength(ctx, 12) != 1) return 3;
            if (SetKeyAndIV(ctx, null, zero, 1) != 1) return 4;
            if (Update(ctx, null, &length, zero, 10) != 1 || length != 10) return 5;
            if (Update(ctx, null, &length, zero, 5) != 1 || length != 5) return 6;
            if (Update(ctx, null, &length, null, 0) != 1 || length != 0) return 7;
            if (Update(ctx, p, &length, p, 7) != 1 || length != 7) return 8;
            if (Update(ctx, p + 7, &length, p + 7, 93) != 1 || length != 93) return 9;
            if (!Is(p, Ciphertext)) return 10;
            if (Final(ctx, null, &length) != 1 || length != 0) return 11;
            if (GetGcmTag(ctx, tag, 16) != 1 || !Is(tag, Tag)) return 12;
            for (int i = 0; i < 16; i++) tags[i] = 0;
            if (GetTag(ctx, tag, 12) != 1 || !Is(tag, Tag.Substring(0, 24)) || tags[12] != 0) return 13;
            if (GetTag(ctx, tag, 16) != 1 || !Is(tag, Tag)) return 14;

            // A tag may be cut short, and may be set before the text or after it.
            if (SetKeyAndIV(ctx, null, zero, 0) != 1) return 15;
            if (SetTag(ctx, tag, 12) != 1) return 16;
            if (Update(ctx, null, &length, zero, 15) != 1) return 17;
            if (Update(ctx, p, &length, p, 100) != 1 || length != 100) return 18;
            for (int i = 0; i < 100; i++) if (buffer[i] != 0) return 19;
            if (Final(ctx, null, &length) != 1 || length != 0) return 20;

            // The tag of other associated data.
            if (SetKeyAndIV(ctx, null, zero, 0) != 1) return 21;
            if (Update(ctx, null, &length, zero, 14) != 1) return 22;
            if (Update(ctx, p, &length, p, 100) != 1) return 23;
            if (SetGcmTag(ctx, tag, 16) != 1) return 24;
            length = 77;
            if (Final(ctx, null, &length) != 0 || length != 77) return 25;

            Destroy(ctx);
"""

        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "EvpChaCha20HandRolled.cs" source

        terminalState.LatchedExitCode |> shouldEqual 0

    /// Calls that CoreLib never makes and that PawPrint does not model, each with what the refusal must
    /// name.
    let private refused : TestCaseData list =
        [
            "another nonce length",
            "SetNonceLength(ctx, 8);",
            [ "CryptoNative_EvpCipherSetGcmNonceLength" ; "ivLength" ]
            "ChaCha20-Poly1305 through Create2",
            "Create(EvpChaCha20Poly1305(), zero, 256, zero, 1);",
            [ "CryptoNative_EvpCipherCreate2" ; "ChaCha20-Poly1305" ]
            "a partial overlap",
            "SetKeyAndIV(ctx, null, zero, 1); Update(ctx, p + 1, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "too long a tag",
            "SetKeyAndIV(ctx, null, zero, 1); Final(ctx, p, &length); GetTag(ctx, tag, 17);",
            [ "CryptoNative_EvpCipherGetAeadTag" ; "tagLength" ]
            "a tag for an encryption to check",
            "SetKeyAndIV(ctx, null, zero, 1); SetTag(ctx, tag, 16);",
            [ "CryptoNative_EvpCipherSetAeadTag" ; "encrypt" ]
            "a CBC context's tag",
            "GetTag(Create(EvpAes128Cbc(), zero, 128, zero, 1), tag, 16);",
            [ "CryptoNative_EvpCipherGetAeadTag" ; "authenticates" ]
        ]
        |> List.map (fun (name, call, named) -> TestCaseData(call, named).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what PawPrint does not model is refused by name`` (call : string) (named : string list) : unit =
        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel "EvpChaCha20Refused.cs" (handRolled $"            %s{call}\n")
                |> ignore<IlMachineState>
            )

        for text in named do
            exn.Message |> shouldContainText text
