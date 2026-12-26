namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// SHA-3 through the OpenSSL natives, against answers recorded from real .NET 10.0.15 on Linux, on which OpenSSL
/// 1.1.1w and 3.5.10 agree.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSha3Natives =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// Runs `source` on the Linux CoreLib with `algorithm` for its `ALGORITHM`, and gives the SHA-256 of
    /// what it writes to stdout.
    let private outputDigest (name : string) (source : string) (algorithm : string) : IlMachineState * string =
        let terminalState =
            LinuxCoreLibFlavour.runOnLinuxFramework
                $"%s{name}%s{algorithm}.cs"
                (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
                (source.Replace ("ALGORITHM", algorithm))

        let output =
            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
            |> Seq.toArray

        terminalState, hex (SHA256.HashData output)

    /// The guest writes nothing if one of its own checks fails, and ends with the first byte of the
    /// digest.
    [<TestCase("SHA3_256", 2, "616af219d09ba19737a98c8fda9ba2f0a4fa25ddb263732f3bea6a95f61e7c4b")>]
    [<TestCase("SHA3_384", 185, "5eec267e089dff60d568865b7184f844f5564138ad392667295313a59c33af01")>]
    [<TestCase("SHA3_512", 78, "ddc8af02fda39de23c8bebd95ee65f11f79ad09fd9affce0a959c9614c524318")>]
    let ``digests through the EVP digest natives are the recorded ones``
        (algorithm : string, exitCode : int, output : string)
        : unit
        =
        let terminalState, digest =
            outputDigest "Sha3Digest" TestEvpDigestNatives.guestSource algorithm

        digest |> shouldEqual output
        terminalState.LatchedExitCode |> shouldEqual exitCode

    [<TestCase("SHA3_256", "37303220fd855ec91b9fe867e5cd097960addcf029aa23e20da0a11b282da796")>]
    [<TestCase("SHA3_384", "8310152e51fe0d8894f6fa09922078d084f5d8c037bc2ae3469ef22c00cf2483")>]
    [<TestCase("SHA3_512", "7a7492fd59e5bd413d545c9ba42f541c6b01d8cf5a0a41b18f82deac2f3a774f")>]
    let ``HMACs through the OpenSSL natives are the recorded ones`` (algorithm : string, output : string) : unit =
        let terminalState, digest =
            outputDigest "Sha3Hmac" TestHmacNatives.guestSource algorithm

        terminalState.LatchedExitCode |> shouldEqual 0
        digest |> shouldEqual output

    [<TestCase("SHA3_256", "fa20a9095aacb614906bb7a2a51a44b372a0a486359a4f576058ab4578532572")>]
    [<TestCase("SHA3_384", "71cdb63b528f9e827946ced5ed0fe012ef4287797c9d7eb9eeaef71c4849d47c")>]
    [<TestCase("SHA3_512", "8dc3962c17890ac997c142a864958c5316c10961a59cb0da311d03611b748130")>]
    let ``keys derived through the OpenSSL natives are the recorded ones``
        (algorithm : string, output : string)
        : unit
        =
        let terminalState, digest =
            outputDigest "Sha3Pbkdf2" TestPbkdf2Natives.guestSource algorithm

        terminalState.LatchedExitCode |> shouldEqual 0
        digest |> shouldEqual output
