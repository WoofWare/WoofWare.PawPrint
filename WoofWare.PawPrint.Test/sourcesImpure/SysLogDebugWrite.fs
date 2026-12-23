namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SysLogDebugWrite.cs`.
[<ImpureGuests>]
module SysLogDebugWrite =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs
                { ImpureCase.make "SysLogDebugWrite.cs" OraclePolicy.Never with
                    AssertTerminalState =
                        Some (fun state ->
                            let entry (level : SystemLogLevel) (message : string) : SystemLogLevel * byte list =
                                level, List.ofArray (Text.Encoding.UTF8.GetBytes message)

                            state.Kernel.SystemLog
                            |> Seq.map (fun e -> e.Level, List.ofSeq (UnixByteString.toBytes e.Message))
                            |> List.ofSeq
                            |> shouldEqual
                                [
                                    entry SystemLogLevel.Debug "plain"
                                    entry SystemLogLevel.Debug "line\n"
                                    // `Debug.IndentSize` defaults to four.
                                    entry SystemLogLevel.Debug "    indented"
                                    entry SystemLogLevel.Debug "\n"
                                    entry SystemLogLevel.Debug ""
                                    entry SystemLogLevel.Error "raw error"
                                    entry SystemLogLevel.Emergency "raw emergency"
                                    entry SystemLogLevel.Informational "raw info"
                                    SystemLogLevel.Debug,
                                    [ byte 'r' ; byte 'a' ; byte 'w' ; byte ' ' ; 0xFFuy ; 0xE9uy ]
                                ]

                            // syslog(3) writes to neither standard stream unless
                            // `openlog` asked for LOG_PERROR, which CoreLib never does.
                            state.Kernel.OutputLog |> Seq.toList |> shouldEqual []
                        )
                }
        ]
