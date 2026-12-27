namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// The OpenSSL EVP cipher natives, reached the way `System.Security.Cryptography`'s `Aes` and
/// `TripleDES` reach them on Linux.
///
/// Linux-flavour only, for the reason `TestEvpDigestNatives` gives.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEvpCipherNatives =

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// The guest for one size of key: `KEYBYTES` stands for its length. It writes each ciphertext to
    /// stdout, and checks for itself that each decrypts to what it encrypted.
    let private guestSource =
        """
using System;
using System.IO;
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

    public static int Main(string[] args)
    {
        byte[] iv = Data(16, 11);
        byte[] text = Data(100, 7);
        byte[] blocks = Data(64, 5);

        using (Aes aes = Aes.Create())
        {
            aes.Key = Data(KEYBYTES, 3);

            byte[] ecb = aes.EncryptEcb(text, PaddingMode.PKCS7);
            Emit(ecb);
            if (!Same(aes.DecryptEcb(ecb, PaddingMode.PKCS7), text)) return 1;

            byte[] cbc = aes.EncryptCbc(text, iv, PaddingMode.PKCS7);
            Emit(cbc);
            if (!Same(aes.DecryptCbc(cbc, iv, PaddingMode.PKCS7), text)) return 2;

            byte[] cfb8 = aes.EncryptCfb(text, iv, PaddingMode.None, 8);
            Emit(cfb8);
            if (!Same(aes.DecryptCfb(cfb8, iv, PaddingMode.None, 8), text)) return 3;

            byte[] cfb128 = aes.EncryptCfb(blocks, iv, PaddingMode.None, 128);
            Emit(cfb128);
            if (!Same(aes.DecryptCfb(cfb128, iv, PaddingMode.None, 128), blocks)) return 4;

            // An empty message still updates and finalises the context.
            Emit(aes.EncryptCbc(Array.Empty<byte>(), iv, PaddingMode.PKCS7));
            if (aes.EncryptCbc(Array.Empty<byte>(), iv, PaddingMode.None).Length != 0) return 5;

            // Many updates of one context, which TransformFinalBlock resets for the next message.
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            using (ICryptoTransform encryptor = aes.CreateEncryptor())
            {
                byte[] output = new byte[112];
                int written = encryptor.TransformBlock(text, 0, 16, output, 0);
                written += encryptor.TransformBlock(text, 16, 48, output, written);
                byte[] last = encryptor.TransformFinalBlock(text, 64, 36);
                Array.Copy(last, 0, output, written, last.Length);
                if (written + last.Length != 112) return 6;
                Emit(output);
                Emit(encryptor.TransformFinalBlock(blocks, 0, 64));
            }
        }

        // A key and IV of the runtime's own choosing.
        using (Aes aes = Aes.Create())
        {
            if (!Same(aes.DecryptCbc(aes.EncryptCbc(text, aes.IV), aes.IV), text)) return 7;
        }

        return 0;
    }
}
"""

    [<TestCase 16>]
    [<TestCase 24>]
    [<TestCase 32>]
    let ``AES through the EVP cipher natives agrees with the host on the linux-x64 CoreLib`` (keyBytes : int) : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"EvpCipherNatives%d{keyBytes}.cs"
                frameworkDir
                (guestSource.Replace ("KEYBYTES", string<int> keyBytes))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let data (length : int) (step : int) : byte[] =
            Array.init length (fun i -> byte (i * step + (i >>> 4)))

        let iv = data 16 11
        let text = data 100 7
        let blocks = data 64 5
        use aes = Aes.Create ()
        aes.Key <- data keyBytes 3

        let expected =
            [
                aes.EncryptEcb (text, PaddingMode.PKCS7)
                aes.EncryptCbc (text, iv, PaddingMode.PKCS7)
                aes.EncryptCfb (text, iv, PaddingMode.None, 8)
                aes.EncryptCfb (blocks, iv, PaddingMode.None, 128)
                aes.EncryptCbc (Array.empty<byte>, iv, PaddingMode.PKCS7)
                aes.EncryptCbc (text, iv, PaddingMode.PKCS7)
                aes.EncryptCbc (blocks, iv, PaddingMode.PKCS7)
            ]
            |> Array.concat

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// A guest that declares the cipher imports itself. `BODY` is `Main`'s, in which `ctx` encrypts
    /// with AES-128-CBC and has OpenSSL's padding turned off.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Cbc")] static extern IntPtr EvpAes128Cbc();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpAes128Cfb128")] static extern IntPtr EvpAes128Cfb128();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDes3Cbc")] static extern IntPtr EvpDes3Cbc();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreate2")] static extern IntPtr Create(IntPtr type, byte* key, int keyLength, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherDestroy")] static extern void Destroy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherReset")] static extern int Reset(IntPtr ctx, byte* iv, int ivLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCtxSetPadding")] static extern int SetPadding(IntPtr ctx, int padding);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherUpdate")] static extern int Update(IntPtr ctx, byte* output, int* outl, byte* input, int inl);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherFinalEx")] static extern int Final(IntPtr ctx, byte* output, int* outl);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr aes = EvpAes128Cbc();
        byte[] zeros = new byte[16];
        byte[] buffer = new byte[64];
        int length = -1;
        fixed (byte* zero = zeros)
        fixed (byte* p = buffer)
        {
            IntPtr ctx = Create(aes, zero, 128, zero, 1);
            if (ctx == IntPtr.Zero) return 1;
            if (SetPadding(ctx, 0) != 1) return 2;
BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    /// The guest for triple DES: `KEYBYTES` stands for the length of its key. A key of two DES keys works
    /// only through a transform, for which CoreLib makes it three; the one-shot methods hand the short one
    /// to OpenSSL.
    let private tripleDesSource =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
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

    static bool Transform(TripleDES des, CipherMode mode, PaddingMode padding, int feedback, byte[] text)
    {
        des.Mode = mode;
        des.Padding = padding;
        des.FeedbackSize = feedback;

        using (ICryptoTransform encryptor = des.CreateEncryptor())
        using (ICryptoTransform decryptor = des.CreateDecryptor())
        {
            byte[] encrypted = encryptor.TransformFinalBlock(text, 0, text.Length);
            Emit(encrypted);
            return Same(decryptor.TransformFinalBlock(encrypted, 0, encrypted.Length), text);
        }
    }

    public static int Main(string[] args)
    {
        byte[] iv = Data(8, 11);
        byte[] text = Data(50, 7);
        byte[] blocks = Data(32, 5);

        using (TripleDES des = TripleDES.Create())
        {
            des.Key = Data(KEYBYTES, 3);
            des.IV = iv;

            if (!Transform(des, CipherMode.ECB, PaddingMode.PKCS7, 8, text)) return 1;
            if (!Transform(des, CipherMode.CBC, PaddingMode.PKCS7, 8, text)) return 2;
            if (!Transform(des, CipherMode.CFB, PaddingMode.None, 8, text)) return 3;
            if (!Transform(des, CipherMode.CFB, PaddingMode.None, 64, blocks)) return 4;

            if (KEYBYTES == 24)
            {
                byte[] cbc = des.EncryptCbc(text, iv, PaddingMode.PKCS7);
                Emit(cbc);
                if (!Same(des.DecryptCbc(cbc, iv, PaddingMode.PKCS7), text)) return 5;
            }
        }

        // A key and IV of the runtime's own choosing.
        using (TripleDES des = TripleDES.Create())
        {
            if (!Same(des.DecryptCbc(des.EncryptCbc(text, des.IV), des.IV), text)) return 6;
        }

        return 0;
    }
}
"""

    [<TestCase 16>]
    [<TestCase 24>]
    let ``triple DES through the EVP cipher natives agrees with the host on the linux-x64 CoreLib``
        (keyBytes : int)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"EvpTripleDesNatives%d{keyBytes}.cs"
                frameworkDir
                (tripleDesSource.Replace ("KEYBYTES", string<int> keyBytes))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let data (length : int) (step : int) : byte[] =
            Array.init length (fun i -> byte (i * step + (i >>> 4)))

        let iv = data 8 11
        let text = data 50 7
        let blocks = data 32 5
        use des = TripleDES.Create ()

        // The three DES keys that a key of two stands for.
        des.Key <-
            match keyBytes with
            | 16 -> Array.append (data 16 3) (data 8 3)
            | _ -> data keyBytes 3

        let expected =
            [
                des.EncryptEcb (text, PaddingMode.PKCS7)
                des.EncryptCbc (text, iv, PaddingMode.PKCS7)
                des.EncryptCfb (text, iv, PaddingMode.None, 8)
                des.EncryptCfb (blocks, iv, PaddingMode.None, 64)
                if keyBytes = 24 then
                    des.EncryptCbc (text, iv, PaddingMode.PKCS7)
            ]
            |> Array.concat

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// What CoreLib's callers cannot see: input short of a block is held back; an update may write over
    /// its own input; and a message that is not a whole number of blocks fails, leaving `*outl` alone.
    [<Test>]
    let ``the entry points answer a hand-rolled P/Invoke as the shim's C and OpenSSL's contract say`` () : unit =
        use aes = Aes.Create ()
        aes.Key <- Array.zeroCreate 16

        // The two blocks of zeros that the guest encrypts.
        let expected =
            aes.EncryptCbc (Array.zeroCreate 32, Array.zeroCreate 16, PaddingMode.None)
            |> Array.map (fun b -> $"0x%02x{b}")
            |> String.concat ", "

        let source =
            handRolled
                $"""
            byte[] expected = new byte[] {{ %s{expected} }};

            if (Update(ctx, null, &length, null, 0) != 1 || length != 0) return 3;
            length = -1;
            if (Update(ctx, null, &length, p, 10) != 1 || length != 0) return 4;
            if (Update(ctx, p + 32, &length, p, 22) != 1 || length != 32) return 5;
            for (int i = 0; i < 32; i++) if (buffer[32 + i] != expected[i]) return 6;
            for (int i = 0; i < 32; i++) if (buffer[i] != 0) return 7;
            length = -1;
            if (Final(ctx, null, &length) != 1 || length != 0) return 8;

            // In place, on a context that has been reset.
            if (Reset(ctx, zero, 16) != 1) return 9;
            if (Update(ctx, p, &length, p, 32) != 1 || length != 32) return 10;
            for (int i = 0; i < 32; i++) if (buffer[i] != expected[i]) return 11;

            if (Update(ctx, null, &length, p, 5) != 1 || length != 0) return 12;
            length = 77;
            if (Final(ctx, p, &length) != 0 || length != 77) return 13;

            // Output as near to the input as it may be: after it, and before it with room for the byte
            // that is held back.
            if (Reset(ctx, zero, 16) != 1) return 14;
            for (int i = 0; i < 64; i++) buffer[i] = 0;
            if (Update(ctx, p, &length, p + 16, 16) != 1 || length != 16) return 15;
            for (int i = 0; i < 16; i++) if (buffer[i] != expected[i]) return 16;
            if (Reset(ctx, zero, 16) != 1) return 17;
            if (Update(ctx, null, &length, zero, 1) != 1 || length != 0) return 18;
            if (Update(ctx, p, &length, p + 17, 16) != 1 || length != 16) return 19;
            for (int i = 0; i < 16; i++) if (buffer[i] != expected[i]) return 20;
            if (Reset(ctx, zero, 16) != 1) return 21;
            if (Update(ctx, null, &length, zero, 15) != 1 || length != 0) return 22;
            if (Update(ctx, p + 33, &length, p + 32, 1) != 1 || length != 16) return 23;
            for (int i = 0; i < 16; i++) if (buffer[33 + i] != expected[i]) return 24;

            // CFB can stop inside a block. It is CoreLib that refuses such a message.
            IntPtr cfb = Create(EvpAes128Cfb128(), zero, 128, zero, 1);
            if (SetPadding(cfb, 0) != 1) return 25;
            if (Update(cfb, p, &length, zero, 5) != 1 || length != 5) return 26;
            if (Final(cfb, null, &length) != 1 || length != 0) return 27;
            Destroy(cfb);

            Destroy(ctx);
            Destroy(IntPtr.Zero);
"""

        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "EvpCipherHandRolled.cs" source

        terminalState.LatchedExitCode |> shouldEqual 0

        OpenSslObjectTable.isLive (EvpCipherCtxHandle 1L) terminalState.EvpCiphers
        |> shouldEqual false

    /// Calls whose answer the shim leaves to OpenSSL or to undefined behaviour, each with what the
    /// refusal must name.
    let private refused : TestCaseData list =
        [
            "OpenSSL's own padding",
            "SetPadding(ctx, 1); Update(ctx, p, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "padding" ]
            "an update after the final",
            "Final(ctx, p, &length); Update(ctx, p, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "finalised" ]
            "a partial overlap", "Update(ctx, p + 1, &length, p, 16);", [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "a partial overlap with too little input for any output",
            "Update(ctx, p + 1, &length, p, 10);",
            [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "output that ends where the input starts, behind held-back input",
            "Update(ctx, null, &length, zero, 1); Update(ctx, p, &length, p + 16, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "an overlap behind held-back input",
            "Update(ctx, p, &length, p, 1); Update(ctx, p, &length, p, 16);",
            [ "CryptoNative_EvpCipherUpdate" ; "overlap" ]
            "a negative length", "Update(ctx, p, &length, p, -1);", [ "CryptoNative_EvpCipherUpdate" ; "inl" ]
            "a key of the wrong length",
            "Create(aes, p, 256, zero, 1);",
            [ "CryptoNative_EvpCipherCreate2" ; "keyLength" ; "hand-rolled" ]
            "a triple DES key of no length",
            "Create(EvpDes3Cbc(), zero, 0, zero, 1);",
            [ "CryptoNative_EvpCipherCreate2" ; "keyLength" ; "3DES" ; "hand-rolled" ]
            "no direction", "Create(aes, zero, 128, zero, -1);", [ "CryptoNative_EvpCipherCreate2" ; "enc" ]
            "a null IV", "Create(aes, zero, 128, null, 1);", [ "CryptoNative_EvpCipherCreate2" ; "iv" ]
            "a reset without an IV", "Reset(ctx, null, 0);", [ "CryptoNative_EvpCipherReset" ; "pIv" ]
            "an EVP_MD as an EVP_CIPHER",
            "Create(EvpSha256(), zero, 128, zero, 1);",
            [ "CryptoNative_EvpCipherCreate2" ; "EVP_MD" ]
            "a null context", "SetPadding(IntPtr.Zero, 0);", [ "CryptoNative_EvpCipherCtxSetPadding" ; "null" ]
            // Handles count up from 1, so this has the bits of the live context.
            "a forged context", "Destroy((IntPtr)1);", [ "CryptoNative_EvpCipherDestroy" ]
            "a destroyed context", "Destroy(ctx); Destroy(ctx);", [ "CryptoNative_EvpCipherDestroy" ; "not live" ]
        ]
        |> List.map (fun (name, call, named) -> TestCaseData(call, named).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what the shim does not define is refused by name`` (call : string) (named : string list) : unit =
        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel "EvpCipherRefused.cs" (handRolled $"            %s{call}\n")
                |> ignore<IlMachineState>
            )

        for text in named do
            exn.Message |> shouldContainText text
