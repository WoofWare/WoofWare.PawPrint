namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.DeterministicCrypto
open WoofWare.PawPrint

/// The HMAC context behind the OpenSSL HMAC natives, held to what OpenSSL's contract permits.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHmacRegistry =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private ascii (s : string) : byte[] = Text.Encoding.ASCII.GetBytes s

    let private handle : HmacCtxHandle = HmacCtxHandle 7L

    [<Test>]
    let ``a finalised context refuses everything but a reset`` () : unit =
        let key = ascii "key"
        let message = ImmutableArray.CreateRange (ascii "message")

        let _, finalised =
            HmacContext.Running (HmacState.create DigestAlgorithm.Sha256 (ImmutableArray.CreateRange key))
            |> HmacContext.update "update" handle message
            |> HmacContext.finalise "final" handle

        let refused (operation : string) (f : unit -> unit) : unit =
            let exn = Assert.Throws<Exception> (fun () -> f ())
            exn.Message |> shouldContainText operation
            exn.Message |> shouldContainText (string<HmacCtxHandle> handle)

        refused
            "CryptoNative_HmacUpdate"
            (fun () ->
                HmacContext.update "CryptoNative_HmacUpdate" handle message finalised
                |> ignore<HmacContext>
            )

        refused
            "CryptoNative_HmacFinal"
            (fun () ->
                HmacContext.finalise "CryptoNative_HmacFinal" handle finalised
                |> ignore<ImmutableArray<byte> * HmacContext>
            )

        let answer, _ =
            HmacContext.reset finalised
            |> HmacContext.update "update" handle message
            |> HmacContext.finalise "final" handle

        hex answer |> shouldEqual (hex (HMACSHA256.HashData (key, ascii "message")))
