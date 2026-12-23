namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `NetworkStreamAsync.cs`.
[<ImpureGuests>]
module NetworkStreamAsync =

    /// `NetworkStreamAsync.cs` under `platform`: NetworkStream's `ReadAsync`
    /// and `WriteAsync` over a loopback connection, through the
    /// SocketAsyncEngine's epoll port or kqueue. The TCP buffers are as small
    /// as the flavour admits, so that its 200000 bytes outgrow them and the
    /// writer waits for room. Compared against the real runtime on a host of
    /// the same flavour, whose buffers are the defaults: it asserts only the
    /// bytes, which no buffer size changes.
    let private networkStreamAsyncCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let config =
            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Linux ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpaceMax = Some 30000
                    TcpReceiveSpace = Some 10000
                }
            | SimulatedUnixFlavour.Darwin ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpace = Some UnixMachineState.darwinLoopbackSendPipe
                    TcpReceiveSpace = Some UnixMachineState.darwinLoopbackReceivePipe
                }

        {
            FileName = "NetworkStreamAsync.cs"
            ExpectedReturnCode = 0
            KernelConfig = config
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (networkStreamAsyncCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (networkStreamAsyncCase SimulatedUnixPlatform.macOsArm64)
        ]
