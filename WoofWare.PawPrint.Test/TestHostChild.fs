namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.IO.Pipes
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Tests for `HostChild`, the launcher under the real-runtime oracle.
[<TestFixture>]
// The pipe below is inheritable on purpose, so any other child the test host started while it was
// open would inherit it too, and hold its write end open for as long as that child lived.
[<NonParallelizable>]
module TestHostChild =

    [<Test>]
    let ``a child inherits no descriptor but its standard streams`` () : unit =
        // A descriptor the test host left inheritable, as another thread's pipe is between `pipe`
        // and `fcntl` on Darwin, which has no `pipe2`.
        use leak =
            new AnonymousPipeServerStream (PipeDirection.In, HandleInheritability.Inheritable)

        let fd = int (leak.ClientSafePipeHandle.DangerousGetHandle ())

        let child =
            HostChild.spawn
                "/bin/sh"
                // Not `>&N`, which dash, Debian's and Ubuntu's `/bin/sh`, refuses for N > 9.
                [ "-c" ; $"echo leaked > /dev/fd/%d{fd}" ]
                (Path.GetTempPath ())
                [ "PATH", "/usr/bin:/bin" ]
                StandardStreamsConfig.piped

        let drain (stream : Stream option) : string =
            match stream with
            | None -> failwith "expected the stream to be piped"
            | Some stream ->
                use reader = new StreamReader (stream)
                reader.ReadToEnd ()

        drain child.Output |> shouldEqual ""
        // The shell's complaint that the descriptor is bad.
        drain child.Error |> shouldNotEqual ""

        HostChild.waitFor (TimeSpan.FromSeconds 30.0) child.Pid |> shouldNotEqual None

        leak.DisposeLocalCopyOfClientHandle ()
        use reader = new StreamReader (leak)
        reader.ReadToEnd () |> shouldEqual ""
