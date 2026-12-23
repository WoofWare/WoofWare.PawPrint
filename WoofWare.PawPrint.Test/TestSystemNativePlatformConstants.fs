namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The `libSystem.Native` entry points whose answer depends on the platform alone: no system call
/// with an effect, and no state of the process.
///
/// Each platform's answers are written out here as a table. This machine's own shim is held to its
/// flavour's column, and a guest on each platform is held to that platform's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSystemNativePlatformConstants =

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_FcntlCanGetSetPipeSz")>]
    extern int private hostFcntlCanGetSetPipeSz()

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetOSArchitecture")>]
    extern int private hostGetOSArchitecture()

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_MapTcpState")>]
    extern int private hostMapTcpState(int tcpState)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_SysConf", SetLastError = true)>]
    extern int64 private hostSysConf(int name)

    /// What one flavour's shim answers, whatever architecture it was built for.
    type private FlavourAnswers =
        {
            CanGetSetPipeSize : int
            /// The answer for each kernel TCP state from 0 to 12.
            TcpStates : int list
            StopSignal : int
            InvalidArgument : int
        }

    let private flavourAnswers (flavour : SimulatedUnixFlavour) : FlavourAnswers =
        match flavour with
        | SimulatedUnixFlavour.Linux ->
            {
                CanGetSetPipeSize = 1
                TcpStates = [ 0 ; 5 ; 3 ; 4 ; 6 ; 7 ; 11 ; 9 ; 8 ; 10 ; 2 ; 9 ; 0 ]
                StopSignal = 19
                InvalidArgument = 22
            }
        | SimulatedUnixFlavour.Darwin ->
            {
                CanGetSetPipeSize = 0
                TcpStates = [ 1 ; 2 ; 3 ; 4 ; 5 ; 8 ; 6 ; 9 ; 0 ; 7 ; 11 ; 0 ; 0 ]
                StopSignal = 17
                InvalidArgument = 22
            }

    /// A guest that exits 0 if its platform answers as `answers`, `architecture` and `pageSize` say,
    /// and otherwise with a number naming the first answer that differs.
    let private guest (answers : FlavourAnswers) (architecture : Architecture) (pageSize : int) : string =
        let tcpStates = answers.TcpStates |> List.map string<int> |> String.concat ", "

        $$"""
using System;
using System.Runtime.InteropServices;

class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_FcntlCanGetSetPipeSz();
    [DllImport("libSystem.Native")] static extern int SystemNative_GetOSArchitecture();
    [DllImport("libSystem.Native")] static extern int SystemNative_MapTcpState(int tcpState);
    [DllImport("libSystem.Native", SetLastError = true)] static extern long SystemNative_SysConf(int name);

    static int Main(string[] args)
    {
        if (SystemNative_FcntlCanGetSetPipeSz() != {{answers.CanGetSetPipeSize}}) return 1;

        if (SystemNative_GetOSArchitecture() != {{int<Architecture> architecture}}) return 2;
        if ((int)RuntimeInformation.OSArchitecture != {{int<Architecture> architecture}}) return 3;

        int[] tcpStates = { {{tcpStates}} };
        for (int i = 0; i < tcpStates.Length; i++)
        {
            if (SystemNative_MapTcpState(i) != tcpStates[i]) return 100 + i;
        }
        if (SystemNative_MapTcpState(-1) != 0) return 4;

        if (SystemNative_SysConf(2) != {{pageSize}}) return 5;
        if (Environment.SystemPageSize != {{pageSize}}) return 6;

        if (SystemNative_SysConf(3) != -1) return 7;
        if (Marshal.GetLastPInvokeError() != {{answers.InvalidArgument}}) return 8;

        return 0;
    }
}
"""

    let private platforms : TestCaseData list =
        [
            TestCaseData(SimulatedUnixPlatform.linuxX64, Architecture.X64, 4096).SetArgDisplayNames "linux-x64"
            TestCaseData(SimulatedUnixPlatform.linuxArm64, Architecture.Arm64, 4096).SetArgDisplayNames "linux-arm64"
            TestCaseData(SimulatedUnixPlatform.macOsArm64, Architecture.Arm64, 16384).SetArgDisplayNames "osx-arm64"
        ]

    /// Runs `source` as a guest on `platform`.
    let private run (platform : SimulatedUnixPlatform) (source : string) : RunOutcome =
        let image = Roslyn.compile [ source ]
        let name = "SystemNativePlatformConstants.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        BoundedRun.run
            loggerFactory
            name
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                    }
            }
        |> ExpectRun.ended

    let private shouldExitWith (expected : int) (outcome : RunOutcome) : unit =
        match outcome with
        | RunOutcome.NormalExit (state, _, _)
        | RunOutcome.ProcessExit (state, _, _) -> state.LatchedExitCode |> shouldEqual expected
        | other -> failwith $"expected the guest to terminate cleanly, got %O{other}"

    [<TestCaseSource(nameof platforms)>]
    let ``a guest is told its platform's constants``
        (platform : SimulatedUnixPlatform)
        (architecture : Architecture)
        (pageSize : int)
        : unit
        =
        guest (flavourAnswers (SimulatedUnixPlatform.flavour platform)) architecture pageSize
        |> run platform
        |> shouldExitWith 0

    /// A guest that exits with the platform's `SIGSTOP`.
    let private stopSignalGuest : string =
        """
using System.Runtime.InteropServices;

class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_GetPlatformSIGSTOP();

    static int Main(string[] args) => SystemNative_GetPlatformSIGSTOP();
}
"""

    /// Only .NET 11's shim exports `SystemNative_GetPlatformSIGSTOP`, so on .NET 10 the call is
    /// refused rather than answered.
    [<TestCaseSource(nameof platforms)>]
    let ``a guest is told the stop signal by the runtime that can tell it``
        (platform : SimulatedUnixPlatform)
        (_ : Architecture)
        (_ : int)
        : unit
        =
        match FrameworkUnderTest.runtime () with
        | EmulatedRuntime.Net11 ->
            run platform stopSignalGuest
            |> shouldExitWith (flavourAnswers (SimulatedUnixPlatform.flavour platform)).StopSignal
        | EmulatedRuntime.Net10 ->
            let refusal =
                Assert.Throws<GuestFailureException> (fun () -> run platform stopSignalGuest |> ignore<RunOutcome>)

            refusal.Message |> shouldContainText "exports no such function"

    /// `sysconf(_SC_CLK_TCK)` is the kernel's to state, and it does not.
    [<Test>]
    let ``the clock tick rate is refused`` () : unit =
        let source =
            """
using System.Runtime.InteropServices;

class Program
{
    [DllImport("libSystem.Native")] static extern long SystemNative_SysConf(int name);

    static int Main(string[] args) => (int)SystemNative_SysConf(1);
}
"""

        let refusal =
            Assert.Throws<GuestFailureException> (fun () ->
                run SimulatedUnixPlatform.linuxX64 source |> ignore<RunOutcome>
            )

        refusal.Message |> shouldContainText "_SC_CLK_TCK"

    /// The table against this machine's own shim: .NET 10's, which this test process loads.
    [<Test>]
    let ``this host's shim answers as the table says`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let answers = flavourAnswers flavour

            hostFcntlCanGetSetPipeSz () |> shouldEqual answers.CanGetSetPipeSize

            hostGetOSArchitecture ()
            |> shouldEqual (int<Architecture> RuntimeInformation.OSArchitecture)

            List.init answers.TcpStates.Length hostMapTcpState
            |> shouldEqual answers.TcpStates

            hostMapTcpState -1 |> shouldEqual 0

            hostSysConf 2 |> shouldEqual (int64<int> Environment.SystemPageSize)

            hostSysConf 3 |> shouldEqual -1L
            Marshal.GetLastPInvokeError () |> shouldEqual answers.InvalidArgument
        )

    type private GetPlatformSigStop = delegate of unit -> int32

    /// The stop signal's row against .NET 11's `libSystem.Native` on this host.
    [<Test>]
    let ``.NET 11's shim on this host reports the table's stop signal`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let directory =
                FrameworkUnderTest.requireSharedFrameworkDirectoryOf EmulatedRuntime.Net11

            let file =
                match flavour with
                | SimulatedUnixFlavour.Darwin -> "libSystem.Native.dylib"
                | SimulatedUnixFlavour.Linux -> "libSystem.Native.so"

            let library = NativeLibrary.Load (Path.Combine (directory, file))

            let native =
                NativeLibrary.GetExport (library, "SystemNative_GetPlatformSIGSTOP")
                |> Marshal.GetDelegateForFunctionPointer<GetPlatformSigStop>

            native.Invoke () |> shouldEqual (flavourAnswers flavour).StopSignal
        )

    [<Test>]
    let ``every TCP state converts as this host's shim converts it`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let platform = HostPlatform.platformOf flavour

            for state in [ Int32.MinValue ; Int32.MaxValue ] @ [ -300 .. 300 ] do
                (state, TcpStatePal.ofPlatform platform state)
                |> shouldEqual (state, hostMapTcpState state)
        )
