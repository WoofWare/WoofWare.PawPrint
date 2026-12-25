namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// On which runtimes a guest case is parked. Each field is `None` where the case runs; where it is
/// parked, it says why, what would un-park it, and how the guest was verified to behave on real .NET.
type GuestParking =
    {
        /// The park on .NET 10.
        Net10 : string option
        /// The park on .NET 11.
        Net11 : string option
    }

[<RequireQualifiedAccess>]
module GuestParking =

    /// The case runs on every runtime.
    let nowhere : GuestParking =
        {
            Net10 = None
            Net11 = None
        }

    /// The case is parked on every runtime, for the same reason on each.
    let everywhere (reason : string) : GuestParking =
        {
            Net10 = Some reason
            Net11 = Some reason
        }

    /// Why the case is parked on `runtime`, or `None` if it runs there.
    let reasonOn (runtime : EmulatedRuntime) (parking : GuestParking) : string option =
        match runtime with
        | EmulatedRuntime.Net10 -> parking.Net10
        | EmulatedRuntime.Net11 -> parking.Net11

/// Building and running a case whose guest is in `sourcesImpure`.
[<RequireQualifiedAccess>]
module ImpureCase =

    /// The AppContext of a guest that emits code: `RuntimeFeature.IsDynamicCodeSupported` set, which
    /// PawPrint otherwise reports as false.
    let dynamicCodeSupported : AppContextProperties =
        AppContextProperties.ofMap (
            Map.ofList
                [
                    "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                ]
        )

    /// The guest `fileName` on the default kernel, seeding no AppContext properties, expected to exit
    /// with code 0, and asserting nothing about PawPrint's final state.
    let make (fileName : string) (oracle : OraclePolicy) : EndToEndTestCase =
        {
            FileName = fileName
            ExpectedReturnCode = 0
            KernelConfig = KernelConfig.Default
            AppContext = AppContextProperties.empty
            Oracle = oracle
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// A dynamic assembly's scope, which the guest named `name`.
    let dynamicScopeNamed (state : IlMachineState) (name : string) : EmitScope =
        state.TypeSystem._LoadedAssemblies.TryDynamicScope
            $"%s{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
        |> Option.defaultWith (fun () -> failwith $"the guest's dynamic assembly %s{name} is not loaded")

    /// Run `case` under PawPrint with its framework assemblies bound from `dotnetRuntimes`, the
    /// first directory holding an assembly's name winning, and on the real runtime too where the
    /// case's `Oracle` compares on this host. The real run binds from the host's own framework
    /// whatever `dotnetRuntimes` says.
    let runOn (dotnetRuntimes : ImmutableArray<string>) (case : EndToEndTestCase) : unit =
        // This fixture ends by reading an exit code off the terminating thread's
        // evaluation stack, which a guest that died of an escaping exception never
        // reaches -- so `ExpectsUnhandledException` has no meaning here, and a case
        // that set it would fail below whatever the oracle thought. Refused rather
        // than quietly ignored, because the field *is* consulted a few lines down
        // when the oracle runs, and a case could otherwise be compared as though the
        // declaration were honoured throughout.
        if case.ExpectsUnhandledException then
            failwith
                $"%s{case.FileName} sets ExpectsUnhandledException, which the impure harness cannot honour: it asserts an exit code, and a guest that threw has none. A case whose point is the escaping exception belongs in sourcesPure, whose fixture compares the two runtimes' exceptions instead."

        // Asked before the guest runs, so that a case which cannot be compared at all
        // fails on its declaration rather than after a full interpreted run.
        let comparesHere = OraclePolicy.comparesHere case

        if comparesHere then
            DifferentialOracle.assertComparable case

        let source =
            Assembly.getEmbeddedResourceAsString case.FileName typeof<RunResult>.Assembly

        let image = Roslyn.compile [ source ]

        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", case.FileName ]

        use _loggerFactoryResource = loggerFactory

        use peImage = new MemoryStream (image)

        let skipped : string option ref = ref None

        try
            let interpretGuest () =
                BoundedRun.run
                    loggerFactory
                    case.FileName
                    (Some case.FileName)
                    peImage
                    { HostConfig.Default dotnetRuntimes with
                        Guest =
                            { GuestConfig.Default dotnetRuntimes with
                                Kernel = case.KernelConfig
                                AppContext = case.AppContext
                            }
                    }

            // A case that is compared runs its oracle alongside the interpreted guest
            // rather than after it (see `DifferentialOracle.alongsideInterpreted`); one
            // that is not compared starts no second run at all.
            let realResult, pawPrintResult =
                if comparesHere then
                    // The case's own seed, environment overlay and standard streams
                    // drive the oracle too, exactly as they do for a `sourcesPure`
                    // case, so both runtimes see one description of a filesystem, of
                    // the variables the case names, and of the standard streams.
                    let realResult, pawPrintResult =
                        DifferentialOracle.alongsideInterpreted
                            (fun () ->
                                HostSendFile.runOracle
                                    case.FileName
                                    (fun () ->
                                        HostSocketFilter.runOracle
                                            case.FileName
                                            (fun () ->
                                                RealRuntime.executeWithSeed
                                                    case.KernelConfig.FileSystem
                                                    case.KernelConfig.Environment
                                                    case.KernelConfig.StandardStreams
                                                    [||]
                                                    image
                                            )
                                    )
                                |> Result.bind id
                            )
                            interpretGuest

                    match realResult with
                    | Ok realResult -> Some realResult, pawPrintResult
                    | Error reason ->
                        skipped.Value <- Some reason
                        None, pawPrintResult
                else
                    None, interpretGuest ()

            // Compared only once both runtimes have answered: a divergence is then
            // reported by `DifferentialOracle` with both answers side by side, which is
            // more use than this fixture's own one-sided failure on the PawPrint half.
            match realResult with
            | Some realResult ->
                DifferentialOracle.compareOutcomes
                    case.FileName
                    case.ExpectedReturnCode
                    case.ExpectsUnhandledException
                    realResult
                    pawPrintResult
            | None -> ()

            let terminalState =
                match ExpectRun.ended pawPrintResult with
                | RunOutcome.GuestUnhandledException (finalState, _, exn, _) ->
                    failwith $"Guest threw unhandled exception:\n%s{UnhandledExceptionReport.describe finalState exn}"
                | RunOutcome.Aborted (_, _, fatal, _) ->
                    let m = fatal.Message |> Option.defaultValue "<no message>"
                    failwith $"Guest aborted (%O{fatal.Code}): %s{m}"
                | RunOutcome.SignalTerminated (_, signal, _) ->
                    failwith $"Guest was terminated by POSIX signal %O{signal}"
                | RunOutcome.NormalExit (state, _, _) -> state
                | RunOutcome.ProcessExit (state, _, _) -> state

            terminalState.LatchedExitCode |> shouldEqual case.ExpectedReturnCode

            match case.AssertTerminalState with
            | None -> ()
            | Some assertion -> assertion terminalState
        with _ ->
            LoggerFactory.writeToTestOutput messages

            reraise ()

        // Last, so that a skip says PawPrint's own run passed everything above.
        match skipped.Value with
        | None -> ()
        | Some reason -> Assert.Ignore reason

    /// Run `case` under PawPrint on the pinned pack of its kernel's flavour, and on the real runtime
    /// too where the case's `Oracle` compares on this host; fails unless each run ends as the case says.
    let run (case : EndToEndTestCase) : unit =
        runOn
            (FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf case.KernelConfig.UnixPlatform)
                GuestApplication.InMemory)
            case

/// One case of the impure fixture, and where it is parked. The case's expected ending is its ending
/// on every runtime.
type ImpureRegistration =
    {
        Case : EndToEndTestCase
        Parking : GuestParking
    }

/// The impure fixture's cases on one runtime.
type ImpureCasesOnRuntime =
    {
        /// The cases that run under PawPrint on this runtime.
        Run : EndToEndTestCase list
        /// The cases PawPrint is not expected to run correctly on this runtime, each with its
        /// `GuestParking` reason.
        Parked : (EndToEndTestCase * string) list
    }

[<RequireQualifiedAccess>]
module ImpureRegistration =

    /// `case`, run on every runtime.
    let runs (case : EndToEndTestCase) : ImpureRegistration =
        {
            Case = case
            Parking = GuestParking.nowhere
        }

    /// `case`, parked on every runtime for `reason`.
    let parkedEverywhere (reason : string) (case : EndToEndTestCase) : ImpureRegistration =
        {
            Case = case
            Parking = GuestParking.everywhere reason
        }

    /// Which of `registrations` run on `runtime`, and which are parked there, each in the order given.
    let onRuntime (runtime : EmulatedRuntime) (registrations : ImpureRegistration list) : ImpureCasesOnRuntime =
        {
            Run =
                registrations
                |> List.filter (fun registration -> (GuestParking.reasonOn runtime registration.Parking).IsNone)
                |> List.map _.Case
            Parked =
                registrations
                |> List.choose (fun registration ->
                    GuestParking.reasonOn runtime registration.Parking
                    |> Option.map (fun reason -> registration.Case, reason)
                )
        }
