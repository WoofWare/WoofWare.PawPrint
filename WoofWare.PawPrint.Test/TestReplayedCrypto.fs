namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The keys, signatures and ciphertexts that PawPrint makes from the simulated kernel's randomness. Real OpenSSL would
/// make others, so what is recorded here is PawPrint's own, and changes only if a run of a seed no longer replays.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestReplayedCrypto =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// After each operation it writes the next random bytes, which say how many the operation drew. The bytes at the
    /// start of each round move the rounds apart.
    let private source =
        """
using System;
using System.IO;
using System.Security.Cryptography;

public class Program
{
    static Stream stdout;

    static void Emit(byte[] bytes)
    {
        stdout.Write(bytes, 0, bytes.Length);
        byte[] next = RandomNumberGenerator.GetBytes(4);
        stdout.Write(next, 0, next.Length);
    }

    static void Use(RSA rsa)
    {
        byte[] hash = SHA256.HashData(new byte[] { 1 });
        Emit(rsa.ExportPkcs8PrivateKey());
        for (int i = 0; i < 4; i++)
        {
            // Of so many bytes some are 0, and are drawn again.
            Emit(rsa.Encrypt(new byte[] { 1, 2, 3 }, RSAEncryptionPadding.Pkcs1));
        }
        Emit(rsa.Encrypt(new byte[] { 1, 2, 3 }, RSAEncryptionPadding.OaepSHA256));
        Emit(rsa.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        Emit(rsa.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    public static int Main()
    {
        stdout = Console.OpenStandardOutput();
        ECCurve[] curves = { ECCurve.NamedCurves.nistP256, ECCurve.NamedCurves.nistP384, ECCurve.NamedCurves.nistP521 };

        for (int round = 0; round < 3; round++)
        {
            RandomNumberGenerator.GetBytes(round);
            using RSA rsa = RSA.Create(1024);
            Use(rsa);

            foreach (ECCurve curve in curves)
            {
                using ECDsa ecdsa = ECDsa.Create(curve);
                ECParameters parameters = ecdsa.ExportParameters(true);
                Emit(parameters.D);
                Emit(ecdsa.SignHash(SHA256.HashData(new byte[] { (byte)round })));
                Emit(ecdsa.SignHash(SHA512.HashData(new byte[] { (byte)round })));
            }
        }

        // From here on OpenSSL 3 makes keys by another method.
        using RSA large = RSA.Create(2048);
        Use(large);
        return 0;
    }
}
"""

    let private recorded : TestCaseData list =
        [
            OpenSslVersion.V1_1_1w, "c6e75d6770eb7bf0be8845638034ab42b4090bb6917cc06eb1dab44f25166dc3"
            // The primes are not put in order.
            OpenSslVersion.V3_0_2, "f0281e71312c1320f918dbece04a5f09f6bde1fadb1c070fada3aac3f60bfc28"
            OpenSslVersion.V3_0_22, "707879c2c248d034513750f19b1b18448da534d763e74ea013edbd576be02a09"
            OpenSslVersion.V3_5_10, "707879c2c248d034513750f19b1b18448da534d763e74ea013edbd576be02a09"
            OpenSslVersion.V3_6_5, "707879c2c248d034513750f19b1b18448da534d763e74ea013edbd576be02a09"
        ]
        |> List.map (fun (version, output) -> TestCaseData (version, output))

    [<TestCaseSource(nameof recorded)>]
    let ``what is random is the same on every run`` (version : OpenSslVersion, output : string) : unit =
        let terminalState =
            LinuxCoreLibFlavour.runOnLinuxFrameworkWith
                (fun kernel ->
                    { kernel with
                        OpenSslVersion = version
                    }
                )
                $"Replayed%O{version}.cs"
                (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
                source

        terminalState.LatchedExitCode |> shouldEqual 0

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> SHA256.HashData
        |> hex
        |> shouldEqual output
