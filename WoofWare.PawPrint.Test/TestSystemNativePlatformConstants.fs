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

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetDomainSocketSizes")>]
    extern void private hostGetDomainSocketSizes(int& pathOffset, int& pathSize, int& addressSize)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetControlMessageBufferSize")>]
    extern int private hostGetControlMessageBufferSize(int isIPv4, int isIPv6)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetDeviceIdentifiers")>]
    extern void private hostGetDeviceIdentifiers(uint64 dev, uint32& majorNumber, uint32& minorNumber)

    /// What one flavour's shim answers, whatever architecture it was built for.
    type private FlavourAnswers =
        {
            CanGetSetPipeSize : int
            /// The answer for each kernel TCP state from 0 to 12.
            TcpStates : int list
            StopSignal : int
            InvalidArgument : int
            /// The offset of `sun_path` in `struct sockaddr_un`, its size, and the whole struct's.
            DomainSocketSizes : int * int * int
            /// The room for control messages for neither family, for IPv4, for IPv6 and for both.
            ControlMessageSizes : int list
            /// The major and minor number of each of `devices`.
            DeviceIdentifiers : (uint32 * uint32) list
        }

    /// Values of `dev_t`, each byte of the third being different from the rest.
    let private devices : uint64 list =
        [ 0UL ; 0x103UL ; 0x0123456789ABCDEFUL ; UInt64.MaxValue ]

    let private flavourAnswers (flavour : SimulatedUnixFlavour) : FlavourAnswers =
        match flavour with
        | SimulatedUnixFlavour.Linux ->
            {
                CanGetSetPipeSize = 1
                TcpStates = [ 0 ; 5 ; 3 ; 4 ; 6 ; 7 ; 11 ; 9 ; 8 ; 10 ; 2 ; 9 ; 0 ]
                StopSignal = 19
                InvalidArgument = 22
                DomainSocketSizes = 2, 108, 110
                ControlMessageSizes = [ 0 ; 32 ; 40 ; 72 ]
                DeviceIdentifiers =
                    [
                        0u, 0u
                        1u, 3u
                        0x01234BCDu, 0x56789AEFu
                        UInt32.MaxValue, UInt32.MaxValue
                    ]
            }
        | SimulatedUnixFlavour.Darwin ->
            {
                CanGetSetPipeSize = 0
                TcpStates = [ 1 ; 2 ; 3 ; 4 ; 5 ; 8 ; 6 ; 9 ; 0 ; 7 ; 11 ; 0 ; 0 ]
                StopSignal = 17
                InvalidArgument = 22
                DomainSocketSizes = 2, 104, 106
                ControlMessageSizes = [ 0 ; 24 ; 32 ; 56 ]
                DeviceIdentifiers = [ 0u, 0u ; 0u, 0x103u ; 0x89u, 0xABCDEFu ; 0xFFu, 0xFFFFFFu ]
            }

    /// A guest that exits 0 if its platform answers as `answers`, `architecture` and `pageSize` say,
    /// and otherwise with a number naming the first answer that differs.
    let private guest (answers : FlavourAnswers) (architecture : Architecture) (pageSize : int) : string =
        let tcpStates = answers.TcpStates |> List.map string<int> |> String.concat ", "
        let pathOffset, pathSize, addressSize = answers.DomainSocketSizes

        let controlMessageSizes =
            answers.ControlMessageSizes |> List.map string<int> |> String.concat ", "

        let devices, majors, minors =
            List.zip devices answers.DeviceIdentifiers
            |> List.map (fun (device, (major, minor)) -> $"%d{device}UL", $"%d{major}u", $"%d{minor}u")
            |> List.unzip3
            |> fun (a, b, c) -> String.concat ", " a, String.concat ", " b, String.concat ", " c

        $$"""
using System;
using System.Runtime.InteropServices;

unsafe class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_FcntlCanGetSetPipeSz();
    [DllImport("libSystem.Native")] static extern void SystemNative_GetDomainSocketSizes(int* pathOffset, int* pathSize, int* addressSize);
    [DllImport("libSystem.Native")] static extern int SystemNative_GetControlMessageBufferSize(int isIPv4, int isIPv6);
    [DllImport("libSystem.Native")] static extern void SystemNative_GetDeviceIdentifiers(ulong dev, uint* majorNumber, uint* minorNumber);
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
        if (SystemNative_SysConf(1) != 100) return 9;

        int pathOffset, pathSize, addressSize;
        SystemNative_GetDomainSocketSizes(&pathOffset, &pathSize, &addressSize);
        if (pathOffset != {{pathOffset}}) return 10;
        if (pathSize != {{pathSize}}) return 11;
        if (addressSize != {{addressSize}}) return 12;

        int[] controlMessageSizes = { {{controlMessageSizes}} };
        for (int i = 0; i < controlMessageSizes.Length; i++)
        {
            // Any number but 0 asks for a family.
            if (SystemNative_GetControlMessageBufferSize(-(i & 1), i & 2) != controlMessageSizes[i]) return 20 + i;
        }

        ulong[] devices = { {{devices}} };
        uint[] majors = { {{majors}} };
        uint[] minors = { {{minors}} };
        for (int i = 0; i < devices.Length; i++)
        {
            uint major, minor;
            SystemNative_GetDeviceIdentifiers(devices[i], &major, &minor);
            if (major != majors[i]) return 30 + i;
            if (minor != minors[i]) return 40 + i;
        }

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

            hostSysConf 1 |> shouldEqual 100L

            let mutable pathOffset = 0
            let mutable pathSize = 0
            let mutable addressSize = 0
            hostGetDomainSocketSizes (&pathOffset, &pathSize, &addressSize)

            (pathOffset, pathSize, addressSize) |> shouldEqual answers.DomainSocketSizes

            [ 0, 0 ; -1, 0 ; 0, 2 ; -1, 2 ]
            |> List.map hostGetControlMessageBufferSize
            |> shouldEqual answers.ControlMessageSizes

            devices
            |> List.map (fun device ->
                let mutable major = 0u
                let mutable minor = 0u
                hostGetDeviceIdentifiers (device, &major, &minor)
                major, minor
            )
            |> shouldEqual answers.DeviceIdentifiers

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
