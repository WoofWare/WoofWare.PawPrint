namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// ECDSA through `ECDsa`, and through the OpenSSL shim's entry points under it. Every expected answer was measured on
/// real .NET 10 and 11 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcdsaNatives =

    let private everyVersion : OpenSslVersion list =
        [
            OpenSslVersion.V1_1_1w
            OpenSslVersion.V3_0_2
            OpenSslVersion.V3_0_22
            OpenSslVersion.V3_5_10
            OpenSslVersion.V3_6_5
        ]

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

    /// The code of OpenSSL's error for a key without a private number, and its text without the code.
    let private noPrivateKey (version : OpenSslVersion) : string * string =
        match version with
        | OpenSslVersion.V1_1_1w -> "100F907D", "elliptic curve routines:ossl_ecdsa_sign_sig:missing private key"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 -> "0800007D", "elliptic curve routines::missing private key"
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> "030000EA", "digital envelope routines::provider signature failure"

    let private source =
        """
using System;
using System.Security.Cryptography;
using System.Text;

public class Program
{
    static int Check(ECCurve curve, HashAlgorithmName hash, int bytes, int longest)
    {
        byte[] data = { 1, 2, 3 };
        byte[] other = { 1, 2, 4 };
        using ECDsa key = ECDsa.Create(curve);
        using ECDsa pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);

        byte[] first = key.SignData(data, hash);
        byte[] second = key.SignData(data, hash);
        if (first.Length != 2 * bytes || second.Length != 2 * bytes) return 1;
        // The nonce is random.
        if (first.AsSpan().SequenceEqual(second)) return 2;
        if (!pub.VerifyData(data, first, hash) || !key.VerifyData(data, second, hash)) return 3;
        if (pub.VerifyData(other, first, hash)) return 4;

        byte[] der = key.SignData(data, hash, DSASignatureFormat.Rfc3279DerSequence);
        if (der.Length > longest || !pub.VerifyData(data, der, hash, DSASignatureFormat.Rfc3279DerSequence)) return 5;
        if (pub.VerifyData(data, der, hash) || pub.VerifyData(data, first, hash, DSASignatureFormat.Rfc3279DerSequence)) return 6;
        first[2 * bytes - 1] ^= 1;
        if (pub.VerifyData(data, first, hash)) return 7;
        if (pub.VerifyData(data, new byte[2 * bytes], hash)) return 8;

        // Of a hash that is longer than the curve's numbers, and of one that is shorter.
        foreach (int length in new[] { 20, 100 })
        {
            byte[] digest = new byte[length];
            digest[0] = 7;
            if (!pub.VerifyHash(digest, key.SignHash(digest))) return 9;
        }

        // By another key.
        using ECDsa stranger = ECDsa.Create(curve);
        if (stranger.VerifyData(data, second, hash)) return 10;

        try
        {
            pub.SignData(data, hash);
            return 11;
        }
        catch (CryptographicException e)
        {
            Console.WriteLine(e.HResult.ToString("X8") + " " + e.Message);
        }
        return 0;
    }

    public static int Main(string[] args)
    {
        // RFC 6979, A.2.5: "sample" with SHA-256.
        using (ECDsa key = ECDsa.Create())
        {
            key.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Convert.FromHexString("60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6"),
                    Y = Convert.FromHexString("7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299"),
                },
            });
            byte[] signature = Convert.FromHexString("EFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716F7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8");
            if (!key.VerifyData(Encoding.ASCII.GetBytes("sample"), signature, HashAlgorithmName.SHA256)) return 100;
            if (key.VerifyData(Encoding.ASCII.GetBytes("Sample"), signature, HashAlgorithmName.SHA256)) return 101;
        }

        int result = Check(ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256, 32, 72);
        if (result != 0) return result;
        result = Check(ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384, 48, 104);
        if (result != 0) return 20 + result;
        result = Check(ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512, 66, 139);
        return result == 0 ? 0 : 40 + result;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``signatures verify, and a public key throws what real .NET throws`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"Ecdsa%O{version}.cs" source
        terminalState.LatchedExitCode |> shouldEqual 0
        let code, text = noPrivateKey version

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual (List.replicate 3 $"%s{code} error:%s{code}:%s{text}")

    [<Test>]
    let ``runs that differ only in what they sign use different nonces`` () : unit =
        // Two signatures with one nonce give away the private number, and a guest may have imported a real one.
        let signatureOf (first : byte) : string =
            let source =
                """
using System;
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args)
    {
        using ECDsa key = ECDsa.Create();
        byte[] d = new byte[32];
        d[31] = 5;
        key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d });
        byte[] hash = new byte[32];
        hash[0] = FIRST;
        Console.WriteLine(Convert.ToHexString(key.SignHash(hash)));
        return 0;
    }
}
"""
                    .Replace ("FIRST", string<byte> first)

            let terminalState = run OpenSslVersion.V3_5_10 "EcdsaNonce.cs" source
            terminalState.LatchedExitCode |> shouldEqual 0

            (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
             |> Seq.toArray
             |> Encoding.UTF8.GetString)
                .Trim ()

        let one = signatureOf 1uy
        signatureOf 1uy |> shouldEqual one
        // The first half is R, which the nonce alone decides.
        (signatureOf 2uy).Substring (0, 64) |> shouldNotEqual (one.Substring (0, 64))

    /// `BODY` runs with `key` a P-256 key, `pub` its public half, and `p` 200 bytes.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcDsaSignHash")] static extern int Sign(IntPtr pkey, IntPtr extraHandle, byte* hash, int hashLen, byte* destination, int destinationLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcDsaVerifyHash")] static extern int Verify(IntPtr pkey, IntPtr extraHandle, byte* hash, int hashLen, byte* signature, int signatureLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyCreate")] static extern IntPtr CreatePkey();
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaGenerateKey")] static extern IntPtr GenerateRsa(int bits);

    public static int Main(string[] args)
    {
        using ECDsaOpenSsl owner = new ECDsaOpenSsl(ECCurve.NamedCurves.nistP256);
        using ECDsaOpenSsl half = new ECDsaOpenSsl();
        half.ImportParameters(owner.ExportParameters(false));
        using SafeEvpPKeyHandle keyHandle = owner.DuplicateKeyHandle();
        using SafeEvpPKeyHandle pubHandle = half.DuplicateKeyHandle();
        IntPtr key = keyHandle.DangerousGetHandle();
        IntPtr pub = pubHandle.DangerousGetHandle();
        byte* p = stackalloc byte[200];
        byte* hash = stackalloc byte[32];
        for (int i = 0; i < 200; i++) p[i] = 0xAA;
        for (int i = 0; i < 32; i++) hash[i] = (byte)i;
        // Reading here would end the process.
        byte* unreadable = (byte*)16;
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry points answer a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        let tooShort =
            match version with
            | OpenSslVersion.V1_1_1w -> "0x100DA064"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22 -> "0"
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "0x030000EA"

        let body =
            """
            // Room for the longest signature is wanted, whatever the key and the hash.
            if (Sign(pub, IntPtr.Zero, unreadable, 32, p, 71) != -1 || GetError(null) != TOOSHORT || p[0] != 0xAA) return 1;
            if (Sign(key, IntPtr.Zero, unreadable, 32, p, 0) != -1 || GetError(null) != TOOSHORT) return 2;
            // Then a private number, and only then the hash.
            if (Sign(pub, IntPtr.Zero, unreadable, 32, p, 72) != -1 || GetError(null) != NOPRIVATE || p[0] != 0xAA) return 3;
            // With no destination it says how much room there must be, and the queue is empty.
            Sign(pub, IntPtr.Zero, hash, 32, p, 72);
            if (Sign(key, IntPtr.Zero, unreadable, 32, null, 0) != 72 || GetError(null) != 0) return 4;
            if (Sign(pub, IntPtr.Zero, null, 0, null, 200) != 72) return 5;

            Sign(pub, IntPtr.Zero, hash, 32, p, 72);
            int length = Sign(key, IntPtr.Zero, hash, 32, p, 200);
            if (length < 60 || length > 72 || GetError(null) != 0 || p[0] != 0x30 || p[1] != length - 2 || p[length] != 0xAA) return 6;
            Sign(pub, IntPtr.Zero, hash, 32, p + 80, 72);
            if (Verify(pub, IntPtr.Zero, hash, 32, p, length) != 1 || GetError(null) != 0) return 7;
            if (Verify(key, IntPtr.Zero, hash, 32, p, length) != 1 || Verify(pub, IntPtr.Zero, hash, 31, p, length) != 0) return 8;

            // The hash is not read unless there are two numbers in range.
            if (Verify(pub, IntPtr.Zero, unreadable, 32, p, length - 1) != 0 || Verify(pub, IntPtr.Zero, unreadable, 32, p, length + 1) != 0) return 9;
            if (Verify(pub, IntPtr.Zero, unreadable, 32, unreadable, 0) != 0 || Verify(pub, IntPtr.Zero, unreadable, 32, null, 0) != 0) return 10;
            byte* zeros = stackalloc byte[] { 0x30, 6, 2, 1, 0, 2, 1, 0 };
            if (Verify(pub, IntPtr.Zero, unreadable, 32, zeros, 8) != 0) return 11;

            // No hash at all is a hash of 0, as is one byte of 0. The hash and the signature may share a buffer.
            length = Sign(key, IntPtr.Zero, null, 0, p, 72);
            byte zero = 0;
            if (length <= 0 || Verify(pub, IntPtr.Zero, unreadable, 0, p, length) != 1 || Verify(pub, IntPtr.Zero, &zero, 1, p, length) != 1) return 12;
            for (int i = 0; i < 32; i++) p[i] = hash[i];
            length = Sign(key, IntPtr.Zero, p, 32, p, 72);
            if (Verify(pub, IntPtr.Zero, hash, 32, p, length) != 1) return 13;

            // A signature is not read past its own end, and nor is a hash past the bits that count.
            byte* exact = stackalloc byte[length];
            for (int i = 0; i < length; i++) exact[i] = p[i];
            if (Verify(pub, IntPtr.Zero, hash, 64, exact, length) != 1) return 14;
            if (Verify(pub, IntPtr.Zero, hash, 32, exact, length + 1) != 0 || Verify(pub, IntPtr.Zero, hash, 32, exact, int.MaxValue) != 0) return 15;
            // If it says that it is longer than it is said to be, only that much is read.
            byte* header = stackalloc byte[] { 0x30, 0x7F };
            if (Verify(pub, IntPtr.Zero, unreadable, 32, header, 2) != 0 || Verify(pub, IntPtr.Zero, unreadable, 32, header, 128) != 0) return 16;
            byte* longHeader = stackalloc byte[] { 0x30, 0x82, 1, 0 };
            if (Verify(pub, IntPtr.Zero, unreadable, 32, longHeader, 259) != 0 || Verify(pub, IntPtr.Zero, unreadable, 32, longHeader, 4) != 0) return 17;
"""
                .Replace("TOOSHORT", tooShort)
                .Replace ("NOPRIVATE", "0x" + fst (noPrivateKey version))

        let terminalState = run version $"EcdsaHandRolled%O{version}.cs" (handRolled body)
        terminalState.LatchedExitCode |> shouldEqual 0

    let private refused : TestCaseData list =
        [
            "a null key", "Sign(IntPtr.Zero, IntPtr.Zero, hash, 32, p, 72);", [ "CryptoNative_EcDsaSignHash" ; "null" ]
            "an RSA key",
            "Verify(GenerateRsa(512), IntPtr.Zero, hash, 32, p, 72);",
            [ "CryptoNative_EcDsaVerifyHash" ; "RSA key" ]
            "an empty EVP_PKEY",
            "Sign(CreatePkey(), IntPtr.Zero, hash, 32, p, 72);",
            [ "CryptoNative_EcDsaSignHash" ; "not been given a key" ]
            "an extra handle", "Sign(key, key, hash, 32, p, 72);", [ "extraHandle is" ]
            "a negative hash length", "Sign(key, IntPtr.Zero, hash, -1, p, 72);", [ "hashLen is -1" ]
            "a negative destination length",
            "Sign(key, IntPtr.Zero, hash, 32, p, -1);",
            [ "CryptoNative_EcDsaSignHash" ; "is -1" ]
            "a null hash with a length",
            "Sign(key, IntPtr.Zero, null, 32, p, 72);",
            [ "CryptoNative_EcDsaSignHash" ; "hash" ]
            "a signature that ends too soon",
            "byte* exact = stackalloc byte[] { 0x30, 6, 2, 1, 1, 2, 1 }; Verify(pub, IntPtr.Zero, hash, 32, exact, 8);",
            [ "CryptoNative_EcDsaVerifyHash" ; "leaves the storage" ]
            "a long signature that ends too soon",
            "byte* exact = stackalloc byte[] { 0x30, 0x82, 1, 0 }; Verify(pub, IntPtr.Zero, hash, 32, exact, 260);",
            [ "CryptoNative_EcDsaVerifyHash" ]
            "a signature with nothing there",
            "Verify(pub, IntPtr.Zero, hash, 32, p + 200, int.MaxValue);",
            [ "CryptoNative_EcDsaVerifyHash" ]
            "the error after a signature that is not one",
            "Verify(pub, IntPtr.Zero, hash, 32, p, 72); GetError(null);",
            [ "CryptoNative_ErrGetExceptionError" ; "CryptoNative_EcDsaVerifyHash" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``what is not modelled is refused by name`` (call : string, expected : string list) : unit =
        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolled call
                |> run OpenSslVersion.V3_5_10 "EcdsaRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
