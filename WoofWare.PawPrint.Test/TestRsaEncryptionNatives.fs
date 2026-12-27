namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA encryption through `RSA`, and through the OpenSSL shim's entry points under it. Every expected answer was
/// measured on real .NET 10 and 11 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaEncryptionNatives =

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

    /// A PKCS#8 of 1024 bits.
    let private goodKey =
        "30820276020100300D06092A864886F70D0101010500048202603082025C0201000281810095925060D3B3A25B28F142"
        + "BE5554AEEB0C88BD454089074CC058DA8328900BED1605035CBF74AF4B581BD5B7ED6A15C446E8C5314BAD6AEE61B2CF"
        + "CF65D8E3D4EB83E228E5F567A4B18D74AE068BFD936255D301FC716110B72DC36D743CB669268A407228C89D2AFA5F18"
        + "83376C891810B261869DBA321CBA6999908843362F020301000102818024C4EE4B8F5F96A7105E9708D1535B18DF60F2"
        + "1E8729E8887EB4992B2B1A9643F768CE15CBDF3484B2294D95C4A092AF48BB4A56BF02E7C9A86CDBD761733B36A9657B"
        + "C16D69B1EBA7CA20B0462A7227F90E004998BD4230DB2ADE6EAD7D70827B2F62985D1E9A32926355DA70D62350D19A81"
        + "BCFBFD51DE28DB58C4633FC3F1024100C436BACD611013B62C6D3850C7B51C55D37F9B29F42391066424AC6DF6656BB4"
        + "FF8EF2E5F3ED96DBB64349D073F8D9634D5E013CDA1889E732497415EB3F2247024100C32558F36C2F6EB34DB0A266E4"
        + "92F63D75928DD87E291FD22E1CB032CD048FCF3FC9A6A1338D9ACBF5A98E614D34FBA0CA757C26A6F213D2A773BF9916"
        + "F398D9024027EEE391CD0152A1AEE503A31D21F5045AA90BD13C08C9093DF460CB786C27C18C897151EF951930DA2553"
        + "AE830BD0626F6A8461F8192A67CD4A39C00442B31D02407C059961A34905EED89A40AC69EA68AAA8B54A86E3AF5934E7"
        + "EF7D9FDBA2618F52B7E2B9A29D055B48B6C8F157F32B548637627EE22D09A220A0348DA4038F090241009EEACE03F2F8"
        + "612D96AC7F0C266BB418FB7B1B7FE18E826A44F86032DC00C97DC30DEE284034BEFE2D92F092DBFCA96D8AC2F1F39B38"
        + "8F0F534D43215E8E2D23"

    /// A PKCS#8 of 512 bits, too few for OAEP with SHA-256.
    let private smallKey =
        "30820155020100300D06092A864886F70D01010105000482013F3082013B020100024100A45D548848342A6D6C888B5C"
        + "0FC41D5CC9B8D7C8EAB8BC78476A452A9D79721E3AD7A474B41C7E3BEBF44D6D50175BF36B8CA98FB4F3138CB1B2DBDB"
        + "E08B913F0203010001024025FA66B8E2AE230B8BA37547FD609C443F5C1588182C3D6831602DC12E07CCC52E97DE6661"
        + "DF037D6763C191E96F894F4D6ECD754FB71DB783975CAB617A0981022100CFD0BEA507B9077D42BB9C0FB20B064DA92C"
        + "8F72193F3429BA7C569C991132C1022100CA797BB997190A2BAB73456557D501D52EFDD0B5C58DACFF5EC2E1E91C01C3"
        + "FF022100CAA73052348EBDFBEBA8920E483C32006799F9A475744A04EB43371EECB175C10220091B95D92F56CD0251E0"
        + "098B197C576CC3845F530DE3E5984726F50A8B5BF8F90221008AFDF5FD2DCDF9A74DBBAFF90DDF5D87B4FAB559DF4856"
        + "E06AFEF994A819C886"

    /// "hi", encrypted by the first key with PKCS#1.
    let private pkcs1 =
        "81ACC1A17C65FA7C56D4F6091F8E8BBF47A4731B9B7B957D0BCB5EE75ACB96DA70FBDA7185C09CEB5199213CFFC78507"
        + "6E551B69B822AF4804274A5AAE8B007210FABF040696B5DBC0986C65F14AA2D98196734E04F2C4B56CF38C6BF7054FB9"
        + "8D7D3D4C857931A9E0737DA414243FCAE23CF7A6D789ACEA25A82323FF507453"

    /// "hi", encrypted by the first key with OAEP and SHA-256.
    let private oaep =
        "466F2C3507A3FDD298DA8018FAA8723D25B45B193503CDFADF268DD188D8516BD947A12785DCD5218550DA970540DBC2"
        + "F0BEEAD7B64C7D70A4A18EBD419750B02F172F901BB619D90CAD4A8CB5575185E8ADA20189E4221A00E66555F5D2811D"
        + "E1B74C98036D067E874E4951033F8E4CC2DBBBA3BA8E3E2D39F0ED06727C7575"

    let private substituted (source : string) : string =
        source
            .Replace("GOODKEY", goodKey)
            .Replace("SMALLKEY", smallKey)
            .Replace("WITHPKCS1", pkcs1)
            .Replace ("WITHOAEP", oaep)

    let private source =
        """
using System;
using System.Security.Cryptography;
using System.Text;

public class Program
{
    static void Show(string name, Func<byte[]> action)
    {
        string answer;
        try { answer = action().Length.ToString(); }
        catch (CryptographicException e) { answer = e.HResult.ToString("X8") + " " + e.Message; }
        Console.WriteLine(name + ": " + answer);
    }

    static RSA Import(string pkcs8)
    {
        RSA rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromHexString(pkcs8), out _);
        return rsa;
    }

    static RSA Public(byte[] modulus, byte[] exponent)
    {
        RSA rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
        return rsa;
    }

    static string Text(byte[] bytes) => Encoding.ASCII.GetString(bytes);

    public static int Main(string[] args)
    {
        using RSA rsa = Import("GOODKEY");
        using RSA small = Import("SMALLKEY");
        RSAParameters parameters = rsa.ExportParameters(false);
        using RSA pub = Public(parameters.Modulus, parameters.Exponent);
        byte[] withPkcs1 = Convert.FromHexString("WITHPKCS1");
        byte[] withOaep = Convert.FromHexString("WITHOAEP");

        if (Text(rsa.Decrypt(withPkcs1, RSAEncryptionPadding.Pkcs1)) != "hi") return 1;
        if (Text(rsa.Decrypt(withOaep, RSAEncryptionPadding.OaepSHA256)) != "hi") return 2;

        foreach (RSAEncryptionPadding padding in new[] { RSAEncryptionPadding.Pkcs1, RSAEncryptionPadding.OaepSHA1, RSAEncryptionPadding.OaepSHA256, RSAEncryptionPadding.OaepSHA3_256 })
        {
            foreach (byte[] message in new[] { new byte[0], new byte[] { 0 }, new byte[60] })
            {
                byte[] encrypted = pub.Encrypt(message, padding);
                byte[] again = pub.Encrypt(message, padding);
                // The padding is random.
                if (encrypted.Length != 128 || encrypted.AsSpan().SequenceEqual(again)) return 3;
                if (!rsa.Decrypt(encrypted, padding).AsSpan().SequenceEqual(message)) return 4;
                if (!rsa.Decrypt(again, padding).AsSpan().SequenceEqual(message)) return 5;
            }
        }

        // A message that is a null pointer, and one that is decrypted into just enough room.
        byte[] ofNothing = new byte[128];
        if (!pub.TryEncrypt(default, ofNothing, RSAEncryptionPadding.OaepSHA256, out int written) || written != 128) return 6;
        if (rsa.Decrypt(ofNothing, RSAEncryptionPadding.OaepSHA256).Length != 0) return 7;
        byte[] two = new byte[2];
        if (!rsa.TryDecrypt(withOaep, two, RSAEncryptionPadding.OaepSHA256, out written) || written != 2 || Text(two) != "hi") return 8;

        byte[] ones = new byte[128];
        Array.Fill(ones, (byte)255);
        byte[] even = (byte[])parameters.Modulus.Clone();
        even[127] ^= 1;
        using RSA evenKey = Public(even, new byte[] { 3 });
        using RSA largeExponent = Public(parameters.Modulus, parameters.Modulus);

        foreach (RSAEncryptionPadding padding in new[] { RSAEncryptionPadding.Pkcs1, RSAEncryptionPadding.OaepSHA256 })
        {
            string name = padding.Mode.ToString();
            byte[] good = padding.Mode == RSAEncryptionPaddingMode.Pkcs1 ? withPkcs1 : withOaep;
            byte[] other = padding.Mode == RSAEncryptionPaddingMode.Pkcs1 ? withOaep : withPkcs1;
            Show(name + " too long", () => pub.Encrypt(new byte[118], padding));
            Show(name + " bad exponent", () => largeExponent.Encrypt(new byte[1], padding));
            Show(name + " even modulus", () => evenKey.Encrypt(new byte[1], padding));
            Show(name + " too long and bad exponent", () => largeExponent.Encrypt(new byte[118], padding));
            Show(name + " too long and even modulus", () => evenKey.Encrypt(new byte[118], padding));
            Show(name + " bad padding", () => rsa.Decrypt(other, padding));
            Show(name + " too large", () => rsa.Decrypt(ones, padding));
            Show(name + " public", () => pub.Decrypt(good, padding));
            Show(name + " public and too large", () => pub.Decrypt(ones, padding));
            Show(name + " public and even modulus", () => evenKey.Decrypt(good, padding));
            Show(name + " public, too large and even modulus", () => evenKey.Decrypt(ones, padding));
            Show(name + " wrong length", () => rsa.Decrypt(new byte[127], padding));
        }
        Show("Oaep small key", () => small.Encrypt(new byte[0], RSAEncryptionPadding.OaepSHA256));
        Show("Oaep small key decrypts", () => small.Decrypt(new byte[64], RSAEncryptionPadding.OaepSHA256));
        return 0;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``messages are encrypted and decrypted as on real .NET`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"RsaEncryption%O{version}.cs" (substituted source)
        terminalState.LatchedExitCode |> shouldEqual 0

        let error (code : string) (text : string) : string = $"%s{code} error:%s{code}:%s{text}"

        // CoreLib's own.
        let wrongLength =
            "80131501 The length of the data to decrypt is not valid for the size of this key."

        let expected =
            match version with
            | OpenSslVersion.V1_1_1w ->
                let tooLong =
                    error "0406D06E" "rsa routines:RSA_padding_add_PKCS1_type_2:data too large for key size"

                let exponent = error "04068065" "rsa routines:rsa_ossl_public_encrypt:bad e value"
                let even = error "0306E06C" "bignum routines:BN_mod_inverse:no inverse"
                let noKey = error "04084093" "rsa routines::value missing"

                let tooLarge =
                    error "04065084" "rsa routines:rsa_ossl_private_decrypt:data too large for modulus"

                let oaepTooLong =
                    error "0409A06E" "rsa routines:RSA_padding_add_PKCS1_OAEP_mgf1:data too large for key size"

                let oaepBad =
                    error "04099079" "rsa routines:RSA_padding_check_PKCS1_OAEP_mgf1:oaep decoding error"

                [
                    "Pkcs1 too long", tooLong
                    "Pkcs1 bad exponent", exponent
                    "Pkcs1 even modulus", even
                    "Pkcs1 too long and bad exponent", exponent
                    "Pkcs1 too long and even modulus", tooLong
                    "Pkcs1 bad padding", error "04065072" "rsa routines:rsa_ossl_private_decrypt:padding check failed"
                    "Pkcs1 too large", tooLarge
                    "Pkcs1 public", noKey
                    "Pkcs1 public and too large", noKey
                    "Pkcs1 public and even modulus", noKey
                    "Pkcs1 public, too large and even modulus", noKey
                    "Pkcs1 wrong length", wrongLength
                    "Oaep too long", oaepTooLong
                    "Oaep bad exponent", exponent
                    "Oaep even modulus", even
                    "Oaep too long and bad exponent", oaepTooLong
                    "Oaep too long and even modulus", oaepTooLong
                    "Oaep bad padding", oaepBad
                    "Oaep too large", tooLarge
                    "Oaep public", noKey
                    "Oaep public and too large", noKey
                    "Oaep public and even modulus", noKey
                    "Oaep public, too large and even modulus", noKey
                    "Oaep wrong length", wrongLength
                    "Oaep small key", oaepTooLong
                    "Oaep small key decrypts", oaepBad
                ]
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                let tooLong = error "0200006E" "rsa routines::data too large for key size"
                let exponent = error "02000065" "rsa routines::bad e value"
                let even = error "0180006C" "bignum routines::no inverse"
                let tooLarge = error "02000084" "rsa routines::data too large for modulus"
                let oaepFailed = error "1C8000A2" "Provider routines::failed to decrypt"
                let oaepBad = error "02000079" "rsa routines::oaep decoding error"

                [
                    "Pkcs1 too long", tooLong
                    "Pkcs1 bad exponent", exponent
                    "Pkcs1 even modulus", even
                    "Pkcs1 too long and bad exponent", exponent
                    "Pkcs1 too long and even modulus", tooLong
                    "Pkcs1 bad padding", error "02000072" "rsa routines::padding check failed"
                    "Pkcs1 too large", tooLarge
                    "Pkcs1 public", error "020000B3" "rsa routines::missing private key"
                    "Pkcs1 public and too large", tooLarge
                    "Pkcs1 public and even modulus", even
                    "Pkcs1 public, too large and even modulus", tooLarge
                    "Pkcs1 wrong length", wrongLength
                    "Oaep too long", tooLong
                    "Oaep bad exponent", exponent
                    "Oaep even modulus", even
                    "Oaep too long and bad exponent", tooLong
                    "Oaep too long and even modulus", tooLong
                    "Oaep bad padding", oaepBad
                    "Oaep too large", oaepFailed
                    "Oaep public", oaepFailed
                    "Oaep public and too large", oaepFailed
                    "Oaep public and even modulus", oaepFailed
                    "Oaep public, too large and even modulus", oaepFailed
                    "Oaep wrong length", wrongLength
                    "Oaep small key", tooLong
                    "Oaep small key decrypts", oaepBad
                ]

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual (expected |> List.map (fun (name, answer) -> $"%s{name}: %s{answer}"))

    /// `BODY` runs with `key` the first key, `pkcs1` and `oaep` the ciphertexts, and `p` 256 bytes.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_DecodePkcs8PrivateKey")] static extern IntPtr DecodePrivate(byte* buf, int len, int algId);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaEncrypt")] static extern int Encrypt(IntPtr pkey, IntPtr extraHandle, byte* source, int sourceLen, int padding, IntPtr digest, byte* destination, int destinationLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaDecrypt")] static extern int Decrypt(IntPtr pkey, IntPtr extraHandle, byte* source, int sourceLen, int padding, IntPtr digest, byte* destination, int destinationLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpShake128")] static extern IntPtr EvpShake128();

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr key;
        byte[] der = Convert.FromHexString("GOODKEY");
        fixed (byte* d = der) key = DecodePrivate(d, der.Length, 6);
        IntPtr sha256 = EvpSha256();
        byte* p = stackalloc byte[256];
        for (int i = 0; i < 256; i++) p[i] = 0xAA;
        fixed (byte* pkcs1 = Convert.FromHexString("WITHPKCS1"))
        fixed (byte* oaep = Convert.FromHexString("WITHOAEP"))
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)
        |> substituted

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry points answer a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        let body =
            """
            // The digest is not looked at for PKCS#1, and only the message is written.
            if (Decrypt(key, IntPtr.Zero, pkcs1, 128, 0, IntPtr.Zero, p, 256) != 2 || p[0] != 'h' || p[1] != 'i') return 1;
            for (int i = 2; i < 256; i++) if (p[i] != 0xAA) return 2;
            p[0] = p[1] = 0xAA;
            if (Decrypt(key, IntPtr.Zero, oaep, 128, 1, sha256, p, 128) != 2 || p[0] != 'h' || p[1] != 'i') return 3;
            for (int i = 2; i < 256; i++) if (p[i] != 0xAA) return 4;
            // A failure writes nothing.
            if (Decrypt(key, IntPtr.Zero, oaep, 128, 0, IntPtr.Zero, p + 2, 128) != -1) return 5;
            for (int i = 2; i < 256; i++) if (p[i] != 0xAA) return 6;
            // In place, with more room than it needs, which is left alone.
            if (Encrypt(key, IntPtr.Zero, p, 2, 1, sha256, p, 256) != 128) return 7;
            for (int i = 128; i < 256; i++) if (p[i] != 0xAA) return 8;
            if (Decrypt(key, IntPtr.Zero, p, 128, 1, sha256, p, 128) != 2 || p[0] != 'h' || p[1] != 'i') return 9;
            if (Encrypt(key, IntPtr.Zero, null, 0, 0, IntPtr.Zero, p, 128) != 128) return 10;
            if (Decrypt(key, IntPtr.Zero, p, 128, 0, IntPtr.Zero, p, 128) != 0) return 11;
            // A ciphertext above the modulus is found before the key is used, even if it is not really one.
            byte[] compositeDer = Convert.FromHexString("COMPOSITE");
            IntPtr composite;
            fixed (byte* d = compositeDer) composite = DecodePrivate(d, compositeDer.Length, 6);
            if (composite == IntPtr.Zero) return 12;
            for (int i = 0; i < 128; i++) p[i] = 0xFF;
            if (Decrypt(composite, IntPtr.Zero, p, 128, 0, IntPtr.Zero, p, 128) != -1) return 13;
            if (Decrypt(composite, IntPtr.Zero, p, 128, 1, sha256, p, 128) != -1) return 14;
"""
                .Replace ("COMPOSITE", TestRsaSignatureNatives.compositeKey)

        (run version $"RsaEncryptionHandRolled%O{version}.cs" (handRolled body)).LatchedExitCode
        |> shouldEqual 0

    let private refused : TestCaseData list =
        [
            "too little room to encrypt",
            "Encrypt(key, IntPtr.Zero, p, 2, 0, IntPtr.Zero, p, 127);",
            [ "CryptoNative_RsaEncrypt" ; "destinationLen is 127" ]
            "too little room to decrypt",
            "Decrypt(key, IntPtr.Zero, pkcs1, 128, 0, IntPtr.Zero, p, 2);",
            [ "CryptoNative_RsaDecrypt" ; "destinationLen is 2" ]
            // OpenSSL answers how long the output could be, whatever is wrong with the input.
            "nowhere to encrypt to",
            "Encrypt(key, IntPtr.Zero, p, 118, 0, IntPtr.Zero, null, 128);",
            [ "CryptoNative_RsaEncrypt" ; "destination is null" ]
            "nowhere to decrypt to",
            "Decrypt(key, IntPtr.Zero, oaep, 128, 0, IntPtr.Zero, null, 128);",
            [ "CryptoNative_RsaDecrypt" ; "destination is null" ]
            "a ciphertext of another length",
            "Decrypt(key, IntPtr.Zero, pkcs1, 127, 0, IntPtr.Zero, p, 128);",
            [ "CryptoNative_RsaDecrypt" ; "sourceLen is 127" ]
            "a negative length",
            "Encrypt(key, IntPtr.Zero, p, -1, 0, IntPtr.Zero, p, 128);",
            [ "CryptoNative_RsaEncrypt" ; "sourceLen is -1" ]
            "a third padding", "Encrypt(key, IntPtr.Zero, p, 2, 2, sha256, p, 128);", [ "padding is 2" ]
            "OAEP without a digest", "Encrypt(key, IntPtr.Zero, p, 2, 1, IntPtr.Zero, p, 128);", [ "digest" ; "null" ]
            "a digest without a length of its own",
            "Encrypt(key, IntPtr.Zero, p, 2, 1, EvpShake128(), p, 128);",
            [ "CryptoNative_RsaEncrypt" ; "SHAKE128" ]
            "a key from a provider", "Decrypt(key, sha256, pkcs1, 128, 0, IntPtr.Zero, p, 128);", [ "extraHandle" ]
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
                |> run OpenSslVersion.V3_5_10 "RsaEncryptionRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
