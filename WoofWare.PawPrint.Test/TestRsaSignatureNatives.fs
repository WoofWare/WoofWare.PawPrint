namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA signatures through `RSA`, and through the OpenSSL shim's entry points under it. Every expected answer was
/// measured on real .NET 10 and 11 over that OpenSSL.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaSignatureNatives =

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
        "30820277020100300D06092A864886F70D0101010500048202613082025D02010002818100C6E60E9AAE8FD83F07AE1A"
        + "0E197DC0F96F5F4274CBBBB8220BC2844E210F4BEE4F9BD9C3F4CA7298757AC56507F92ED0E3D36DEA67917EA2162518"
        + "4F90EDB8FCE725A3A791107357806544AE47442A36B2EFC81A52116F0F381871F5D85039FBDDDEB4F4BA99887549EB87"
        + "5A2498821A7AD39BA1BED1A27EBC8F64B72B11BEFD02030100010281802E0FF25AE5495FD9BD041779A372A9A1BAA6B3"
        + "83CBF8F5DC409FF43709D5FA8E3EB687B8A774C91440C4C5792FDF07F60D851603FEA745CDF0D5F76AD9D40C0E714F3A"
        + "4E36FBD351C7AC52FB827A3C263DAE2D80DD4040187CF092120B451123BE02AA3D24947549E9E6F074DC8708EE62A2FD"
        + "33D298D2AA3ABFD7D9030B3D81024100E221EE6E99DBCF2405E43518E1A1C8E67061D352739B298C038897AB93601470"
        + "E268609BCA7969678C1DB41F70883EFFC87EEABA089720BCE7CB9BC2AE42C83D024100E12B48D817D9E65E6C16E7C362"
        + "C11C1BBAF84CCADBCDB2377F329EA9BF8033900A34A2EF31641290D66838626F1CD87D26085A76ECD32642C5DC8B5116"
        + "EF7DC1024100A509ECB1ADFB3E1FE568DBD3D0013AD5EC598958D8E4FA9AA48D915C78D01BBB1392E8476BABD6E0EAE3"
        + "56EDC73CB8F60787919ABAE049D5753B25F01D2CC265024100B49E1DEE892356F142CF14D5DBEF7F769701F9C7778D86"
        + "7991E4AEF50711F54A83853975992EE6DD9BBF3A0B6B89BDF6957D79E38F90C84E239D077BE263F581024008CF010EE1"
        + "B41E512B33598FA6C51EB2F432F3E6F44EC46B67248EFBD5812908E3DB5B30FEA6BEBE0BA7528C6E05183FE4BB798442"
        + "CAFF258D105987A656F5BD"

    /// A PKCS#8 of 512 bits, too few for PKCS#1 with SHA-512 or for PSS with SHA-256.
    let private smallKey =
        "30820154020100300D06092A864886F70D01010105000482013E3082013A020100024100D7109FCBC000EC442B054C45"
        + "297CC75DF38C6F4D0B5F12356DCD07FB60218629219C3BFDD460A9776222F4FDF7DA04AB4E95DF8E3E7BF801788E56BC"
        + "194BBC910203010001024009409E575231D7F850CF800A03B06A15592A840951016C939EDF30C6384B08EDFCDBD8D2C7"
        + "0CD95D6EE2CD0B4410A4664DFC97E41404CECAB6637D9AB2C63C01022100F774EB5248DB40AF72158370D269A9A5AE65"
        + "8F33FE3B890B93F448B3A5AA3C81022100DE7D6B377936D536243D35702C1EEA1F265974A7CC966F46C6AA7D550101B8"
        + "11022100DDA149366C6C7AF5E81EDE9788CCFC159929FAE55D5963380C6EA942C528C0810220423E8382D3D370AE1B22"
        + "225C10B6EFAC70A5A7E722321455B56723C40075BB91022012436CDA408C2416FFED6E8BCCC80DDF40D366407CB1C455"
        + "D7955F29AD82532E"

    /// A PSS signature by the first key of the SHA-256 of "message", which starts with a zero.
    let private startsWithZero =
        "0074A6653D82C2D34FBFAC253836821FBC192E66A4CB8843F62AC233F80B87D0444F29D7AD080E571E12F6F9789CDCE7"
        + "B2C085F99E1EB89DA48C1877DCBA88659DB1AB89080FC49271242D616A57E3FEB6B92425B3593359226D9F84B418193A"
        + "64CD6491CBFBF3352D3598AF607BD831A05823AB14B7DC13E8A49738A779B480"

    let private substituted (source : string) : string =
        source.Replace("GOODKEY", goodKey).Replace("SMALLKEY", smallKey).Replace ("SIGNATURE", startsWithZero)

    let private source =
        """
using System;
using System.Security.Cryptography;
using System.Text;

public class Program
{
    static void Show(string name, Func<string> action)
    {
        string answer;
        try { answer = action(); }
        catch (CryptographicException e) { answer = e.HResult.ToString("X8") + " " + e.Message; }
        Console.WriteLine(name + ": " + answer);
    }

    static RSA Import(string pkcs8)
    {
        RSA rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromHexString(pkcs8), out _);
        return rsa;
    }

    public static int Main(string[] args)
    {
        byte[] message = Encoding.ASCII.GetBytes("message");
        using RSA rsa = Import("GOODKEY");
        using RSA small = Import("SMALLKEY");
        using RSA pub = RSA.Create();
        pub.ImportParameters(rsa.ExportParameters(false));

        foreach (HashAlgorithmName name in new[] { HashAlgorithmName.MD5, HashAlgorithmName.SHA256, HashAlgorithmName.SHA3_256 })
        {
            byte[] pkcs1 = rsa.SignData(message, name, RSASignaturePadding.Pkcs1);
            Console.WriteLine(name.Name + ": " + Convert.ToHexString(SHA256.HashData(pkcs1)));
            if (!pub.VerifyData(message, pkcs1, name, RSASignaturePadding.Pkcs1)) return 1;
            if (pub.VerifyData(message, pkcs1, name, RSASignaturePadding.Pss)) return 2;
            byte[] pss = rsa.SignData(message, name, RSASignaturePadding.Pss);
            if (!pub.VerifyData(message, pss, name, RSASignaturePadding.Pss)) return 3;
            // The salt is random.
            byte[] again = rsa.SignData(message, name, RSASignaturePadding.Pss);
            if (pss.AsSpan().SequenceEqual(again) || !pub.VerifyData(message, again, name, RSASignaturePadding.Pss)) return 4;
            pss[100] ^= 1;
            if (pub.VerifyData(message, pss, name, RSASignaturePadding.Pss)) return 5;
        }

        // The hash is written where the signature goes.
        byte[] destination = new byte[200];
        if (!rsa.TrySignData(message, destination, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, out int written) || written != 128) return 6;
        if (!pub.VerifyData(message, destination.AsSpan(0, written), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return 7;
        if (pub.VerifyHash(new byte[31], destination.AsSpan(0, written), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return 8;

        foreach (RSASignaturePadding padding in new[] { RSASignaturePadding.Pkcs1, RSASignaturePadding.Pss })
        {
            Show(padding + " public", () => pub.SignData(message, HashAlgorithmName.SHA256, padding).Length.ToString());
            Show(padding + " short hash", () => rsa.SignHash(new byte[31], HashAlgorithmName.SHA256, padding).Length.ToString());
            Show(padding + " public and short hash", () => pub.SignHash(new byte[31], HashAlgorithmName.SHA256, padding).Length.ToString());
            Show(padding + " small key", () => small.SignData(message, HashAlgorithmName.SHA512, padding).Length.ToString());
            Show(padding + " small key and short hash", () => small.SignHash(new byte[31], HashAlgorithmName.SHA512, padding).Length.ToString());
            Show(padding + " small key verifies", () => small.VerifyData(message, new byte[64], HashAlgorithmName.SHA512, padding).ToString());
        }
        return 0;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``data is signed and verified as on real .NET`` (version : OpenSslVersion) : unit =
        let terminalState = run version $"RsaSignature%O{version}.cs" (substituted source)
        terminalState.LatchedExitCode |> shouldEqual 0

        let error (code : string) (text : string) : string = $"%s{code} error:%s{code}:%s{text}"

        let failures (tooSmall : string) : string list =
            match version with
            | OpenSslVersion.V1_1_1w ->
                let noKey = error "04084093" "rsa routines::value missing"
                let length = error "0408E08F" "rsa routines:pkey_rsa_sign:invalid digest length"
                [ noKey ; length ; noKey ; tooSmall ; length ]
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22 ->
                let other = error "1C880004" "Provider routines::RSA lib"
                let length = error "1C8000A6" "Provider routines::invalid digest length"
                [ other ; length ; length ; other ; length ]
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                error "030000EA" "digital envelope routines::provider signature failure"
                |> List.replicate 5

        let expected =
            [
                "MD5: 1D597481F85216FDA987D33C520235FD4365363F8B0A860D81A5ABA574FFCB4A"
                "SHA256: 140F328776CD2ECDDC46285E4FD115ED16BD6E9B41C37E842C9F72DBED185071"
                "SHA3-256: 69A8053E96ECAB9F62E7F6F425D770DE60F67F768BE21BA91D928C5D7BE9CC69"
                for padding, tooSmall in
                    [
                        "Pkcs1", error "04075070" "rsa routines:RSA_sign:digest too big for rsa key"
                        "Pss",
                        error "0409806E" "rsa routines:RSA_padding_add_PKCS1_PSS_mgf1:data too large for key size"
                    ] do
                    let calls =
                        [
                            "public"
                            "short hash"
                            "public and short hash"
                            "small key"
                            "small key and short hash"
                        ]

                    for call, failure in List.zip calls (failures tooSmall) do
                        $"%s{padding} %s{call}: %s{failure}"

                    $"%s{padding} small key verifies: False"
            ]

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual expected

    /// A private key of 1024 bits as PKCS#8, whose P has two factors, and which passes the checks an import makes.
    let compositeKey : string =
        "30820276020100300D06092A864886F70D0101010500048202603082025C02010002818100BA640E15333AF3154A309F"
        + "9168178002EAB33AC1724E173E24A8656791A599820623AAB1D50EC02515432DDF3B401E145CDB8D4C779A76F10278ED"
        + "C629341615AE4AD8FFC06CAEBBC80E17DDF5B92A6ACB42663DF623B2F77EEF07BCF9B6342B47A57F1F8FA94D8FD1C97C"
        + "5C3F5A125E1EC196FFF6BC118396C6C75F15E01387020301000102818017459ED72ECA517225B7E474774157E3B00228"
        + "CD366F0C4A8A0681D81340A5E60220E4931CE84BE80010F48D46B73EB4DED3302A8D54653D64F2F707CD8FDF4C7C2A00"
        + "F5278467E2A0E5B50999E4038444580CD9F05DC6FD6368E778B40DBD57D44D90D9D452984A93AD8E80D05B77508FBD59"
        + "06B44D663F3213D45B85D1FA21024100F35E14C76E73C815D195C4703E899B21C289F48EDE1E01CF69DBD4B435D4DCCD"
        + "5C5E77476DADAED2BC97F3C4C343047E7663AF35CD8E553DED2B164985295B2D024100C410DB1B104E99C1EDB3151666"
        + "4B0C0B2D20867A944C358AB3F9DF4378CD3BA9496CA996D035B56FA986653A34AAA63689458FE5712C9234A20BF3AE2B"
        + "CD4A03024022B4ADFDEAD0741E386F453E448CD724AF5B8116C6B23CCBD96AD22088F4BC304515EBA8B2096CBEFCCA26"
        + "A74EB945F0CAED585531E5345ECA6DB495F3797C59024002A06F2F07A2E5F0712CCB0587CD4D9600BEC4CE739A29C577"
        + "EFCB0BEE5C61863D13959A0DA40A903A673087FD18A42D6ADD61B6233403A96CDA58236736D2DD024100DB2C1A455A91"
        + "76F7D46E1BD205608B17647F144C78EE4034F1C388840A3310991DA03BAC5C615082B44E1FA4444C72FA83854C1EA54D"
        + "E67FC349193FA023D7AA"

    /// `BODY` runs with `key` the first key, `hash` the SHA-256 of "message", `signature` a PSS signature of it
    /// that starts with a zero, and `p` 256 bytes.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_DecodePkcs8PrivateKey")] static extern IntPtr DecodePrivate(byte* buf, int len, int algId);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaSignHash")] static extern int Sign(IntPtr pkey, IntPtr extraHandle, int padding, IntPtr digest, byte* hash, int hashLen, byte* destination, int destinationLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaVerifyHash")] static extern int Verify(IntPtr pkey, IntPtr extraHandle, int padding, IntPtr digest, byte* hash, int hashLen, byte* signature, int signatureLen);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpShake128")] static extern IntPtr EvpShake128();

    static IntPtr Import(string pkcs8)
    {
        byte[] der = Convert.FromHexString(pkcs8);
        fixed (byte* d = der) return DecodePrivate(d, der.Length, 6);
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr key = Import("GOODKEY");
        IntPtr sha256 = EvpSha256();
        byte* p = stackalloc byte[256];
        for (int i = 0; i < 256; i++) p[i] = 0xAA;
        byte[] hashBytes = SHA256.HashData("message"u8);
        byte[] signatureBytes = Convert.FromHexString("SIGNATURE");
        fixed (byte* hash = hashBytes)
        fixed (byte* signature = signatureBytes)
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
            if (Verify(key, IntPtr.Zero, 1, sha256, hash, 32, signature, 128) != 1) return 1;
            // The zero can be left out.
            if (signature[0] != 0 || Verify(key, IntPtr.Zero, 1, sha256, hash, 32, signature + 1, 127) != 1) return 2;
            // Nothing is no signature, and the hash is not read: address 16 cannot be read.
            if (Verify(key, IntPtr.Zero, 1, sha256, (byte*)16, 32, null, 0) != 0) return 3;
            // Nothing is read when the hash cannot be one.
            if (Verify(key, IntPtr.Zero, 1, sha256, (byte*)16, 31, (byte*)16, 128) != 0) return 4;
            if (Verify(key, IntPtr.Zero, 0, sha256, (byte*)16, 0, (byte*)16, 128) != 0) return 5;
            // Nor is a signature that is too long, or for PKCS#1 one of any other length.
            if (Verify(key, IntPtr.Zero, 1, sha256, hash, 32, (byte*)16, 129) != 0) return 11;
            if (Verify(key, IntPtr.Zero, 1, sha256, hash, 32, (byte*)16, int.MaxValue) != 0) return 12;
            if (Verify(key, IntPtr.Zero, 0, sha256, hash, 32, (byte*)16, 127) != 0) return 13;
            // More room than it needs is left alone.
            if (Sign(key, IntPtr.Zero, 0, sha256, hash, 32, p, 256) != 128) return 6;
            for (int i = 128; i < 256; i++) if (p[i] != 0xAA) return 7;
            if (Verify(key, IntPtr.Zero, 0, sha256, hash, 32, p, 128) != 1) return 8;
            // The signature goes over the hash.
            for (int i = 0; i < 32; i++) p[i] = hash[i];
            if (Sign(key, IntPtr.Zero, 1, sha256, p, 32, p, 128) != 128) return 9;
            if (Verify(key, IntPtr.Zero, 1, sha256, hash, 32, p, 128) != 1) return 10;
            // What is wrong with the hash is found before the key is used, even if it is not really one.
            IntPtr composite = Import("COMPOSITE");
            if (composite == IntPtr.Zero) return 14;
            if (Sign(composite, IntPtr.Zero, 0, sha256, hash, 31, p, 128) != -1) return 15;
            if (Sign(composite, IntPtr.Zero, 1, sha256, hash, 31, p, 128) != -1) return 16;
"""
                .Replace ("COMPOSITE", compositeKey)

        (run version $"RsaSignatureHandRolled%O{version}.cs" (handRolled body)).LatchedExitCode
        |> shouldEqual 0

    let private refused : TestCaseData list =
        [
            "too little room",
            "Sign(key, IntPtr.Zero, 0, sha256, hash, 32, p, 127);",
            [ "destinationLen is 127" ; "128" ]
            // OpenSSL answers how long the signature would be, whatever is wrong with the hash.
            "nowhere to sign to",
            "Sign(key, IntPtr.Zero, 0, sha256, hash, 31, null, 128);",
            [ "CryptoNative_RsaSignHash" ; "destination is null" ]
            "a third padding", "Sign(key, IntPtr.Zero, 2, sha256, hash, 32, p, 128);", [ "padding is 2" ]
            "a digest without a length of its own",
            "Verify(key, IntPtr.Zero, 0, EvpShake128(), hash, 32, p, 128);",
            [ "CryptoNative_RsaVerifyHash" ; "SHAKE128" ]
            "no digest", "Sign(key, IntPtr.Zero, 0, IntPtr.Zero, hash, 32, p, 128);", [ "digest" ; "null" ]
            "a negative hash length", "Sign(key, IntPtr.Zero, 0, sha256, hash, -1, p, 128);", [ "hashLen is -1" ]
            "a negative signature length",
            "Verify(key, IntPtr.Zero, 0, sha256, hash, 32, p, -1);",
            [ "signatureLen is -1" ]
            "a key from a provider", "Sign(key, sha256, 0, sha256, hash, 32, p, 128);", [ "extraHandle" ]
            // Its P has two factors, and it passes the checks an import makes.
            "a key whose primes are not prime",
            $"Sign(Import(\"%s{compositeKey}\"), IntPtr.Zero, 0, sha256, hash, 32, p, 128);",
            [ "CryptoNative_RsaSignHash" ; "PrimeIsComposite" ]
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
                |> run OpenSslVersion.V3_5_10 "RsaSignatureRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
