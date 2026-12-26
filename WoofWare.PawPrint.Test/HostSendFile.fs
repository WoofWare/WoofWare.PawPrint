namespace WoofWare.PawPrint.Test

/// The guests that send a file to a socket, and so cannot be compared with real .NET on every host.
///
/// A macOS sandbox can deny `sendfile` to a process that it lets do everything else with files and
/// sockets. And the guests need a connection whose peer reads nothing to take only part of a file,
/// where how much one takes depends on the host's socket buffers, and varies between connections. So a
/// guest that meets either says so itself, by exiting with `incomparable`.
[<RequireQualifiedAccess>]
module HostSendFile =

    /// The exit code by which a guest says that its host cannot run it.
    let incomparable : int = 77

    /// The guests that exit with `incomparable` on such a host.
    let affectedGuests : Set<string> =
        Set.ofList [ "SocketSendFile.cs" ; "SocketSendFileInterrupted.cs" ]

    /// Why the guest `fileName`, which passed under PawPrint, is not to be compared with `real`, what it
    /// did under real .NET; or `None` if it is.
    let skipReason (fileName : string) (real : RealRuntimeResult) : string option =
        match real with
        | RealRuntimeResult.NormalExit code when code = incomparable && affectedGuests.Contains fileName ->
            Some
                $"%s{fileName} passed under PawPrint, but was not compared with real .NET: there it exited with %d{incomparable}, which says that this host denies it sendfile(2), as a sandbox can, or that a connection nobody reads took a whole file."
        | _ -> None
