namespace WoofWare.PawPrint.Test

open System.Runtime.InteropServices
open WoofWare.PosixKernel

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

    /// Whether a filter is attached now. One may attach or detach at any moment. Always false on
    /// a host that is not Darwin.
    let isAttached () : bool =
        match HostPlatform.flavour () with
        | None
        | Some SimulatedUnixFlavour.Linux -> false
        | Some SimulatedUnixFlavour.Darwin ->
            let value = [| 0 |]
            let mutable length = unativeint sizeof<int>

            if sysctlByName ("net.cfil.active_count", value, &length, 0n, 0un) <> 0 then
                failwith $"sysctl net.cfil.active_count failed: errno %d{Marshal.GetLastPInvokeError ()}"

            if length <> unativeint sizeof<int> then
                failwith $"sysctl net.cfil.active_count is %d{length} bytes wide, not an int"

            value.[0] <> 0

    /// The answer `oracle` gives for the guest `fileName`, or `None` if the guest is one of
    /// `affectedGuests` and `isAttached` held just before or just after the run.
    let runOracleWith (isAttached : unit -> bool) (fileName : string) (oracle : unit -> 'answer) : 'answer option =
        if not (affectedGuests.Contains fileName) then
            Some (oracle ())
        elif isAttached () then
            None
        else
            let answer = oracle ()
            if isAttached () then None else Some answer

    /// `runOracleWith` asked of this host.
    let runOracle (fileName : string) (oracle : unit -> 'answer) : 'answer option =
        runOracleWith isAttached fileName oracle

    /// Why a test whose `runOracle` answered `None` made no comparison.
    let skipReason (fileName : string) : string =
        $"%s{fileName} passed under PawPrint, but was not compared with real .NET: a socket content filter (such as the macOS firewall) is attached to this host's kernel, and changes the errnos the guest checks. `sysctl net.cfil.active_count` is 0 when none is."
