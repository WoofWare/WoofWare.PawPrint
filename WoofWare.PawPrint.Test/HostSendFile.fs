namespace WoofWare.PawPrint.Test

open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Threading
open WoofWare.PosixKernel

/// What the kernel this test process runs on does when it sends a file to a socket.
[<RequireQualifiedAccess>]
type HostSendFileState =
    /// It sends one, and a connection whose peer reads nothing takes only part of the guests' file.
    | Usable
    /// It denies this process a `sendfile`, as a macOS sandbox can one that it lets do everything else
    /// with files and sockets.
    | Denied
    /// Its socket buffers are so large that a connection takes the whole of the guests' file.
    | TakesWholeFile

/// Whether a guest that sends a file can be compared with real .NET on this host.
[<RequireQualifiedAccess>]
module HostSendFile =

    /// The guests that send a file.
    let affectedGuests : Set<string> =
        Set.ofList [ "SocketSendFile.cs" ; "SocketSendFileInterrupted.cs" ]

    /// The length of the larger file the guests send under `flavour`: more than a connection whose peer
    /// reads nothing takes, unless the host's buffers are larger than its flavour's defaults, which on
    /// Linux allow several megabytes.
    let fileLength (flavour : SimulatedUnixFlavour) : int =
        match flavour with
        | SimulatedUnixFlavour.Linux -> 12 <<< 20
        | SimulatedUnixFlavour.Darwin -> 3 <<< 20

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_SendFile", SetLastError = true)>]
    extern int private sendFile(nativeint outFd, nativeint inFd, int64 offset, int64 count, int64& sent)

    // `Interop.Error`, as `pal_error_common.h` numbers it.
    let private palSuccess : int = 0
    let private palEperm : int = 0x10042
    let private palEagain : int = 0x10006

    /// Asks this host, by sending a file of the guests' length over a loopback connection of its own as
    /// `SocketSendFile.cs` does. `Usable` on a host of no flavour the guests run under.
    let state () : HostSendFileState =
        match HostPlatform.flavour () with
        | None -> HostSendFileState.Usable
        | Some flavour ->

        let length = int64 (fileLength flavour)
        let path = Path.GetTempFileName ()

        try
            use file = new FileStream (path, FileMode.Open, FileAccess.ReadWrite)
            file.SetLength length

            use listener =
                new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

            listener.Bind (IPEndPoint (IPAddress.Loopback, 0))
            listener.Listen 1

            use client =
                new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

            client.Connect listener.LocalEndPoint
            use _server = listener.Accept ()
            client.Blocking <- false

            // `stalled` is how many calls in a row have sent nothing. Bytes already sent can move on into
            // the receiver's buffer without the peer reading, which makes room for more, so a connection
            // is full only once it stays so.
            let rec fill (stalled : int) (position : int64) : HostSendFileState =
                if position >= length then
                    HostSendFileState.TakesWholeFile
                elif stalled = 5 then
                    HostSendFileState.Usable
                else

                let mutable sent = 0L

                let answer =
                    sendFile (
                        client.Handle,
                        file.SafeFileHandle.DangerousGetHandle (),
                        position,
                        length - position,
                        &sent
                    )

                if answer = palEperm then
                    HostSendFileState.Denied
                elif answer <> palSuccess && answer <> palEagain then
                    failwith $"SystemNative_SendFile answered 0x%x{answer} after %d{position} bytes"
                elif sent = 0L then
                    Thread.Sleep 20
                    fill (stalled + 1) position
                else
                    fill 0 (position + sent)

            fill 0 0L
        finally
            File.Delete path

    /// The answer `oracle` gives for the guest `fileName`; or, if the guest is one of `affectedGuests` and
    /// `state` is not `Usable`, why it was not compared with real .NET.
    let runOracleWith
        (state : unit -> HostSendFileState)
        (fileName : string)
        (oracle : unit -> 'answer)
        : Result<'answer, string>
        =
        let because (reason : string) : Result<'answer, string> =
            Error $"%s{fileName} passed under PawPrint, but was not compared with real .NET: %s{reason}."

        if not (affectedGuests.Contains fileName) then
            Ok (oracle ())
        else

        match state () with
        | HostSendFileState.Usable -> Ok (oracle ())
        | HostSendFileState.Denied ->
            because
                "this host denies this process sendfile(2) (a permission error, as in a sandbox), which the guest calls"
        | HostSendFileState.TakesWholeFile ->
            because
                "this host's socket buffers are so large that a connection nobody reads takes the whole file, which the guest needs it not to"

    /// `runOracleWith` asked of this host.
    let runOracle (fileName : string) (oracle : unit -> 'answer) : Result<'answer, string> =
        runOracleWith state fileName oracle
