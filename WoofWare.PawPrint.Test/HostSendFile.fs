namespace WoofWare.PawPrint.Test

open System.IO
open System.Net
open System.Net.Sockets

/// Whether the kernel this test process runs on lets it send a file to a socket.
///
/// A macOS sandbox can deny `sendfile` to a process that it lets do everything else with files and
/// sockets. A guest that sends a file cannot be compared with real .NET there.
[<RequireQualifiedAccess>]
module HostSendFile =

    /// The guests that send a file.
    let affectedGuests : Set<string> =
        Set.ofList [ "SocketSendFile.cs" ; "SocketSendFileInterrupted.cs" ]

    /// Whether the host denies this process a `sendfile`, asked by making one over a loopback
    /// connection.
    let isDenied () : bool =
        let path = Path.GetTempFileName ()

        try
            File.WriteAllText (path, "x")

            use listener =
                new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

            listener.Bind (IPEndPoint (IPAddress.Loopback, 0))
            listener.Listen 1

            use client =
                new Socket (AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

            client.Connect listener.LocalEndPoint
            use _server = listener.Accept ()

            try
                client.SendFile path
                false
            with :? SocketException as e when e.SocketErrorCode = SocketError.AccessDenied ->
                true
        finally
            File.Delete path

    /// The answer `oracle` gives for the guest `fileName`; or, if the guest is one of `affectedGuests`
    /// and `isDenied` says so, why it was not compared with real .NET.
    let runOracleWith
        (isDenied : unit -> bool)
        (fileName : string)
        (oracle : unit -> 'answer)
        : Result<'answer, string>
        =
        if affectedGuests.Contains fileName && isDenied () then
            Error
                $"%s{fileName} passed under PawPrint, but was not compared with real .NET: this host denies this process sendfile(2) (a permission error, as in a sandbox), which the guest calls."
        else
            Ok (oracle ())

    /// `runOracleWith` asked of this host.
    let runOracle (fileName : string) (oracle : unit -> 'answer) : Result<'answer, string> =
        runOracleWith isDenied fileName oracle
