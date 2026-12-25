namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open FsUnitTyped
open Microsoft.CodeAnalysis
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// How the driver terminated under PawPrint.
[<RequireQualifiedAccess>]
type FabricatedOutcome =
    /// The guest ran to completion and returned this exit code.
    | Exited of int
    /// PawPrint refused to run the guest, or failed while running it. Most of PawPrint's refusals
    /// are `failwith`s that escape `Program.run`; the outcomes it reports rather than throws are
    /// raised here instead, so that every failure carries the captured log to the test's output and a caller
    /// has one case to match on.
    | Failed of exn

/// Runs a guest whose IL no C# source can spell: a fabricated assembly (built with
/// `PersistedAssemblyBuilder`, so its method bodies are whatever IL the fixture emits) plus a
/// Roslyn-compiled C# driver that calls into it.
[<RequireQualifiedAccess>]
module FabricatedGuest =

    /// Lay `fabricated` and a driver compiled against `references` side by side in a fresh directory,
    /// and hand `run` that directory, the driver's path and the driver's image. The directory is
    /// removed afterwards.
    let private laidOutReferencing
        (references : MetadataReference list)
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        (run : string -> string -> byte[] -> 'a)
        : 'a
        =
        let driver =
            Roslyn.compileAssembly driverName OutputKind.ConsoleApplication references [ driverSource ]

        let tempDir = Path.Combine (Path.GetTempPath (), Path.GetRandomFileName ())
        Directory.CreateDirectory tempDir |> ignore<DirectoryInfo>

        try
            File.WriteAllBytes (Path.Combine (tempDir, $"%s{fabricatedName}.dll"), fabricated)
            let driverPath = Path.Combine (tempDir, $"%s{driverName}.dll")
            File.WriteAllBytes (driverPath, driver)
            run tempDir driverPath driver
        finally
            try
                if Directory.Exists tempDir then
                    Directory.Delete (tempDir, true)
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

    /// `laidOutReferencing` the fabricated assembly itself.
    let private laidOut
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        (run : string -> string -> byte[] -> 'a)
        : 'a
        =
        laidOutReferencing
            [ MetadataReference.CreateFromImage (ImmutableArray.CreateRange fabricated) ]
            fabricatedName
            fabricated
            driverName
            driverSource
            run

    /// What the driver at `driverPath` binds from on `platform`: the framework under test, and the
    /// fabricated assembly beside it.
    let private assembliesOn (platform : SimulatedUnixPlatform) (driverPath : string) : TrustedPlatformAssemblies =
        FrameworkUnderTest.assembliesFor
            (GuestFramework.PinnedPackOf platform)
            (GuestApplication.DirectoryWithoutDepsJson (Path.GetDirectoryName driverPath, Path.GetFileName driverPath))

    /// `assembliesOn` the default platform.
    let private assemblies (driverPath : string) : TrustedPlatformAssemblies =
        assembliesOn KernelConfig.Default.UnixPlatform driverPath

    /// PawPrint's final state for a run that exited, or the failure of one that did not, with the
    /// captured log written to the test's output when there is one.
    let private exitedOnPawPrint
        (messages : unit -> 'message list)
        (run : unit -> RunEnd)
        : Result<IlMachineState, exn>
        =
        try
            let outcome = run ()
            FrameworkUnderTest.assertOutcomeServes outcome

            match ExpectRun.ended outcome with
            | RunOutcome.NormalExit (state, _, _)
            | RunOutcome.ProcessExit (state, _, _) -> Ok state
            | RunOutcome.GuestUnhandledException (finalState, _, exn, _) ->
                failwith $"guest threw:\n%s{UnhandledExceptionReport.describe finalState exn}"
            | RunOutcome.Aborted (_, _, fatal, _) ->
                let message = fatal.Message |> Option.defaultValue "<none>"
                failwith $"guest aborted (%O{fatal.Code}): %s{message}"
            | RunOutcome.SignalTerminated (_, signal, _) -> failwith $"guest was signalled: %O{signal}"
        with e ->
            LoggerFactory.writeToTestOutput messages

            Error e

    /// PawPrint's outcome for a run, with every failure caught, and the captured log written to
    /// the test's output when there is one.
    let private onPawPrint (messages : unit -> 'message list) (run : unit -> RunEnd) : FabricatedOutcome =
        match exitedOnPawPrint messages run with
        | Ok state -> FabricatedOutcome.Exited state.LatchedExitCode
        | Error e -> FabricatedOutcome.Failed e

    /// Run the driver at `driverPath`, whose image is `driver`, on both runtimes, PawPrint's seeding
    /// `System.AppContext` with `appContext`. The real runtime runs with its defaults.
    let private bothUnder
        (appContext : AppContextProperties)
        (_directory : string)
        (driverPath : string)
        (driver : byte[])
        : RealRuntimeResult * FabricatedOutcome
        =
        let onHost = RealRuntime.executeAssemblyInPlace [||] driverPath

        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "entry_assembly", driverPath ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (driver)

        let onPawPrint =
            onPawPrint
                messages
                (fun () ->
                    Program.run
                        loggerFactory
                        (Some driverPath)
                        peImage
                        (let host = HostConfig.Default (assemblies driverPath)

                         { host with
                             Guest =
                                 { host.Guest with
                                     AppContext = appContext
                                 }
                         })
                )

        onHost, onPawPrint

    /// Lay `fabricated` and a driver compiled against it side by side on disk, and run the driver
    /// on both runtimes, PawPrint's seeding `System.AppContext` with `appContext`. The real runtime
    /// runs with its defaults.
    let runOnBothUnder
        (appContext : AppContextProperties)
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        : RealRuntimeResult * FabricatedOutcome
        =
        laidOut fabricatedName fabricated driverName driverSource (bothUnder appContext)

    /// Lay `fabricated` and a driver compiled against it side by side on disk, and run the driver
    /// on both runtimes.
    let runOnBoth
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        : RealRuntimeResult * FabricatedOutcome
        =
        runOnBothUnder AppContextProperties.empty fabricatedName fabricated driverName driverSource

    /// Run the driver on PawPrint alone, on `platform`'s kernel and the pack of its flavour, for a
    /// guest whose answer depends on the CoreLib's architecture.
    let runOnPawPrintOn
        (platform : SimulatedUnixPlatform)
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        : FabricatedOutcome
        =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        laidOut
            fabricatedName
            fabricated
            driverName
            driverSource
            (fun tempDir driverPath driver ->
                let messages, loggerFactory =
                    LoggerFactory.makeTestWithProperties [ "entry_assembly", driverPath ]

                use _loggerFactoryResource = loggerFactory
                use peImage = new MemoryStream (driver)
                let trusted = assembliesOn platform driverPath

                onPawPrint
                    messages
                    (fun () ->
                        Program.run
                            loggerFactory
                            (Some driverPath)
                            peImage
                            { HostConfig.Default trusted with
                                Guest =
                                    { GuestConfig.Default trusted with
                                        Kernel =
                                            { KernelConfig.Default with
                                                UnixPlatform = platform
                                            }
                                    }
                            }
                    )
            )

    /// Run the driver on PawPrint alone, giving up after `maxSteps` interpreted steps. For a guest
    /// the real runtime cannot usefully run, and which PawPrint might never finish.
    let runOnPawPrintBounded
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        (maxSteps : int64)
        : FabricatedOutcome
        =
        laidOut
            fabricatedName
            fabricated
            driverName
            driverSource
            (fun tempDir driverPath driver ->
                let messages, loggerFactory =
                    LoggerFactory.makeTestWithProperties [ "entry_assembly", driverPath ]

                use _loggerFactoryResource = loggerFactory
                use peImage = new MemoryStream (driver)

                onPawPrint
                    messages
                    (fun () ->
                        BoundedRun.runWith
                            loggerFactory
                            maxSteps
                            driverName
                            (Some driverPath)
                            peImage
                            (HostConfig.Default (assemblies driverPath))
                    )
            )

    /// Run the driver on PawPrint alone, and return the machine as it stood when the guest exited.
    /// A run that does not exit fails, with PawPrint's log written to the test's output.
    let finalStateOnPawPrint
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        : IlMachineState
        =
        laidOut
            fabricatedName
            fabricated
            driverName
            driverSource
            (fun tempDir driverPath driver ->
                let messages, loggerFactory =
                    LoggerFactory.makeTestWithProperties [ "entry_assembly", driverPath ]

                use _loggerFactoryResource = loggerFactory
                use peImage = new MemoryStream (driver)

                let exited =
                    exitedOnPawPrint
                        messages
                        (fun () ->
                            Program.run
                                loggerFactory
                                (Some driverPath)
                                peImage
                                (HostConfig.Default (assemblies driverPath))
                        )

                match exited with
                | Error e -> raise (Exception ("PawPrint did not run the guest to completion", e))
                | Ok state -> state
            )

    /// Run the driver on PawPrint alone, and return what it wrote to stdout. A run that does not
    /// exit, or exits nonzero, fails, with PawPrint's log written to the test's output.
    let stdoutOnPawPrint
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        : string
        =
        let state = finalStateOnPawPrint fabricatedName fabricated driverName driverSource

        let stdout =
            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
            |> Seq.toArray
            |> Text.Encoding.UTF8.GetString

        if state.LatchedExitCode <> 0 then
            failwith $"the guest exited %d{state.LatchedExitCode}; its stdout was:\n%s{stdout}"

        stdout

    /// Require that the runtimes agree on the exit code, and that it is `expectedOnHost`.
    let private requireAgreement
        (expectedOnHost : int)
        (onHost : RealRuntimeResult, onPawPrint : FabricatedOutcome)
        : unit
        =
        let expected =
            match onHost with
            | RealRuntimeResult.NormalExit code -> code
            | other -> failwith $"real runtime did not exit normally: %O{other}"

        expected |> shouldEqual expectedOnHost

        match onPawPrint with
        | FabricatedOutcome.Exited code -> code |> shouldEqual expected
        | FabricatedOutcome.Failed e -> raise (Exception ("PawPrint did not run the guest to completion", e))

    /// Run the driver on both runtimes and require they agree on the exit code.
    ///
    /// `expectedOnHost` is asserted against the real runtime as well as compared with PawPrint, so
    /// a fabrication that stopped exercising the shape it was written for fails here rather than
    /// passing vacuously with both runtimes agreeing on the wrong thing.
    let run
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        (expectedOnHost : int)
        : unit
        =
        runOnBoth fabricatedName fabricated driverName driverSource
        |> requireAgreement expectedOnHost

    /// As `run`, for an image that Roslyn will not open: the driver is compiled without a reference to
    /// the fabricated assembly, and so must load it by name.
    let runLoadedByName
        (fabricatedName : string)
        (fabricated : byte[])
        (driverName : string)
        (driverSource : string)
        (expectedOnHost : int)
        : unit
        =
        laidOutReferencing [] fabricatedName fabricated driverName driverSource (bothUnder AppContextProperties.empty)
        |> requireAgreement expectedOnHost
