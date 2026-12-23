namespace WoofWare.PawPrint

open WoofWare.PosixKernel

/// The values of `System.Net.NetworkInformation.TcpState` (`pal_tcpstate.h`), and
/// `SystemNative_MapTcpState`'s conversion to them from the platform's own numbering of a TCP
/// connection's states.
[<RequireQualifiedAccess>]
module TcpStatePal =

    [<Literal>]
    let private Unknown = 0

    [<Literal>]
    let private Closed = 1

    [<Literal>]
    let private Listen = 2

    [<Literal>]
    let private SynSent = 3

    [<Literal>]
    let private SynReceived = 4

    [<Literal>]
    let private Established = 5

    [<Literal>]
    let private FinWait1 = 6

    [<Literal>]
    let private FinWait2 = 7

    [<Literal>]
    let private CloseWait = 8

    [<Literal>]
    let private Closing = 9

    [<Literal>]
    let private LastAck = 10

    [<Literal>]
    let private TimeWait = 11

    /// The `TcpState` the shim reports for the platform's state `tcpState`: `Unknown` for a number
    /// that names none.
    ///
    /// Two states are not reported as the `TcpState` of the same name. Linux's `TCP_CLOSE` is
    /// reported as `Closing`, and Darwin's `TCPS_LAST_ACK` as `Unknown`.
    let ofPlatform (platform : SimulatedUnixPlatform) (tcpState : int) : int =
        match SimulatedUnixPlatform.flavour platform with
        | SimulatedUnixFlavour.Linux ->
            // glibc's <netinet/tcp.h>.
            match tcpState with
            | 1 -> Established
            | 2 -> SynSent
            | 3 -> SynReceived
            | 4 -> FinWait1
            | 5 -> FinWait2
            | 6 -> TimeWait
            // TCP_CLOSE.
            | 7 -> Closing
            | 8 -> CloseWait
            | 9 -> LastAck
            | 10 -> Listen
            | 11 -> Closing
            | _ -> Unknown
        | SimulatedUnixFlavour.Darwin ->
            // <netinet/tcp_fsm.h>.
            match tcpState with
            | 0 -> Closed
            | 1 -> Listen
            | 2 -> SynSent
            | 3 -> SynReceived
            | 4 -> Established
            | 5 -> CloseWait
            | 6 -> FinWait1
            | 7 -> Closing
            // TCPS_LAST_ACK, for which the shim has no case.
            | 8 -> Unknown
            | 9 -> FinWait2
            | 10 -> TimeWait
            | _ -> Unknown
