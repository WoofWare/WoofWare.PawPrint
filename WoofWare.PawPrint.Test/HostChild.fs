namespace WoofWare.PawPrint.Test

open System
open System.Diagnostics
open System.IO
open System.IO.Pipes
open System.Runtime.InteropServices
open System.Threading
open Microsoft.Win32.SafeHandles
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// How a child process of the test host ended, as `waitpid(2)` reported it.
[<RequireQualifiedAccess>]
type ChildWaitStatus =
    /// The child called `exit` with this status, which is its low 8 bits: `WIFEXITED`, and
    /// `WEXITSTATUS`.
    | Exited of status : int
    /// A signal killed the child: `WIFSIGNALED`, and `WTERMSIG`, the host's raw number for it.
    | Signaled of signo : int

/// A child process the test host started with `HostChild.spawn`, and the test host's ends of the
/// pipes on its standard streams. Nothing but `HostChild.waitFor` reaps it: .NET's own `SIGCHLD`
/// handling reaps only the children `System.Diagnostics.Process` started.
type HostChild =
    {
        /// The child's process ID, which stays the child's until `HostChild.waitFor` reaps it.
        Pid : int
        /// The write end of the child's standard input, or `None` where the child was started with
        /// it already closed, because there was nothing to write.
        Input : Stream option
        /// The read end of the child's standard output, or `None` where the child was started with
        /// it already closed (`OutputStreamReader.Gone`).
        Output : Stream option
        /// As `Output`, for standard error.
        Error : Stream option
    }

/// How `HostChild.spawn` closes the child's descriptors other than its standard streams.
[<RequireQualifiedAccess>]
type private SpawnCloseOthers =
    /// glibc's `posix_spawn_file_actions_addclosefrom_np`.
    | ByFileAction
    /// Darwin's `POSIX_SPAWN_CLOEXEC_DEFAULT`.
    | ByAttribute

/// Starting a child process and reading how it ended.
///
/// `System.Diagnostics.Process` cannot say how a child ended: it reports a child that a signal
/// killed as having exited with `128 + signo` (`SystemNative_WaitPidExitedNoHang`), which is
/// also a status a child can exit with. This starts the child with `posix_spawn(3)` and reaps it
/// with `waitpid(2)`, which tell the two apart. The child starts as one `Process.Start` starts:
/// `exec` resets every caught signal to its default and keeps every ignored one, the signal
/// mask is the calling thread's, and no descriptor of the test host's but the three standard
/// streams survives. .NET opens every descriptor close-on-exec, but on Darwin, which has no
/// `pipe2`, not atomically, so the child closes every other descriptor itself. On Linux that
/// needs glibc 2.34 or later (`posix_spawn_file_actions_addclosefrom_np`).
///
/// The converse is not covered: on Darwin, a child that another thread starts with
/// `Process.Start` while `spawn` is creating its pipes can inherit one of them, since only
/// `Process.Start`'s own pipes are created under the lock it forks under. That child then holds
/// the pipe open for as long as it lives, so a run whose child has exited does not see its output
/// end until then, and a stream the caller wanted `Gone` has a reader. A run that meets this fails,
/// by the caller's bounds, rather than ending differently.
[<RequireQualifiedAccess>]
module HostChild =

    [<DllImport("libc", EntryPoint = "posix_spawn")>]
    extern int private posixSpawn(
        int& pid,
        nativeint path,
        nativeint fileActions,
        nativeint attributes,
        nativeint[] argv,
        nativeint[] envp
    )

    [<DllImport("libc", EntryPoint = "posix_spawn_file_actions_init")>]
    extern int private fileActionsInit(nativeint fileActions)

    [<DllImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")>]
    extern int private fileActionsDestroy(nativeint fileActions)

    [<DllImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")>]
    extern int private fileActionsAddDup2(nativeint fileActions, int fd, int newFd)

    [<DllImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")>]
    extern int private fileActionsAddChdir(nativeint fileActions, nativeint path)

    [<DllImport("libc", EntryPoint = "posix_spawn_file_actions_addclosefrom_np")>]
    extern int private fileActionsAddCloseFrom(nativeint fileActions, int lowFd)

    [<DllImport("libc", EntryPoint = "posix_spawnattr_init")>]
    extern int private attributesInit(nativeint attributes)

    [<DllImport("libc", EntryPoint = "posix_spawnattr_destroy")>]
    extern int private attributesDestroy(nativeint attributes)

    [<DllImport("libc", EntryPoint = "posix_spawnattr_setflags")>]
    extern int private attributesSetFlags(nativeint attributes, int16 flags)

    [<DllImport("libc", EntryPoint = "waitpid", SetLastError = true)>]
    extern int private waitpid(int pid, int& status, int options)

    [<DllImport("libc", EntryPoint = "waitid", SetLastError = true)>]
    extern int private waitid(int idType, uint32 id, nativeint info, int options)

    [<DllImport("libc", EntryPoint = "kill", SetLastError = true)>]
    extern int private kill(int pid, int signo)

    // The same on Linux and Darwin.
    [<Literal>]
    let private EINTR = 4

    [<Literal>]
    let private ECHILD = 10

    [<Literal>]
    let private SIGKILL = 9

    [<Literal>]
    let private P_PID = 1

    [<Literal>]
    let private WEXITED = 4

    /// `waitid`'s flag to leave the child unreaped, which differs between Linux and Darwin.
    let private wNoWait : Lazy<int> =
        lazy
            match HostPlatform.flavour () with
            | Some SimulatedUnixFlavour.Linux -> 0x01000000
            | Some SimulatedUnixFlavour.Darwin -> 0x20
            | None -> failwith $"HostChild: no WNOWAIT known for %s{RuntimeInformation.OSDescription}"

    /// Bytes to allocate for a `siginfo_t`, which `waitid` fills and nothing here reads: 128 on
    /// Linux and 104 on Darwin.
    let private siginfoSize : int = 256

    /// Bytes to allocate for a `posix_spawn_file_actions_t`, or a `posix_spawnattr_t`: each is a
    /// pointer on Darwin, and 80 and 336 bytes in glibc, so this is room to spare on both.
    let private spawnStructSize : int = 1024

    /// Darwin's `posix_spawn` flag to close every descriptor the file actions do not name.
    [<Literal>]
    let private POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000s

    let private check (what : string) (error : int) : unit =
        if error <> 0 then
            failwith $"HostChild.spawn: %s{what} failed with error %d{error}"

    /// A pipe whose ends are both close-on-exec, so that no other child the test host starts
    /// meanwhile inherits either.
    let private pipe (direction : PipeDirection) : AnonymousPipeServerStream =
        new AnonymousPipeServerStream (direction, HandleInheritability.None)

    /// The descriptor of a child's end of a pipe.
    let private childEnd (handle : SafePipeHandle) : int =
        let fd = int (handle.DangerousGetHandle ())

        // `dup2` onto a standard stream's own number would leave it close-on-exec.
        if fd <= 2 then
            failwith $"HostChild.spawn: a pipe end is descriptor %d{fd}, one of the standard streams the child needs"

        fd

    /// `spawn`, without its check that the child starts with the signal dispositions a fork would
    /// give it.
    let private spawnUnchecked
        (exePath : string)
        (arguments : string list)
        (workingDirectory : string)
        (environment : (string * string) list)
        (streams : StandardStreamsConfig)
        : HostChild
        =
        let input = pipe PipeDirection.Out
        let output = pipe PipeDirection.In
        let error = pipe PipeDirection.In
        let pipes = [ input ; output ; error ]
        // Taken before any server end is disposed, which would otherwise close it too.
        let childEnds = pipes |> List.map (fun pipe -> pipe.ClientSafePipeHandle)

        let allocated = Collections.Generic.List<nativeint> ()

        let utf8 (text : string) : nativeint =
            if text.Contains '\000' then
                failwith $"HostChild.spawn: %A{text} contains a NUL, which no C string can carry"

            let pointer = Marshal.StringToCoTaskMemUTF8 text
            allocated.Add pointer
            pointer

        let fileActions = Marshal.AllocHGlobal spawnStructSize

        try
            try
                fileActionsInit fileActions |> check "posix_spawn_file_actions_init"

                try
                    for handle, fd in List.zip childEnds [ 0 ; 1 ; 2 ] do
                        fileActionsAddDup2 (fileActions, childEnd handle, fd)
                        |> check $"posix_spawn_file_actions_adddup2 onto %d{fd}"

                    fileActionsAddChdir (fileActions, utf8 workingDirectory)
                    |> check "posix_spawn_file_actions_addchdir_np"

                    // A descriptor another thread has opened but not yet marked close-on-exec stays
                    // with the test host.
                    let closeOthers : SpawnCloseOthers =
                        match HostPlatform.flavour () with
                        | Some SimulatedUnixFlavour.Linux ->
                            try
                                fileActionsAddCloseFrom (fileActions, 3)
                                |> check "posix_spawn_file_actions_addclosefrom_np"
                            with :? EntryPointNotFoundException ->
                                failwith
                                    "HostChild.spawn: this libc has no posix_spawn_file_actions_addclosefrom_np, which glibc has from 2.34, and without which a child could inherit another thread's descriptors"

                            SpawnCloseOthers.ByFileAction
                        | Some SimulatedUnixFlavour.Darwin -> SpawnCloseOthers.ByAttribute
                        | None ->
                            failwith
                                $"HostChild.spawn: no way known to close a child's other descriptors on %s{RuntimeInformation.OSDescription}"

                    let argv =
                        Array.append (exePath :: arguments |> List.map utf8 |> Array.ofList) [| 0n |]

                    let envp =
                        Array.append
                            (environment
                             |> List.map (fun (name, value) -> utf8 $"%s{name}=%s{value}")
                             |> Array.ofList)
                            [| 0n |]

                    // The ends nobody will use close before the child starts.
                    if streams.Input.IsEmpty then
                        input.Dispose ()

                    match streams.Output with
                    | OutputStreamReader.Drained -> ()
                    | OutputStreamReader.Gone -> output.Dispose ()

                    match streams.Error with
                    | OutputStreamReader.Drained -> ()
                    | OutputStreamReader.Gone -> error.Dispose ()

                    let mutable pid = 0

                    match closeOthers with
                    | SpawnCloseOthers.ByFileAction ->
                        posixSpawn (&pid, utf8 exePath, fileActions, 0n, argv, envp)
                        |> check $"posix_spawn of %s{exePath}"
                    | SpawnCloseOthers.ByAttribute ->
                        let attributes = Marshal.AllocHGlobal spawnStructSize

                        try
                            attributesInit attributes |> check "posix_spawnattr_init"

                            try
                                attributesSetFlags (attributes, POSIX_SPAWN_CLOEXEC_DEFAULT)
                                |> check "posix_spawnattr_setflags"

                                posixSpawn (&pid, utf8 exePath, fileActions, attributes, argv, envp)
                                |> check $"posix_spawn of %s{exePath}"
                            finally
                                attributesDestroy attributes |> ignore
                        finally
                            Marshal.FreeHGlobal attributes

                    let keep (pipe : AnonymousPipeServerStream) (wanted : bool) : Stream option =
                        if wanted then Some (pipe :> Stream) else None

                    {
                        Pid = pid
                        Input = keep input (not streams.Input.IsEmpty)
                        Output = keep output (streams.Output = OutputStreamReader.Drained)
                        Error = keep error (streams.Error = OutputStreamReader.Drained)
                    }
                finally
                    fileActionsDestroy fileActions |> ignore
            with _ ->
                for pipe in pipes do
                    pipe.Dispose ()

                reraise ()
        finally
            // The child has its own copies, or there is no child.
            for handle in childEnds do
                handle.Dispose ()

            Marshal.FreeHGlobal fileActions

            for pointer in allocated do
                Marshal.FreeCoTaskMem pointer

    let private failNotChild (pid : int) : 'a =
        // .NET reaps every child when the process started with SIGCHLD ignored
        // (`SystemNative`'s `reapAll`).
        failwith
            $"HostChild: process %d{pid} is not a child to wait for; something else reaped it, as .NET does when the test host started with SIGCHLD ignored"

    /// Block until the child `pid` has ended, leaving it unreaped, so that its pid still names it.
    let private awaitEnd (pid : int) : unit =
        let info = Marshal.AllocHGlobal siginfoSize

        try
            let options = WEXITED ||| wNoWait.Value
            let mutable result = waitid (P_PID, uint32 pid, info, options)

            while result = -1 && Marshal.GetLastPInvokeError () = EINTR do
                result <- waitid (P_PID, uint32 pid, info, options)

            if result <> 0 then
                match Marshal.GetLastPInvokeError () with
                | ECHILD -> failNotChild pid
                | errno -> failwith $"HostChild: waitid(%d{pid}) returned %d{result}, errno %d{errno}"
        finally
            Marshal.FreeHGlobal info

    /// Reap the child `pid`, which has ended, and say how it ended.
    let private reap (pid : int) : ChildWaitStatus =
        let mutable status = 0
        let mutable reaped = waitpid (pid, &status, 0)

        while reaped = -1 && Marshal.GetLastPInvokeError () = EINTR do
            reaped <- waitpid (pid, &status, 0)

        if reaped <> pid then
            match Marshal.GetLastPInvokeError () with
            | ECHILD -> failNotChild pid
            | errno -> failwith $"HostChild: waitpid(%d{pid}) returned %d{reaped}, errno %d{errno}"

        // The encoding of the status is the same on Linux and Darwin.
        match status &&& 0x7f with
        | 0 -> ChildWaitStatus.Exited ((status >>> 8) &&& 0xff)
        | 0x7f -> failwith $"HostChild: process %d{pid} reported status 0x%x{status}, a stop, which was not asked for"
        | signo -> ChildWaitStatus.Signaled signo

    /// Kill the child `pid` and every descendant of it with SIGKILL.
    let private killTree (pid : int) : unit =
        try
            use proc = Process.GetProcessById pid
            proc.Kill true
        with _ ->
            // The child itself must die even if its descendants could not be listed.
            ()

        kill (pid, SIGKILL) |> ignore

    /// Wait for the child `pid` to end, reap it, and say how it ended; or, if it has not ended
    /// within `timeout`, kill it and every descendant of it with SIGKILL, reap it, and return
    /// `None`.
    let waitFor (timeout : TimeSpan) (pid : int) : ChildWaitStatus option =
        // Nothing reaps the child until it is known to be dead and killing it is over, so no kill
        // can reach another process that has since been given its pid.
        let ended =
            Tasks.Task.Factory.StartNew ((fun () -> awaitEnd pid), Tasks.TaskCreationOptions.LongRunning)

        if Tasks.Task.WaitAny ([| ended |], timeout) = 0 then
            // Not `.Wait`, which would wrap a failure in an AggregateException.
            ended.GetAwaiter().GetResult ()
            Some (reap pid)
        else
            killTree pid

            if Tasks.Task.WaitAny ([| ended |], TimeSpan.FromSeconds 5.0) <> 0 then
                // It is still the child's, so reap it whenever it does die.
                ended.ContinueWith (fun (_ : Tasks.Task) -> reap pid |> ignore) |> ignore
                failwith $"HostChild: process %d{pid} was still alive 5s after SIGKILL"

            ended.GetAwaiter().GetResult ()
            reap pid |> ignore
            None

    /// A process's ignored signals, as `/proc/<pid>/status`'s `SigIgn` line gives them: bit `n - 1`
    /// for signal `n`.
    let private ignoredSignals (status : string) : uint64 =
        let prefix = "SigIgn:"

        match status.Split '\n' |> Array.tryFind (fun line -> line.StartsWith prefix) with
        | Some line -> Convert.ToUInt64 (line.Substring(prefix.Length).Trim (), 16)
        | None -> failwith $"HostChild: no SigIgn line in a /proc status:\n%s{status}"

    /// glibc's `posix_spawn` starts the child with its own internal signals, 32 and 33, ignored,
    /// unless it can clear the child's handlers as it clones; and `POSIX_SPAWN_SETSIGDEF` cannot
    /// ask otherwise, since glibc drops those signals from the set. A fork, as `Process.Start` and a
    /// shell launch a child, leaves them at their default. This fails where the two differ, rather
    /// than start every guest in a state a real launch would not.
    let private internalSignalsAtDefault : Lazy<unit> =
        // Measured on arm64 Linux containers: glibc 2.35 leaves both ignored, and 2.41 does not.
        lazy
            match HostPlatform.flavour () with
            | Some SimulatedUnixFlavour.Linux ->
                let internalSignals = (1UL <<< 31) ||| (1UL <<< 32)

                let child =
                    // The shell's builtins only, so that the probe needs nothing but `/bin/sh`, which
                    // NixOS has too; the status read is the shell's own.
                    spawnUnchecked
                        "/bin/sh"
                        [
                            "-c"
                            "while IFS= read -r line; do echo \"$line\"; done < /proc/self/status"
                        ]
                        "/"
                        []
                        StandardStreamsConfig.piped

                let status =
                    match child.Output with
                    | Some output ->
                        use reader = new StreamReader (output)
                        reader.ReadToEnd ()
                    | None -> failwith "HostChild: the probe's standard output was not piped"

                child.Error |> Option.iter (fun error -> error.Dispose ())

                match waitFor (TimeSpan.FromSeconds 30.0) child.Pid with
                | Some (ChildWaitStatus.Exited 0) -> ()
                | other -> failwith $"HostChild: reading a child's /proc/self/status ended %A{other}"

                let inChild = ignoredSignals status &&& internalSignals
                let here = ignoredSignals (File.ReadAllText "/proc/self/status") &&& internalSignals

                if inChild <> here then
                    failwith
                        $"HostChild: this libc's posix_spawn starts a child with signals 32 and 33 ignored (SigIgn bits 0x%x{inChild}, where this process has 0x%x{here}), which a fork would not; the real-runtime oracle needs a glibc whose posix_spawn clears the child's handlers as it clones"
            | Some SimulatedUnixFlavour.Darwin
            | None -> ()

    /// Start `exePath` with argv `exePath :: arguments`, in `workingDirectory`, with exactly the
    /// variables `environment`, and each of its standard streams on a pipe of its own whose other
    /// end the returned `HostChild` holds. Standard input's write end is closed before the child
    /// starts if `streams.Input` is empty, and an output stream's read end if `streams` calls it
    /// `Gone`, so that the child never sees a reader there. Writing `streams.Input` is the
    /// caller's.
    ///
    /// The caller must `waitFor` the child, or it stays a zombie.
    let spawn
        (exePath : string)
        (arguments : string list)
        (workingDirectory : string)
        (environment : (string * string) list)
        (streams : StandardStreamsConfig)
        : HostChild
        =
        internalSignalsAtDefault.Force ()
        spawnUnchecked exePath arguments workingDirectory environment streams
