namespace WoofWare.PawPrint.Test

open System
open System.Text
open FSharp.Reflection
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// What a guest is told when OpenSSL fails: the exceptions `System.Security.Cryptography` throws, and the
/// error queue under them. Every expected answer was measured on real .NET 10 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenSslErrors =

    let private everyVersion : OpenSslVersion list =
        [
            OpenSslVersion.V1_1_1w
            OpenSslVersion.V3_0_2
            OpenSslVersion.V3_0_22
            OpenSslVersion.V3_5_10
            OpenSslVersion.V3_6_5
        ]

    [<Test>]
    let ``every error is listed, and no two share a code on one version`` () : unit =
        // Every value of a union whose fields, if it has any, are such unions themselves.
        let rec values (union : Type) : obj list =
            let rec fields (types : Type list) : obj list list =
                match types with
                | [] -> [ [] ]
                | first :: rest -> List.allPairs (values first) (fields rest) |> List.map (fun (x, xs) -> x :: xs)

            [
                for case in FSharpType.GetUnionCases union do
                    for fields in fields [ for field in case.GetFields () -> field.PropertyType ] do
                        FSharpValue.MakeUnion (case, Array.ofList fields)
            ]

        let cases =
            values typeof<OpenSslError> |> List.map unbox<OpenSslError> |> Set.ofList

        Set.ofList OpenSslError.all |> shouldEqual cases
        OpenSslError.all |> List.length |> shouldEqual cases.Count

        for version in everyVersion do
            let reports = OpenSslError.all |> List.choose (OpenSslError.tryReport version)

            reports
            |> List.map (fun report -> report.Code)
            |> List.distinct
            |> List.length
            |> shouldEqual reports.Length

            for report in reports do
                OpenSslError.ofCode version (uint64<uint32> report.Code)
                |> shouldEqual (Some report)

    let private run (version : OpenSslVersion) (name : string) (source : string) : IlMachineState =
        LinuxCoreLibFlavour.runOnLinuxFrameworkWith
            (fun kernel ->
                { kernel with
                    OpenSslVersion = version
                }
            )
            name
            (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
            source

    /// The exceptions, one to a line, as `<call>: <HResult> <message>`.
    let private exceptionSource =
        """
using System;
using System.Security.Cryptography;

public class Program
{
    static void Show(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine(name + ": none");
        }
        catch (CryptographicException e)
        {
            Console.WriteLine(name + ": " + e.HResult.ToString("X8") + " " + e.Message);
        }
    }

    static TripleDES TwoKeys()
    {
        TripleDES des = TripleDES.Create();
        des.Key = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        return des;
    }

    public static int Main(string[] args)
    {
        byte[] block = new byte[8];
        Show("EncryptCbc", () => TwoKeys().EncryptCbc(block, block, PaddingMode.None));
        Show("DecryptCbc", () => TwoKeys().DecryptCbc(block, block, PaddingMode.None));
        Show("EncryptEcb", () => TwoKeys().EncryptEcb(block, PaddingMode.None));
        Show("EncryptCfb", () => TwoKeys().EncryptCfb(block, block, PaddingMode.None));
        foreach (int length in new int[] { 2048, 2049, 32768, 32769 })
        {
            Show("DeriveKey " + length, () => HKDF.DeriveKey(HashAlgorithmName.SHA256, new byte[16], 32, block, new byte[length]));
            Show("Expand " + length, () => HKDF.Expand(HashAlgorithmName.SHA256, new byte[32], 32, new byte[length]));
        }
        Show("null key", () => HKDF.DeriveKey(HashAlgorithmName.SHA256, default(ReadOnlySpan<byte>), new byte[32], block, block));
        // A failure leaves nothing behind for the next call.
        Show("AES", () => { using Aes aes = Aes.Create(); aes.Key = new byte[16]; aes.EncryptEcb(new byte[16], PaddingMode.None); });
        return 0;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``a failure throws the exception real .NET throws`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"OpenSslExceptions%O{version}.cs" exceptionSource

        terminalState.LatchedExitCode |> shouldEqual 0

        let badKey =
            match version with
            | OpenSslVersion.V1_1_1w ->
                "0607A082 error:0607A082:digital envelope routines:EVP_CIPHER_CTX_set_key_length:invalid key length"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "03000082 error:03000082:digital envelope routines::invalid key length"

        // OpenSSL reports no error, and `CryptographicException` then has its own message.
        let unexplained = "80131501 Error occurred during a cryptographic operation."

        let longestInfo =
            match version with
            | OpenSslVersion.V3_0_2 -> 2048
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10 -> 32768
            | OpenSslVersion.V1_1_1w
            | OpenSslVersion.V3_6_5 -> System.Int32.MaxValue

        let nullKey =
            match version with
            | OpenSslVersion.V1_1_1w -> "none"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22 -> unexplained
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "078C0102 error:078C0102:common libcrypto routines::passed a null parameter"

        let expected =
            [
                for call in [ "EncryptCbc" ; "DecryptCbc" ; "EncryptEcb" ; "EncryptCfb" ] do
                    $"%s{call}: %s{badKey}"
                for length in [ 2048 ; 2049 ; 32768 ; 32769 ] do
                    let answer = if length <= longestInfo then "none" else unexplained
                    $"DeriveKey %d{length}: %s{answer}"
                    $"Expand %d{length}: %s{answer}"
                $"null key: %s{nullKey}"
                "AES: none"
            ]

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual expected

    /// `BODY` runs with `p` 64 zero bytes, `des` triple DES in CBC mode, and `hkdf` the `EVP_KDF` for HKDF,
    /// or null where OpenSSL has none.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Threading;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrErrorStringN")] static extern void ErrorString(ulong e, byte* buf, int len);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpDes3Cbc")] static extern IntPtr EvpDes3Cbc();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpCipherCreate2")] static extern IntPtr Create(IntPtr type, byte* key, int keyLength, byte* iv, int enc);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFetch")] static extern IntPtr EvpKdfFetch(byte* algorithm, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfDeriveKey")] static extern int DeriveKey(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* info, int infoLength, byte* destination, int destinationLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfExpand")] static extern int Expand(IntPtr kdf, byte* prk, int prkLength, byte* algorithm, byte* info, int infoLength, byte* destination, int destinationLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfExtract")] static extern int Extract(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* destination, int destinationLength);

    static ulong other;

    // The error, which must not say that an allocation failed, and must be gone once it has been read.
    static ulong Take()
    {
        int allocation = 77;
        ulong error = GetError(&allocation);
        if (allocation != 0) return 1;
        allocation = 77;
        if (GetError(&allocation) != 0 || allocation != 0) return 2;
        return error;
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        int have = 0;
        byte* p = stackalloc byte[64];
        for (int i = 0; i < 64; i++) p[i] = 0;
        fixed (byte* hkdfName = "HKDF\0"u8)
        fixed (byte* sha256 = "SHA256\0"u8)
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the error queue answers a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        let text =
            match version with
            | OpenSslVersion.V1_1_1w ->
                "error:0607A082:digital envelope routines:EVP_CIPHER_CTX_set_key_length:invalid key length"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "error:03000082:digital envelope routines::invalid key length"

        let nullKey =
            match version with
            | OpenSslVersion.V1_1_1w
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22 -> "0"
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "0x078C0102"

        let body =
            """
            // Nothing has failed yet, on this thread or on a new one.
            if (Take() != 0) return 1;
            IntPtr des = EvpDes3Cbc();
            // Address 16 cannot be read. OpenSSL refuses the length before it looks at the key, the IV or the
            // direction.
            if (Create(des, (byte*)16, 128, (byte*)16, 7) != IntPtr.Zero) return 2;
            Thread thread = new Thread(() => { other = Take() + 1; });
            thread.Start();
            thread.Join();
            if (other != 1) return 3;
            ulong error = Take();
            if (error != BADKEY) return 4;

            byte[] text = System.Text.Encoding.ASCII.GetBytes("TEXT\0");
            byte* buffer = stackalloc byte[128];
            // In the least room that will do, which has a byte to spare, and in more. What is spare is left alone.
            foreach (int length in new int[] { text.Length + 1, 128 })
            {
                for (int i = 0; i < 128; i++) buffer[i] = 0xAA;
                ErrorString(error, buffer, length);
                for (int i = 0; i < 128; i++) if (buffer[i] != (i < text.Length ? text[i] : 0xAA)) return 5;
            }

            // The flag is optional, and the last error is the one that is given.
            if (Create(des, p, 128, p, 0) != IntPtr.Zero) return 6;
            if (Create(des, p, 128, p, 1) != IntPtr.Zero) return 7;
            if (GetError(null) != BADKEY) return 8;
            if (Take() != 0) return 9;

            IntPtr hkdf = EvpKdfFetch(hkdfName, &have);
            if (have == 0) return 0;
            if (DeriveKey(hkdf, p, 5, sha256, p, 5, p, 5, p, 0) != 0 || Take() != 0x1C800069) return 10;
            if (Expand(hkdf, p, 32, sha256, p, 5, p, 0) != 0 || Take() != 0x1C800069) return 11;
            if (Extract(hkdf, p, 5, sha256, p, 5, p, 0) != 0 || Take() != 0x1C800069) return 12;
            if (Extract(hkdf, p, 5, sha256, p, 5, p, 31) != 0 || Take() != 0x1C80008B) return 13;
            if (Extract(hkdf, p, 5, sha256, p, 5, p, 33) != 0 || Take() != 0x1C80008B) return 14;
            // More than 255 blocks, which writes nothing.
            if (DeriveKey(hkdf, p, 5, sha256, p, 5, p, 5, p, 255 * 32 + 1) != 0 || Take() != 0) return 15;
            if (Expand(hkdf, p, 32, sha256, p, 5, p, 255 * 32 + 1) != 0 || Take() != 0) return 16;
            if (DeriveKey(hkdf, null, 0, sha256, p, 5, p, 5, p, 0) != 0 || Take() != NULLKEY) return 17;
            if (Expand(hkdf, null, 0, sha256, p, 5, p, 32) != 0 || Take() != NULLKEY) return 18;
            if (Extract(hkdf, null, 0, sha256, p, 5, p, 32) != 0 || Take() != NULLKEY) return 19;
"""

        let source =
            (handRolled body)
                .Replace("BADKEY", "0x" + text.Substring (6, 8))
                .Replace("TEXT", text)
                .Replace ("NULLKEY", nullKey)

        (run version $"OpenSslErrorQueue%O{version}.cs" source).LatchedExitCode
        |> shouldEqual 0

    let private refused : TestCaseData list =
        [
            // PawPrint does not say what a call leaves in the queue unless it has been measured.
            "the error after a call whose effect on the queue is not modelled",
            "Create(EvpDes3Cbc(), p, 192, p, 1); GetError(&have);",
            [ "CryptoNative_ErrGetExceptionError" ; "CryptoNative_EvpCipherCreate2" ]
            "the text of a code PawPrint never gives",
            "ErrorString(0x02000072, p, 64);",
            [ "CryptoNative_ErrErrorStringN" ; "02000072" ]
            // The code of one version on another.
            "the text of another version's code",
            "ErrorString(0x0607A082, p, 64);",
            [ "CryptoNative_ErrErrorStringN" ; "0607A082" ]
            "a code of more than 32 bits",
            "ErrorString(0x103000082, p, 64);",
            [ "CryptoNative_ErrErrorStringN" ; "103000082" ]
            // Exactly the text and its NUL, for which OpenSSL gives a shorter text.
            "a text that only just fits",
            "ErrorString(0x03000082, p, 61);",
            [ "CryptoNative_ErrErrorStringN" ; "len is 61" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what has not been measured is refused by name`` (call : string, expected : string list) : unit =
        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolled call
                |> run OpenSslVersion.V3_5_10 "OpenSslErrorRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
