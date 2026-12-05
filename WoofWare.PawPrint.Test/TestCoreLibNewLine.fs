namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open Microsoft.CodeAnalysis
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open WoofWare.PawPrint

/// `CoreLibNewLine.ofCoreLib` reads a CoreLib's newline from its own `Environment.get_NewLine`. The
/// test host's CoreLib is one oracle (the host's reflection over the image it loaded); images
/// compiled here say that the answer is read rather than assumed, and that any other body is
/// refused.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCoreLibNewLine =

    let private read (image : byte[]) : DumpedAssembly =
        Assembly.read NullLoggerFactory.Instance None (new MemoryStream (image, false))

    let private compile (source : string) : DumpedAssembly =
        Roslyn.compileOptimizedAssembly "NewLineFixture" OutputKind.DynamicallyLinkedLibrary [ source ]
        |> read

    [<Test>]
    let ``the host's CoreLib answers the host's newline`` () : unit =
        let corelib = Assembly.readFile NullLoggerFactory.Instance HostImage.coreLibPath
        CoreLibNewLine.ofCoreLib corelib |> shouldEqual (Ok Environment.NewLine)

    [<Test>]
    let ``a CoreLib compiled for Windows would answer CRLF`` () : unit =
        compile "namespace System { public static class Environment { public static string NewLine => \"\\r\\n\"; } }"
        |> CoreLibNewLine.ofCoreLib
        |> shouldEqual (Ok "\r\n")

    [<Test>]
    let ``a getter that computes its answer is refused`` () : unit =
        let corelib =
            compile
                "namespace System { public static class Environment { public static string NewLine => string.Concat(\"\\r\", \"\\n\"); } }"

        match CoreLibNewLine.ofCoreLib corelib with
        | Ok value -> failwith $"A computed NewLine was read as %A{value}"
        | Error _ -> ()

    [<Test>]
    let ``only the parameterless string getter decides`` () : unit =
        compile
            "namespace System { public static class Environment { public static string NewLine => \"\\r\\n\"; public static string get_NewLine(int ignored) => \"x\"; } }"
        |> CoreLibNewLine.ofCoreLib
        |> shouldEqual (Ok "\r\n")

        match
            compile
                "namespace System { public static class Environment { public static string get_NewLine(int ignored) => \"x\"; } }"
            |> CoreLibNewLine.ofCoreLib
        with
        | Ok value -> failwith $"An overload taking a parameter was read as the newline %A{value}"
        | Error _ -> ()

        match
            compile
                "namespace System { public static class Environment { public static string get_NewLine(__arglist) => \"x\"; } }"
            |> CoreLibNewLine.ofCoreLib
        with
        | Ok value -> failwith $"A vararg get_NewLine was read as the newline %A{value}"
        | Error _ -> ()

    [<Test>]
    let ``a literal outside the string heap is an error rather than an exception`` () : unit =
        let image =
            Roslyn.compileOptimizedAssembly
                "NewLineFixture"
                OutputKind.DynamicallyLinkedLibrary
                [
                    "namespace System { public static class Environment { public static string NewLine => \"\\r\\n\"; } }"
                ]

        // The getter's body is `ldstr 0x70000001; ret`; point its token past the end of the heap.
        let body = [| 0x72uy ; 0x01uy ; 0x00uy ; 0x00uy ; 0x70uy ; 0x2Auy |]

        let at =
            [ 0 .. image.Length - body.Length ]
            |> List.filter (fun i -> image.[i .. i + body.Length - 1] = body)
            |> List.exactlyOne

        image.[at + 1] <- 0xFFuy
        image.[at + 2] <- 0xFFuy

        match CoreLibNewLine.ofCoreLib (read image) with
        | Ok value -> failwith $"A token outside the string heap was read as %A{value}"
        | Error _ -> ()

    [<Test>]
    let ``an image without System.Environment is refused`` () : unit =
        match CoreLibNewLine.ofCoreLib (compile "public static class Unrelated { }") with
        | Ok value -> failwith $"An image without System.Environment was read as %A{value}"
        | Error _ -> ()
