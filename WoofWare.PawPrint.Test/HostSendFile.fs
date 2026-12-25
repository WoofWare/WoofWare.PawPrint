namespace WoofWare.PawPrint.Test

open System.IO
open System.Net
open System.Net.Sockets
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

    /// What `test` answers of the two ends of a loopback connection, the first of them connected to the
    /// second.
    let private withConnection (test : Socket -> 'answer) : 'answer =
        use listener =
            new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        listener.Bind (IPEndPoint (IPAddress.Loopback, 0))
        listener.Listen 1

        use client =
            new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        client.Connect listener.LocalEndPoint
        use _server = listener.Accept ()
        test client

    let private isDenied () : bool =
        let path = Path.GetTempFileName ()

        try
            File.WriteAllText (path, "x")

            withConnection (fun client ->
                try
                    client.SendFile path
                    false
                with :? SocketException as e when e.SocketErrorCode = SocketError.AccessDenied ->
                    true
            )
        finally
            File.Delete path

    /// Whether a connection whose peer reads nothing takes `length` bytes.
    let private takes (length : int) : bool =
        withConnection (fun client ->
            client.Blocking <- false
            let chunk = Array.zeroCreate<byte> 65536

            let rec fill (sent : int) : bool =
                if sent >= length then
                    true
                else

                let taken, error = client.Send (chunk, 0, chunk.Length, SocketFlags.None)

                match error with
                | SocketError.Success -> fill (sent + taken)
                | SocketError.WouldBlock -> false
                | other -> failwith $"filling a loopback connection failed with %O{other} after %d{sent} bytes"

            fill 0
        )

    /// Asks this host, by sending over loopback connections of its own. `Usable` on a host of no flavour
    /// the guests run under.
    let state () : HostSendFileState =
        match HostPlatform.flavour () with
        | None -> HostSendFileState.Usable
        | Some flavour ->

        if isDenied () then
            HostSendFileState.Denied
        elif takes (fileLength flavour) then
            HostSendFileState.TakesWholeFile
        else
            HostSendFileState.Usable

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
