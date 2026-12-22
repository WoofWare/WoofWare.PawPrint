namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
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

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetControlMessageBufferSize")>]
    extern int private hostGetControlMessageBufferSize(int isIPv4, int isIPv6)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetDeviceIdentifiers")>]
    extern void private hostGetDeviceIdentifiers(uint64 dev, uint32& majorNumber, uint32& minorNumber)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetDomainSocketSizes")>]
    extern void private hostGetDomainSocketSizes(int& pathOffset, int& pathSize, int& addressSize)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_GetOSArchitecture")>]
    extern int private hostGetOSArchitecture()

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_MapTcpState")>]
    extern int private hostMapTcpState(int tcpState)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_SysConf", SetLastError = true)>]
    extern int64 private hostSysConf(int name)

    /// A device number each of whose hexadecimal digits is distinct, so that a field taken from the
    /// wrong bits reads as the wrong number.
    let private device : uint64 = 0x123456789ABCDEF0UL

    /// What one flavour's shim answers, whatever architecture it was built for.
    type private FlavourAnswers =
        {
            CanGetSetPipeSize : int
            /// For no address family, IPv4, IPv6, and both.
            ControlMessageBufferSizes : int * int * int * int
            /// The major and minor numbers of `device`.
            DeviceIdentifiers : uint32 * uint32
            /// The path's offset, the path's size, and the whole address's size.
            DomainSocketSizes : int * int * int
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
                ControlMessageBufferSizes = (0, 32, 40, 72)
                DeviceIdentifiers = (0x12345CDEu, 0x6789ABF0u)
                DomainSocketSizes = (2, 108, 110)
                TcpStates = [ 0 ; 5 ; 3 ; 4 ; 6 ; 7 ; 11 ; 9 ; 8 ; 10 ; 2 ; 9 ; 0 ]
                StopSignal = 19
                InvalidArgument = 22
            }
        | SimulatedUnixFlavour.Darwin ->
            {
                CanGetSetPipeSize = 0
                ControlMessageBufferSizes = (0, 24, 32, 56)
                DeviceIdentifiers = (0x9Au, 0xBCDEF0u)
                DomainSocketSizes = (2, 104, 106)
                TcpStates = [ 1 ; 2 ; 3 ; 4 ; 5 ; 8 ; 6 ; 9 ; 0 ; 7 ; 11 ; 0 ; 0 ]
                StopSignal = 17
                InvalidArgument = 22
            }

    /// Clock ticks per second on every platform: `sysconf(_SC_CLK_TCK)`.
    let private clockTicks : int64 = 100L

    /// A guest that exits 0 if its platform answers as `answers`, `architecture` and `pageSize` say,
    /// and otherwise with a number naming the first answer that differs.
    let private guest (answers : FlavourAnswers) (architecture : Architecture) (pageSize : int) : string =
        let noFamily, ipv4, ipv6, bothFamilies = answers.ControlMessageBufferSizes
        let major, minor = answers.DeviceIdentifiers
        let pathOffset, pathSize, addressSize = answers.DomainSocketSizes
        let tcpStates = answers.TcpStates |> List.map string<int> |> String.concat ", "

        $$"""
using System;
using System.Runtime.InteropServices;

unsafe class Program
{
    [DllImport("libSystem.Native")] static extern int SystemNative_FcntlCanGetSetPipeSz();
    [DllImport("libSystem.Native")] static extern int SystemNative_GetControlMessageBufferSize(int isIPv4, int isIPv6);
    [DllImport("libSystem.Native")] static extern void SystemNative_GetDeviceIdentifiers(ulong dev, uint* major, uint* minor);
    [DllImport("libSystem.Native")] static extern void SystemNative_GetDomainSocketSizes(int* pathOffset, int* pathSize, int* addressSize);
    [DllImport("libSystem.Native")] static extern int SystemNative_GetOSArchitecture();
    [DllImport("libSystem.Native")] static extern int SystemNative_GetPlatformSIGSTOP();
    [DllImport("libSystem.Native")] static extern int SystemNative_MapTcpState(int tcpState);
    [DllImport("libSystem.Native", SetLastError = true)] static extern long SystemNative_SysConf(int name);

    static int Main(string[] args)
    {
        if (SystemNative_FcntlCanGetSetPipeSz() != {{answers.CanGetSetPipeSize}}) return 1;

        if (SystemNative_GetControlMessageBufferSize(0, 0) != {{noFamily}}) return 2;
        if (SystemNative_GetControlMessageBufferSize(1, 0) != {{ipv4}}) return 3;
        if (SystemNative_GetControlMessageBufferSize(0, -1) != {{ipv6}}) return 4;
        if (SystemNative_GetControlMessageBufferSize(2, 1) != {{bothFamilies}}) return 5;

        uint major = 0, minor = 0;
        SystemNative_GetDeviceIdentifiers({{device}}UL, &major, &minor);
        if (major != {{major}}u) return 6;
        if (minor != {{minor}}u) return 7;

        int pathOffset = 0, pathSize = 0, addressSize = 0;
        SystemNative_GetDomainSocketSizes(&pathOffset, &pathSize, &addressSize);
        if (pathOffset != {{pathOffset}}) return 8;
        if (pathSize != {{pathSize}}) return 9;
        if (addressSize != {{addressSize}}) return 10;

        if (SystemNative_GetOSArchitecture() != {{int<Architecture> architecture}}) return 11;
        if ((int)RuntimeInformation.OSArchitecture != {{int<Architecture> architecture}}) return 12;

        if (SystemNative_GetPlatformSIGSTOP() != {{answers.StopSignal}}) return 13;

        int[] tcpStates = { {{tcpStates}} };
        for (int i = 0; i < tcpStates.Length; i++)
        {
            if (SystemNative_MapTcpState(i) != tcpStates[i]) return 100 + i;
        }
        if (SystemNative_MapTcpState(-1) != 0) return 14;

        if (SystemNative_SysConf(1) != {{clockTicks}}) return 15;
        if (SystemNative_SysConf(2) != {{pageSize}}) return 16;
        if (Environment.SystemPageSize != {{pageSize}}) return 17;

        if (SystemNative_SysConf(3) != -1) return 18;
        if (Marshal.GetLastPInvokeError() != {{answers.InvalidArgument}}) return 19;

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

    [<TestCaseSource(nameof platforms)>]
    let ``a guest is told its platform's constants``
        (platform : SimulatedUnixPlatform)
        (architecture : Architecture)
        (pageSize : int)
        : unit
        =
        let image =
            Roslyn.compile
                [
                    guest (flavourAnswers (SimulatedUnixPlatform.flavour platform)) architecture pageSize
                ]

        let name = "SystemNativePlatformConstants.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        let outcome =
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

        match outcome with
        | RunOutcome.NormalExit (state, _, _)
        | RunOutcome.ProcessExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected the guest to terminate cleanly, got %O{other}"

    /// The table against this machine's own shim. Its .NET 10 build has no
    /// `SystemNative_GetPlatformSIGSTOP`, so that row is checked against `<signal.h>`'s number by the
    /// kernel library's own tests alone.
    [<Test>]
    let ``this host's shim answers as the table says`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let answers = flavourAnswers flavour

            hostFcntlCanGetSetPipeSz () |> shouldEqual answers.CanGetSetPipeSize

            (hostGetControlMessageBufferSize (0, 0),
             hostGetControlMessageBufferSize (1, 0),
             hostGetControlMessageBufferSize (0, -1),
             hostGetControlMessageBufferSize (2, 1))
            |> shouldEqual answers.ControlMessageBufferSizes

            let mutable major = 0u
            let mutable minor = 0u
            hostGetDeviceIdentifiers (device, &major, &minor)
            (major, minor) |> shouldEqual answers.DeviceIdentifiers

            let mutable pathOffset = 0
            let mutable pathSize = 0
            let mutable addressSize = 0
            hostGetDomainSocketSizes (&pathOffset, &pathSize, &addressSize)
            (pathOffset, pathSize, addressSize) |> shouldEqual answers.DomainSocketSizes

            hostGetOSArchitecture ()
            |> shouldEqual (int<Architecture> RuntimeInformation.OSArchitecture)

            List.init answers.TcpStates.Length hostMapTcpState
            |> shouldEqual answers.TcpStates

            hostMapTcpState -1 |> shouldEqual 0

            hostSysConf 1 |> shouldEqual clockTicks
            hostSysConf 2 |> shouldEqual (int64<int> Environment.SystemPageSize)

            hostSysConf 3 |> shouldEqual -1L
            Marshal.GetLastPInvokeError () |> shouldEqual answers.InvalidArgument
        )

    [<Test>]
    let ``every device number splits as this host's shim splits it`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let property (dev : uint64) : unit =
                let mutable major = 0u
                let mutable minor = 0u
                hostGetDeviceIdentifiers (dev, &major, &minor)

                DeviceNumberPal.majorAndMinor (HostPlatform.platformOf flavour) dev
                |> shouldEqual (major, minor)

            let devices =
                Gen.choose64 (Int64.MinValue, Int64.MaxValue)
                |> Gen.map uint64<int64>
                |> Arb.fromGen

            Check.One (Config.QuickThrowOnFailure, Prop.forAll devices property)
        )

    [<Test>]
    let ``every TCP state converts as this host's shim converts it`` () : unit =
        HostPlatform.onUnixHost (fun flavour ->
            let platform = HostPlatform.platformOf flavour

            for state in [ Int32.MinValue ; Int32.MaxValue ] @ [ -300 .. 300 ] do
                (state, TcpStatePal.ofPlatform platform state)
                |> shouldEqual (state, hostMapTcpState state)
        )
