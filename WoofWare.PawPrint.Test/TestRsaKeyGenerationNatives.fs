namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.DeterministicCrypto
open WoofWare.PawPrint

/// RSA keys made through `RSA`, and through the OpenSSL shim's entry point under it. The guest here answered
/// the same on real .NET 10 and 11 over every OpenSSL that `OpenSslVersion` names.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaKeyGenerationNatives =

    let private everyVersion : OpenSslVersion list =
        [
            OpenSslVersion.V1_1_1w
            OpenSslVersion.V3_0_2
            OpenSslVersion.V3_0_22
            OpenSslVersion.V3_5_10
            OpenSslVersion.V3_6_5
        ]

    [<Test>]
    let ``each version makes keys as it was measured to`` () : unit =
        let traditional = RsaKeyGenerationMethod.Traditional

        for version, from2048 in
            [
                OpenSslVersion.V1_1_1w, traditional
                OpenSslVersion.V3_0_2, RsaKeyGenerationMethod.Sp80056B false
                OpenSslVersion.V3_0_22, RsaKeyGenerationMethod.Sp80056B true
                OpenSslVersion.V3_5_10, RsaKeyGenerationMethod.Sp80056B true
                OpenSslVersion.V3_6_5, RsaKeyGenerationMethod.Sp80056B true
            ] do
            for bits, expected in
                [
                    512, traditional
                    1024, traditional
                    2040, traditional
                    2048, from2048
                    2056, from2048
                ] do
                OpenSslVersion.rsaKeyGeneration bits version |> shouldEqual expected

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

    /// Prints the moduli it made.
    let private source =
        """
using System;
using System.Security.Cryptography;

public class Program
{
    static bool IsUsable(RSA rsa, int bits)
    {
        if (rsa.KeySize != bits) return false;
        RSAParameters parameters = rsa.ExportParameters(true);
        if (parameters.Modulus.Length != bits / 8 || parameters.Modulus[0] < 128) return false;
        if (Convert.ToHexString(parameters.Exponent) != "010001") return false;
        // Every version puts the greater prime first at these sizes.
        if (parameters.P.AsSpan().SequenceCompareTo(parameters.Q) <= 0) return false;
        Console.WriteLine(Convert.ToHexString(parameters.Modulus));

        byte[] message = { 1, 2, 3 };
        byte[] signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using RSA pub = RSA.Create();
        pub.ImportSubjectPublicKeyInfo(rsa.ExportSubjectPublicKeyInfo(), out _);
        if (!pub.VerifyData(message, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return false;
        byte[] encrypted = pub.Encrypt(message, RSAEncryptionPadding.Pkcs1);
        return rsa.Decrypt(encrypted, RSAEncryptionPadding.Pkcs1).AsSpan().SequenceEqual(message);
    }

    public static int Main(string[] args)
    {
        // Nothing else draws random bytes between one key and the other.
        using RSA first = RSA.Create(512);
        byte[] firstModulus = first.ExportParameters(false).Modulus;
        using RSA second = RSA.Create(512);
        byte[] secondModulus = second.ExportParameters(false).Modulus;
        if (firstModulus.AsSpan().SequenceEqual(secondModulus)) return 3;
        if (!IsUsable(first, 512)) return 1;
        if (!IsUsable(second, 512)) return 2;
        // Another size makes another key of it.
        second.KeySize = 1032;
        if (!IsUsable(second, 1032)) return 4;
        return 0;
    }
}
"""

    let private moduli (terminalState : IlMachineState) : string =
        terminalState.LatchedExitCode |> shouldEqual 0

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> Encoding.UTF8.GetString

    [<TestCaseSource(nameof everyVersion)>]
    let ``keys are made and used`` (version : OpenSslVersion) : unit =
        let made = run version $"RsaKeyGeneration%O{version}.cs" source |> moduli
        made.Split('\n').Length |> shouldEqual 4

    [<Test>]
    let ``a run makes the same keys again`` () : unit =
        let make () : string =
            run OpenSslVersion.V3_5_10 "RsaKeyGenerationAgain.cs" source |> moduli

        make () |> shouldEqual (make ())

    /// 2048 bits, from which on OpenSSL 3 makes keys by another method.
    [<Test>]
    let ``the default size works`` () : unit =
        let source =
            """
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args)
    {
        using RSA rsa = RSA.Create();
        byte[] message = { 1, 2, 3 };
        byte[] signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        if (signature.Length != 256 || rsa.KeySize != 2048) return 1;
        return rsa.VerifyData(message, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss) ? 0 : 2;
    }
}
"""

        (run OpenSslVersion.V3_5_10 "RsaKeyGenerationDefault.cs" source).LatchedExitCode
        |> shouldEqual 0

    [<TestCase 504>]
    [<TestCase 513>]
    [<TestCase 16392>]
    [<TestCase -1>]
    let ``a size CoreLib does not ask for is refused by name`` (bits : int) : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaGenerateKey")] static extern IntPtr Generate(int keySize);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        return Generate(BITS) == IntPtr.Zero ? 1 : 2;
    }
}
"""
                .Replace ("BITS", string<int> bits)

        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                run OpenSslVersion.V3_5_10 "RsaKeyGenerationRefused.cs" source
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_RsaGenerateKey"
        exn.Message |> shouldContainText $"keySize is %d{bits}"
