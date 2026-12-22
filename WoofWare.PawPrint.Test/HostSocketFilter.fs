namespace WoofWare.PawPrint.Test

open System.Runtime.InteropServices
open WoofWare.PosixKernel

/// What the kernel this test process runs on says of its socket content filters.
[<RequireQualifiedAccess>]
type SocketFilterState =
    /// None is attached.
    | Detached
    /// At least one is attached.
    | Attached
    /// The host does not let this process ask, as a macOS sandbox may not.
    | Unreadable

/// Whether a socket content filter is attached to the kernel this test process runs on.
///
/// A macOS Network Extension may filter every socket, and the built-in Application Firewall is
/// one that does. While one is attached, the kernel gives some failing connects on a stream
/// socket a different errno, and the emulated kernel models a machine with none attached. A
/// guest that observes such an errno therefore cannot be compared with real .NET there.
[<RequireQualifiedAccess>]
module HostSocketFilter =

    [<DllImport("libSystem.dylib", EntryPoint = "sysctlbyname", SetLastError = true)>]
    extern int private sysctlByName(
        string name,
        int[] oldValue,
        unativeint& oldLength,
        nativeint newValue,
        unativeint newLength
    )

    // Measured on macOS 27.3 (26C62) with the Application Firewall on, on AF_INET stream sockets,
    // by watching `net.cfil.active_count` change under a running probe:
    //   * a connect to a family other than AF_UNSPEC, AF_INET and AF_INET6 is EINVAL, where
    //     without a filter it is EAFNOSUPPORT (SocketConnect.cs);
    //   * after a connect to 0.0.0.0:0 has failed, a valid connect is EISCONN, where the
    //     emulated kernel, following macOS 27.0, lets it succeed (SocketConnectDarwin.cs).
    /// The guests that observe what an attached filter changes.
    let affectedGuests : Set<string> =
        Set.ofList [ "SocketConnect.cs" ; "SocketConnectDarwin.cs" ]

    let private EPERM : int = 1

    /// Whether a filter is attached now. One may attach or detach at any moment. Always `Detached`
    /// on a host that is not Darwin.
    let state () : SocketFilterState =
        match HostPlatform.flavour () with
        | None
        | Some SimulatedUnixFlavour.Linux -> SocketFilterState.Detached
        | Some SimulatedUnixFlavour.Darwin ->
            let value = [| 0 |]
            let mutable length = unativeint sizeof<int>

            if sysctlByName ("net.cfil.active_count", value, &length, 0n, 0un) <> 0 then
                let errno = Marshal.GetLastPInvokeError ()

                if errno <> EPERM then
                    failwith $"sysctl net.cfil.active_count failed: errno %d{errno}"

                SocketFilterState.Unreadable
            elif length <> unativeint sizeof<int> then
                failwith $"sysctl net.cfil.active_count is %d{length} bytes wide, not an int"
            elif value.[0] = 0 then
                SocketFilterState.Detached
            else
                SocketFilterState.Attached

    /// Why the guest `fileName`, which passed under PawPrint, was not compared with real .NET; or
    /// `None` if a host in this state can be compared with.
    let skipReason (fileName : string) (state : SocketFilterState) : string option =
        let because (reason : string) : string option =
            Some
                $"%s{fileName} passed under PawPrint, but was not compared with real .NET: %s{reason}. Such a filter changes the errnos the guest checks. `sysctl net.cfil.active_count` is 0 when none is attached."

        match state with
        | SocketFilterState.Detached -> None
        | SocketFilterState.Attached ->
            because "a socket content filter (such as the macOS firewall) is attached to this host's kernel"
        | SocketFilterState.Unreadable ->
            because
                "this process may not ask (EPERM, as in a sandbox) whether a socket content filter is attached to this host's kernel"

    /// The answer `oracle` gives for the guest `fileName`; or, if the guest is one of
    /// `affectedGuests` and `state` was not `Detached` just before or just after the run, the
    /// `skipReason`.
    let runOracleWith
        (state : unit -> SocketFilterState)
        (fileName : string)
        (oracle : unit -> 'answer)
        : Result<'answer, string>
        =
        if not (affectedGuests.Contains fileName) then
            Ok (oracle ())
        else
            match skipReason fileName (state ()) with
            | Some reason -> Error reason
            | None ->
                let answer = oracle ()

                match skipReason fileName (state ()) with
                | Some reason -> Error reason
                | None -> Ok answer

    /// `runOracleWith` asked of this host.
    let runOracle (fileName : string) (oracle : unit -> 'answer) : Result<'answer, string> =
        runOracleWith state fileName oracle
