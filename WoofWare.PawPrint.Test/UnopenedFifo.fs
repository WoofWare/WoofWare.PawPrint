namespace WoofWare.PawPrint.Test

open System.IO
open System.Runtime.InteropServices
open System.Threading.Tasks

/// Named pipes on the host, for checking that code opens none: opening one to read waits for a
/// writer, which may never come.
[<RequireQualifiedAccess>]
module UnopenedFifo =

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_MkFifo", SetLastError = true)>]
    extern int private systemNativeMkFifo([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, uint32 mode)

    /// Make a named pipe at `path`, run `action`, and fail if `action` opened the pipe. `action` does
    /// not hang if it does, but reads an empty file.
    let during (path : string) (action : unit -> 'a) : 'a =
        if systemNativeMkFifo (path, 0o600u) <> 0 then
            let errno = Marshal.GetLastPInvokeError ()
            failwith $"mkfifo %s{path} failed: %s{Marshal.GetPInvokeErrorMessage errno}"

        // Opening the pipe to write waits for a reader, so this finishes once something reads it.
        let writer =
            Task.Factory.StartNew (
                (fun () ->
                    use _ = new FileStream (path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)
                    ()
                ),
                TaskCreationOptions.LongRunning
            )

        let result =
            try
                Choice1Of2 (action ())
            with e ->
                Choice2Of2 e

        // A reader sees the end of the pipe only after `writer` has closed it, so if `action` read the
        // pipe, `writer` has no more to do than to finish.
        let opened = writer.Wait 1000

        // Opened to read and write, a pipe waits for nobody; this lets `writer` finish.
        use _ =
            new FileStream (path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)

        writer.Wait ()

        match opened, result with
        | true, Choice1Of2 _ -> failwith $"%s{path} is a named pipe, and was opened"
        | true, Choice2Of2 e -> raise (System.Exception ($"%s{path} is a named pipe, and was opened", e))
        | false, Choice1Of2 result -> result
        | false, Choice2Of2 e -> raise (System.Exception ("the action failed", e))
