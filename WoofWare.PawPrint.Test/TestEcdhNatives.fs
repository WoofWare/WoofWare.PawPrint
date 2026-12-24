namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// ECDH through `ECDiffieHellman`, and through the OpenSSL shim's entry point under it. Every expected answer was
/// measured on real .NET 10 and 11 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcdhNatives =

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
        | OpenSslVersion.V1_1_1w -> "1010107D", "elliptic curve routines:ecdh_simple_compute_key:missing private key"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> "0800007D", "elliptic curve routines::missing private key"

    let private source =
        """
using System;
using System.Security.Cryptography;

public class Program
{
    static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    static int Check(ECCurve curve, int bytes, ECCurve otherCurve)
    {
        using ECDiffieHellman alice = ECDiffieHellman.Create(curve);
        using ECDiffieHellman bob = ECDiffieHellman.Create(curve);
        using ECDiffieHellman carol = ECDiffieHellman.Create(curve);
        byte[] secret = alice.DeriveRawSecretAgreement(bob.PublicKey);
        if (secret.Length != bytes || !Same(secret, bob.DeriveRawSecretAgreement(alice.PublicKey))) return 1;
        if (Same(secret, alice.DeriveRawSecretAgreement(carol.PublicKey))) return 2;

        byte[] before = { 1, 2 };
        byte[] after = { 3 };
        byte[] all = new byte[bytes + 3];
        before.CopyTo(all, 0);
        secret.CopyTo(all, 2);
        after.CopyTo(all, bytes + 2);
        byte[] hash = SHA256.HashData(all);
        if (!Same(hash, alice.DeriveKeyFromHash(bob.PublicKey, HashAlgorithmName.SHA256, before, after))) return 3;
        if (!Same(alice.DeriveKeyMaterial(bob.PublicKey), SHA256.HashData(secret))) return 4;
        byte[] key = { 9, 8, 7 };
        if (!Same(HMACSHA256.HashData(key, all), bob.DeriveKeyFromHmac(alice.PublicKey, HashAlgorithmName.SHA256, key, before, after))) return 5;

        using ECDiffieHellman half = ECDiffieHellman.Create();
        half.ImportSubjectPublicKeyInfo(alice.ExportSubjectPublicKeyInfo(), out _);
        if (!Same(secret, bob.DeriveRawSecretAgreement(half.PublicKey))) return 6;
        try
        {
            half.DeriveRawSecretAgreement(bob.PublicKey);
            return 7;
        }
        catch (CryptographicException e)
        {
            Console.WriteLine(e.HResult.ToString("X8") + " " + e.Message);
        }

        using ECDiffieHellman stranger = ECDiffieHellman.Create(otherCurve);
        try
        {
            alice.DeriveRawSecretAgreement(stranger.PublicKey);
            return 8;
        }
        catch (ArgumentException e)
        {
            if (e.ParamName != "otherPartyPublicKey") return 9;
        }
        return 0;
    }

    public static int Main(string[] args)
    {
        // The first of NIST's P-256 vectors for this (KAS_ECC_CDH_PrimitiveTest).
        using (ECDiffieHellman ours = ECDiffieHellman.Create())
        using (ECDiffieHellman theirs = ECDiffieHellman.Create())
        {
            ours.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = Convert.FromHexString("7D7DC5F71EB29DDAF80D6214632EEAE03D9058AF1FB6D22ED80BADB62BC1A534"),
            });
            theirs.ImportParameters(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Convert.FromHexString("700C48F77F56584C5CC632CA65640DB91B6BACCE3A4DF6B42CE7CC838833D287"),
                    Y = Convert.FromHexString("DB71E509E3FD9B060DDB20BA5C51DCC5948D46FBF640DFE0441782CAB85FA4AC"),
                },
            });
            byte[] secret = Convert.FromHexString("46FC62106420FF012E54A434FBDD2D25CCC5852060561E68040DD7778997BD7B");
            if (!Same(secret, ours.DeriveRawSecretAgreement(theirs.PublicKey))) return 100;
        }

        int result = Check(ECCurve.NamedCurves.nistP256, 32, ECCurve.NamedCurves.nistP384);
        if (result != 0) return result;
        result = Check(ECCurve.NamedCurves.nistP384, 48, ECCurve.NamedCurves.nistP521);
        if (result != 0) return 20 + result;
        result = Check(ECCurve.NamedCurves.nistP521, 66, ECCurve.NamedCurves.nistP256);
        return result == 0 ? 0 : 40 + result;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``both sides agree, and a public key throws what real .NET throws`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"Ecdh%O{version}.cs" source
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

    /// `BODY` runs with `key` a P-256 key, `pub` its public half, `other` a P-384 key, and `p` 200 bytes.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyDeriveSecretAgreement")] static extern int Derive(IntPtr pkey, IntPtr extraHandle, IntPtr peerKey, byte* secret, uint secretLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyCreate")] static extern IntPtr CreatePkey();
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaGenerateKey")] static extern IntPtr GenerateRsa(int bits);

    public static int Main(string[] args)
    {
        using ECDiffieHellmanOpenSsl owner = new ECDiffieHellmanOpenSsl(ECCurve.NamedCurves.nistP256);
        using ECDiffieHellmanOpenSsl half = new ECDiffieHellmanOpenSsl();
        half.ImportParameters(owner.ExportParameters(false));
        using ECDiffieHellmanOpenSsl stranger = new ECDiffieHellmanOpenSsl(ECCurve.NamedCurves.nistP384);
        using SafeEvpPKeyHandle keyHandle = owner.DuplicateKeyHandle();
        using SafeEvpPKeyHandle pubHandle = half.DuplicateKeyHandle();
        using SafeEvpPKeyHandle otherHandle = stranger.DuplicateKeyHandle();
        IntPtr key = keyHandle.DangerousGetHandle();
        IntPtr pub = pubHandle.DangerousGetHandle();
        IntPtr other = otherHandle.DangerousGetHandle();
        byte* p = stackalloc byte[200];
        for (int i = 0; i < 200; i++) p[i] = 0xAA;
        // Writing here would end the process.
        byte* unwritable = (byte*)16;
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry point answers a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        let differentCurves =
            match version with
            | OpenSslVersion.V1_1_1w -> "0x0609B099"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "0x1C8000CB"

        let body =
            """
            // The curves come first, and then the private number.
            if (Derive(pub, IntPtr.Zero, other, unwritable, 32) != 0 || GetError(null) != CURVES) return 1;
            if (Derive(key, IntPtr.Zero, other, unwritable, 1) != 0 || GetError(null) != CURVES) return 2;
            if (Derive(pub, IntPtr.Zero, pub, unwritable, 32) != 0 || GetError(null) != NOPRIVATE) return 3;

            // What the C screens leaves the error queue as it was.
            Derive(pub, IntPtr.Zero, pub, p, 32);
            if (Derive(IntPtr.Zero, IntPtr.Zero, pub, p, 32) != 0 || Derive(key, IntPtr.Zero, IntPtr.Zero, p, 32) != 0) return 4;
            if (Derive(key, IntPtr.Zero, pub, null, 32) != 0 || Derive(key, IntPtr.Zero, pub, unwritable, 0) != 0) return 5;
            // It does not look at the rest then, which here is not a key.
            IntPtr junk = (IntPtr)16;
            if (Derive(junk, junk, IntPtr.Zero, p, 32) != 0 || Derive(IntPtr.Zero, junk, junk, p, 32) != 0) return 10;
            if (Derive(junk, junk, junk, null, 32) != 0 || Derive(junk, junk, junk, p, 0) != 0) return 11;
            if (GetError(null) != NOPRIVATE || p[0] != 0xAA) return 6;

            // There is as much of the secret as there is room for. The peer's private number makes no difference.
            Derive(pub, IntPtr.Zero, pub, p, 32);
            if (Derive(key, IntPtr.Zero, pub, p, LONGEST) != 32 || p[32] != 0xAA || GetError(null) != 0) return 7;
            if (Derive(key, IntPtr.Zero, key, p + 50, 7) != 7 || p[57] != 0xAA) return 8;
            for (int i = 0; i < 7; i++) if (p[i] != p[50 + i]) return 9;
"""
                .Replace("CURVES", differentCurves)
                .Replace(
                    "LONGEST",
                    (if version = OpenSslVersion.V1_1_1w then
                         "int.MaxValue"
                     else
                         "uint.MaxValue")
                )
                .Replace ("NOPRIVATE", "0x" + fst (noPrivateKey version))

        let terminalState = run version $"EcdhHandRolled%O{version}.cs" (handRolled body)
        terminalState.LatchedExitCode |> shouldEqual 0

    let private refused : TestCaseData list =
        [
            "an RSA key", "Derive(GenerateRsa(512), IntPtr.Zero, pub, p, 32);", [ "pkey is an RSA key" ]
            "an RSA peer", "Derive(key, IntPtr.Zero, GenerateRsa(512), p, 32);", [ "peerKey is an RSA key" ]
            "an empty EVP_PKEY", "Derive(CreatePkey(), IntPtr.Zero, pub, p, 32);", [ "not been given a key" ]
            "an extra handle", "Derive(key, key, pub, p, 32);", [ "extraHandle is" ]
        ]
        |> List.map (fun (name, call, expected) ->
            TestCaseData(call, "CryptoNative_EvpPKeyDeriveSecretAgreement" :: expected).SetArgDisplayNames name
        )

    [<Test>]
    let ``a length that OpenSSL 1.1.1 fails on is refused there`` () : unit =
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolled "Derive(key, IntPtr.Zero, pub, p, 0x80000000);"
                |> run OpenSslVersion.V1_1_1w "EcdhLongBuffer.cs"
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_EvpPKeyDeriveSecretAgreement"
        exn.Message |> shouldContainText "secretLength is 2147483648"

    [<TestCaseSource(nameof refused)>]
    let ``what is not modelled is refused by name`` (call : string, expected : string list) : unit =
        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolled call
                |> run OpenSslVersion.V3_5_10 "EcdhRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
