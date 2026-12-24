namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA keys through `RSA`, and through the OpenSSL shim's `EVP_PKEY` entry points under it. Every expected
/// answer was measured on real .NET 10 and 11 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaKeyNatives =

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

    /// A PKCS#8 of 512 bits.
    let private goodKey =
        "30820155020100300D06092A864886F70D01010105000482013F3082013B020100024100C535495EDD543468B89D3A9C690674619AAA5D35C9D0382368BFB2F32CD2491282632D2AAD356CF3A8B602F8EA6F74640AA0C2D53EE40997CF9AFCE1142427E302030100010240514961184AA7AA409E1424F412B057E9616CA6A604AD206EABFF145E7AD3A4CD5400569B71D64060DC3BC5A2055D73E3D8E3A177BE680F49BEBB18C16A9D7885022100F378F2D1D2D3F71D999B609DA2471CBFB1CDD485F901B126A1B8CC37E74A8C85022100CF5AF043C359B12B436A16A702B2B34C56AB0F1134CCA92D2409E977788D23470220449ED7192A2991A16714B2C35AE45E06ED2F0CF2017F679572C929CDABC3881D022100CDA65D807770AF3C3F422A713D45CA79BDC32DD05CD3563E44EDE7B4EBC4DEE5022100A02184D91CE3EFD91B395C0EEEA3E11CEED4CAF054EECE95142371C7F6F499DF"

    /// What OpenSSL 1.1.1 writes as the PKCS#8 of the key's public half: the versions, the modulus and the
    /// public exponent.
    let private halfAsPkcs8 =
        "3061020100300D06092A864886F70D0101010500044D304B020100024100C535495EDD543468B89D3A9C690674619AAA5D35C9D0382368BFB2F32CD2491282632D2AAD356CF3A8B602F8EA6F74640AA0C2D53EE40997CF9AFCE1142427E30203010001"

    /// Prints a line for each damaged key, as `<what>: <HResult> <message>`, and fails if a good key does not
    /// come back as it went in.
    let private importSource =
        """
using System;
using System.Security.Cryptography;

public class Program
{
    static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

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

    delegate void Damage(ref RSAParameters parameters);

    static void ShowDamaged(string name, RSA rsa, Damage damage)
    {
        RSAParameters parameters = rsa.ExportParameters(true);
        damage(ref parameters);
        Show(name, () => { using RSA other = RSA.Create(); other.ImportParameters(parameters); });
    }

    public static int Main(string[] args)
    {
        byte[] pkcs8 = Convert.FromHexString("GOOD");
        using RSA rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(pkcs8, out int read);
        if (read != pkcs8.Length || rsa.KeySize != 512) return 1;
        if (!Same(rsa.ExportPkcs8PrivateKey(), pkcs8)) return 2;

        RSAParameters whole = rsa.ExportParameters(true);
        using RSA again = RSA.Create();
        again.ImportParameters(whole);
        if (!Same(again.ExportPkcs8PrivateKey(), pkcs8)) return 3;
        byte[] rsaPrivate = rsa.ExportRSAPrivateKey();
        again.ImportRSAPrivateKey(rsaPrivate, out read);
        if (read != rsaPrivate.Length || !Same(again.ExportPkcs8PrivateKey(), pkcs8)) return 4;

        byte[] spki = rsa.ExportSubjectPublicKeyInfo();
        using RSA pub = RSA.Create();
        pub.ImportSubjectPublicKeyInfo(spki, out read);
        if (read != spki.Length || pub.KeySize != 512 || !Same(pub.ExportSubjectPublicKeyInfo(), spki)) return 5;
        RSAParameters half = pub.ExportParameters(false);
        if (!Same(half.Modulus, whole.Modulus) || !Same(half.Exponent, whole.Exponent) || half.D != null) return 6;
        byte[] rsaPublic = pub.ExportRSAPublicKey();
        again.ImportRSAPublicKey(rsaPublic, out read);
        if (read != rsaPublic.Length || !Same(again.ExportSubjectPublicKeyInfo(), spki)) return 7;

        // A second handle outlives the first.
        SafeEvpPKeyHandle handle;
        using (RSAOpenSsl first = new RSAOpenSsl(whole)) handle = first.DuplicateKeyHandle();
        using (RSAOpenSsl second = new RSAOpenSsl(handle))
        {
            handle.Dispose();
            if (second.KeySize != 512 || !Same(second.ExportPkcs8PrivateKey(), pkcs8)) return 8;
        }

        Show("private half of a public key", () => pub.ExportPkcs8PrivateKey());
        ShowDamaged("n", rsa, (ref RSAParameters p) => p.Modulus[63] ^= 2);
        ShowDamaged("n of 0", rsa, (ref RSAParameters p) => p.Modulus = new byte[64]);
        ShowDamaged("n of 16392 bits", rsa, (ref RSAParameters p) => { p.Modulus = new byte[2049]; p.Modulus[0] = 128; });
        ShowDamaged("e", rsa, (ref RSAParameters p) => p.Exponent = new byte[] { 3 });
        ShowDamaged("e of 1", rsa, (ref RSAParameters p) => p.Exponent = new byte[] { 1 });
        ShowDamaged("d", rsa, (ref RSAParameters p) => p.D[63] ^= 2);
        ShowDamaged("d above n", rsa, (ref RSAParameters p) => p.D[0] = 255);
        ShowDamaged("p", rsa, (ref RSAParameters p) => p.P[31] ^= 2);
        ShowDamaged("dp", rsa, (ref RSAParameters p) => p.DP[31] ^= 2);
        ShowDamaged("dq", rsa, (ref RSAParameters p) => p.DQ[31] ^= 2);
        ShowDamaged("inverse", rsa, (ref RSAParameters p) => p.InverseQ[31] ^= 2);
        ShowDamaged("p and q of 5", rsa, (ref RSAParameters p) =>
        {
            p.Modulus = new byte[] { 25 };
            p.Exponent = new byte[] { 3 };
            p.D = new byte[] { 3 };
            p.P = p.Q = new byte[] { 5 };
            p.DP = p.DQ = new byte[] { 3 };
            p.InverseQ = new byte[] { 0 };
        });
        ShowDamaged("p of 1", rsa, (ref RSAParameters p) =>
        {
            p.Modulus = p.Q = new byte[] { 7 };
            p.Exponent = p.D = p.DQ = new byte[] { 5 };
            p.P = new byte[] { 1 };
            p.DP = p.InverseQ = new byte[] { 0 };
        });
        Show("public e of 2", () => { using RSA other = RSA.Create(); other.ImportParameters(new RSAParameters { Modulus = half.Modulus, Exponent = new byte[] { 2 } }); });
        return 0;
    }
}
"""
            .Replace ("GOOD", goodKey)

    [<TestCaseSource(nameof everyVersion)>]
    let ``keys go in and out, and a damaged one throws what real .NET throws`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"RsaKeyImport%O{version}.cs" importSource
        terminalState.LatchedExitCode |> shouldEqual 0

        // The code and the text without it, on 1.1.1 and on 3.
        let rsa (reason : string) (text : string) : (string * string) * (string * string) =
            ($"040000%s{reason}", $"rsa routines:rsa routines:%s{text}"),
            ($"020000%s{reason}", $"rsa routines::%s{text}")

        let decodeError =
            ("06000072", "digital envelope routines:digital envelope routines:decode error"),
            ("03000072", "digital envelope routines::decode error")

        let expected =
            [
                "n", rsa "7F" "n does not equal p q"
                "n of 0", decodeError
                "n of 16392 bits", rsa "69" "modulus too large"
                "e", rsa "7B" "d e not congruent to 1"
                "e of 1", rsa "65" "bad e value"
                "d", rsa "7B" "d e not congruent to 1"
                "d above n", decodeError
                "p", rsa "7F" "n does not equal p q"
                "dp", rsa "7C" "dmp1 not congruent to d"
                "dq", rsa "7D" "dmq1 not congruent to d"
                "inverse", rsa "7E" "iqmp not inverse of q"
                "p and q of 5",
                (("0306E06C", "bignum routines:BN_mod_inverse:no inverse"), ("0180006C", "bignum routines::no inverse"))
                "p of 1",
                (("0306B067", "bignum routines:BN_div:div by zero"), ("01800067", "bignum routines::div by zero"))
                "public e of 2", rsa "65" "bad e value"
            ]
            |> List.map (fun (name, (old, current)) ->
                let code, text =
                    match version with
                    | OpenSslVersion.V1_1_1w -> old
                    | OpenSslVersion.V3_0_2
                    | OpenSslVersion.V3_0_22
                    | OpenSslVersion.V3_5_10
                    | OpenSslVersion.V3_6_5 -> current

                $"%s{name}: %s{code} error:%s{code}:%s{text}"
            )

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual (
            "private half of a public key: 80131501 Object contains only the public half of a key pair. A private key must also be provided."
            :: expected
        )

    /// `BODY` runs with `key` the good key, `half` its public half, and `p` 1024 bytes.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_DecodeSubjectPublicKeyInfo")] static extern IntPtr DecodePublic(byte* buf, int len, int algId);
    [DllImport(Lib, EntryPoint = "CryptoNative_DecodePkcs8PrivateKey")] static extern IntPtr DecodePrivate(byte* buf, int len, int algId);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetPkcs8PrivateKeySize")] static extern int PrivateSize(IntPtr pkey, int* size);
    [DllImport(Lib, EntryPoint = "CryptoNative_EncodePkcs8PrivateKey")] static extern int EncodePrivate(IntPtr pkey, byte* buf);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetSubjectPublicKeyInfoSize")] static extern int PublicSize(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EncodeSubjectPublicKeyInfo")] static extern int EncodePublic(IntPtr pkey, byte* buf);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyBits")] static extern int Bits(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyType")] static extern int Type(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_UpRefEvpPkey")] static extern int UpRef(IntPtr pkey, IntPtr extraHandle);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyDestroy")] static extern void Destroy(IntPtr pkey, IntPtr extraHandle);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_UpRefEvpPkey")] static extern int UpRefAlone(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyDestroy")] static extern void DestroyAlone(IntPtr pkey);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte[] der = Convert.FromHexString("GOOD");
        byte* p = stackalloc byte[1024];
        for (int i = 0; i < 1024; i++) p[i] = 0xAA;
        int size = -7;
        fixed (byte* d = der)
        {
            IntPtr key = DecodePrivate(d, der.Length, 6);
            int length = EncodePublic(key, p);
            IntPtr half = DecodePublic(p, length, 6);
            BODY
        }
        return 0;
    }
}
"""
            .Replace("BODY", body)
            .Replace ("GOOD", goodKey)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry points answer a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        let halfAsPrivate =
            match version with
            | OpenSslVersion.V1_1_1w ->
                """
            if (PrivateSize(half, &size) != 1 || size != 99 || EncodePrivate(half, p) != 99) return 20;
            byte[] halfDer = Convert.FromHexString("HALF");
            for (int i = 0; i < 1024; i++) if (p[i] != (i < 99 ? halfDer[i] : 0xAA)) return 21;
"""
                    .Replace ("HALF", halfAsPkcs8)
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                "if (PrivateSize(half, &size) != -2 || size != 0 || GetError(null) != 0) return 20;"

        let body =
            """
            if (key == IntPtr.Zero || half == IntPtr.Zero || key == half) return 1;
            if (length != 94 || PublicSize(key) != 94 || PublicSize(half) != 94) return 2;
            for (int i = length; i < 1024; i++) if (p[i] != 0xAA) return 3;
            if (Bits(key) != 512 || Bits(half) != 512) return 4;
            if (Type(key) != 6 || Type(half) != 6) return 5;
            if (PrivateSize(key, &size) != 1 || size != der.Length) return 6;
            if (EncodePrivate(key, p) != der.Length) return 7;
            for (int i = 0; i < 1024; i++) if (p[i] != (i < der.Length ? der[i] : 0xAA)) return 8;
            for (int i = 0; i < 1024; i++) p[i] = 0xAA;
            HALFASPRIVATE

            // Gone only when it has been freed as often as it was referenced.
            if (UpRef(key, IntPtr.Zero) != 1 || UpRef(key, IntPtr.Zero) != 1) return 9;
            Destroy(key, IntPtr.Zero);
            Destroy(key, IntPtr.Zero);
            if (Bits(key) != 512) return 10;
            Destroy(key, IntPtr.Zero);
            Destroy(half, IntPtr.Zero);
            Destroy(IntPtr.Zero, IntPtr.Zero);
            if (UpRef(IntPtr.Zero, IntPtr.Zero) != 0) return 11;
"""
                .Replace ("HALFASPRIVATE", halfAsPrivate)

        let terminalState = run version $"RsaKeyHandRolled%O{version}.cs" (handRolled body)

        terminalState.LatchedExitCode |> shouldEqual 0

        for handle in [ 1L ; 2L ] do
            OpenSslObjectTable.isLive (EvpPkeyHandle handle) terminalState.EvpPkeys
            |> shouldEqual false

    let private refused : TestCaseData list =
        [
            "a key that has been freed",
            "Destroy(key, IntPtr.Zero); Bits(key);",
            [ "CryptoNative_EvpPKeyBits" ; "EVP_PKEY #1" ; "not live" ]
            "a key freed twice",
            "Destroy(key, IntPtr.Zero); Destroy(key, IntPtr.Zero);",
            [ "CryptoNative_EvpPkeyDestroy" ; "not live" ]
            "a null key", "Bits(IntPtr.Zero);", [ "CryptoNative_EvpPKeyBits" ; "null" ]
            "an EVP_MD as a key", "Type(EvpSha256());", [ "CryptoNative_EvpPKeyType" ; "EVP_MD" ]
            // Handles count up from 1, so this has the bits of the live key.
            "a forged key", "Bits((IntPtr)1);", [ "CryptoNative_EvpPKeyBits" ]
            "a key from a provider", "UpRef(key, EvpSha256());", [ "CryptoNative_UpRefEvpPkey" ; "extraHandle" ]
            "another algorithm", "DecodePrivate(d, der.Length, 408);", [ "CryptoNative_DecodePkcs8PrivateKey" ; "408" ]
            "a byte too many",
            "for (int i = 0; i < der.Length; i++) p[i] = der[i]; DecodePrivate(p, der.Length + 1, 6);",
            [ "CryptoNative_DecodePkcs8PrivateKey" ; "PKCS#8" ]
            "a private key as a public one",
            "DecodePublic(d, der.Length, 6);",
            [ "CryptoNative_DecodeSubjectPublicKeyInfo" ; "SubjectPublicKeyInfo" ]
            "no bytes", "DecodePublic(d, 0, 6);", [ "CryptoNative_DecodeSubjectPublicKeyInfo" ]
            "a negative length", "DecodePublic(d, -1, 6);", [ "CryptoNative_DecodeSubjectPublicKeyInfo" ; "len" ]
            "the private half of a public key",
            "EncodePrivate(half, p);",
            [ "CryptoNative_EncodePkcs8PrivateKey" ; "no private half" ]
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
                |> run OpenSslVersion.V3_5_10 "RsaKeyRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected

    /// .NET 11's shim does without the second argument, and .NET 10's would read a register that was never
    /// set for it.
    [<TestCase "UpRefAlone">]
    [<TestCase "DestroyAlone">]
    let ``only .NET 11 counts references without an extra handle`` (import : string) : unit =
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let run () : IlMachineState =
            handRolled $"%s{import}(key);"
            |> run OpenSslVersion.V3_5_10 "RsaKeyExtraHandle.cs"

        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net10 ->
            let exn = Assert.Catch (fun () -> run () |> ignore<IlMachineState>)
            exn.Message |> shouldContainText import
            exn.Message |> shouldContainText "or on .NET 11"
        | EmulatedRuntime.Net11 -> (run ()).LatchedExitCode |> shouldEqual 0
