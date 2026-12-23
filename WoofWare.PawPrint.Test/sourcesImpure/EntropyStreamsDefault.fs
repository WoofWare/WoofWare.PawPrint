namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `EntropyStreamsDefault.cs`.
[<ImpureGuests>]
module EntropyStreamsDefault =

    let registrations () : ImpureRegistration list =
        [
            // The replay contract for the two random entry points: under
            // the default configuration these bytes are what every run
            // hands the guest. The guest's header says what each row reads. A
            // change here changes every `Guid.NewGuid` and `new Random()`
            // a recorded trace observed, so it is never a test to update
            // in passing.
            ImpureRegistration.runs
                { ImpureCase.make "EntropyStreamsDefault.cs" OraclePolicy.Never with
                    AssertTerminalState =
                        Some (fun state ->
                            let hex =
                                OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                                |> Seq.map (fun (b : byte) -> b.ToString "x2")
                                |> String.concat ""

                            // One row per thing the guest emits, in its order.
                            let rows =
                                [ 16 ; 8 ; 24 ; 24 ; 16 ]
                                |> List.mapFold
                                    (fun (offset : int) (bytes : int) ->
                                        hex.Substring (offset, 2 * bytes), offset + 2 * bytes
                                    )
                                    0
                                |> fst

                            hex.Length |> shouldEqual (2 * 88)

                            // Each row is reproduced outside PawPrint by
                            // docs/plans/2026-08-23-posix-kernel-extraction/entropy-streams-default.py,
                            // from the pool's splitmix64 at `UnixSystem.defaultEntropySeed`,
                            // glibc's lrand48 after `srand48(0)` (the clock starts
                            // at the epoch and has not reached a second), and
                            // CoreLib's xoshiro256**.
                            rows
                            |> shouldEqual
                                [
                                    // `Guid.NewGuid()`: the pool's first 16 bytes.
                                    "21a2be4a9ff6b04c8989142347031794"
                                    // `new Random()`, then `Next()` twice: seeded with
                                    // the pool's next 32 bytes XOR lrand48.
                                    "84047026f637fd28"
                                    // `SystemNative_GetCryptographicallySecureRandomBytes`
                                    "e4a7fbf850d15909ea9edb3cf11673a9680052f95882cd74"
                                    // `SystemNative_GetNonCryptographicallySecureRandomBytes`
                                    "3190ca8ed60c980af5341a9ba230b2ffb265b8fe253fd6fe"
                                    // `Guid.NewGuid()`
                                    "05394f5285586f49b6b2a36c38561daf"
                                ]
                        )
                }
        ]
