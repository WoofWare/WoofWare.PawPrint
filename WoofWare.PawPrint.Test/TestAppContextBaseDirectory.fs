namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `AppContextProperties.baseDirectoryOf`, the `APP_CONTEXT_BASE_DIRECTORY` PawPrint derives
/// from `GuestConfig.AssemblyPath`, held to a transcription of the code a real host runs to
/// compute it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAppContextBaseDirectory =

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 2000

    /// hostpolicy's `get_directory` (`hostmisc/utils.cpp`) followed by `get_app_dir`'s "make
    /// sure the path ends with a directory separator" (`hostpolicy/deps_resolver.h`), for a
    /// `DIR_SEPARATOR` of `/`. Transcribed, loops and all, rather than simplified, so that it
    /// stays an independent oracle for the derivation under test.
    let private hostpolicyAppDir (appPath : string) : string =
        let mutable ret = appPath

        while ret.Length > 0 && ret.[ret.Length - 1] = '/' do
            ret <- ret.Substring (0, ret.Length - 1)

        let directory =
            match ret.LastIndexOf '/' with
            | -1 -> ret + "/"
            | pathSep ->
                let mutable pos = pathSep

                while pos >= 0 && ret.[pos] = '/' do
                    pos <- pos - 1

                ret.Substring (0, pos + 1) + "/"

        if directory.EndsWith '/' then
            directory
        else
            directory + "/"

    let private isAbsoluteUnixPath (candidate : string) : bool =
        match AbsoluteUnixPath.parse candidate with
        | Ok _ -> true
        | Error _ -> false

    [<Test>]
    let ``An arbitrary string derives a directory exactly when it is a canonical, colon-free file path, and then hostpolicy's``
        ()
        =
        // The alphabet is the characters that decide the outcome: the separator, the dot that
        // makes `.` and `..` segments, an ordinary character, the colon that separates CoreCLR's
        // path lists, and the two a .NET string can hold but a path cannot (a NUL and an
        // unpaired surrogate).
        let charGen =
            Gen.frequency
                [
                    6, Gen.constant '/'
                    4, Gen.constant 'a'
                    3, Gen.constant '.'
                    1, Gen.constant ':'
                    1, Gen.constant '\000'
                    1, Gen.constant '\uD800'
                ]

        let stringGen =
            Gen.listOf charGen |> Gen.map (fun cs -> System.String (List.toArray cs))

        let property (candidate : string) : bool =
            match AppContextProperties.baseDirectoryOf candidate with
            | Ok directory ->
                isAbsoluteUnixPath candidate
                && candidate <> "/"
                && not (candidate.Contains ':')
                && directory = hostpolicyAppDir candidate
            | Error _ -> not (isAbsoluteUnixPath candidate) || candidate = "/" || candidate.Contains ':'

        Check.One (config, Prop.forAll (Arb.fromGen stringGen) property)

    [<Test>]
    let ``Every canonical file path derives hostpolicy's directory`` () =
        // The random strings above are mostly refused; this generator only builds paths that
        // must be accepted, so that the equality with hostpolicy is checked on many of them.
        let segmentGen =
            Gen.elements [ 'a' ; 'b' ; '.' ; '-' ]
            |> Gen.nonEmptyListOf
            |> Gen.map (fun cs -> System.String (List.toArray cs))
            |> Gen.filter (fun s -> s <> "." && s <> "..")

        let pathGen =
            Gen.nonEmptyListOf segmentGen
            |> Gen.map (fun segments -> "/" + System.String.Join ('/', segments))

        let property (candidate : string) : bool =
            AppContextProperties.baseDirectoryOf candidate = Ok (hostpolicyAppDir candidate)

        Check.One (config, Prop.forAll (Arb.fromGen pathGen) property)

    [<Test>]
    let ``Worked examples`` () =
        AppContextProperties.baseDirectoryOf "/opt/app/Guest.dll"
        |> shouldEqual (Ok "/opt/app/")

        AppContextProperties.baseDirectoryOf "/Guest.dll" |> shouldEqual (Ok "/")

        for refused in
            [
                "Guest.dll"
                "/"
                "/opt/app/"
                "/opt//Guest.dll"
                "/opt/../Guest.dll"
                "/opt/app:1/Guest.dll"
                "/opt/app/Gu:est.dll"
                ""
            ] do
            match AppContextProperties.baseDirectoryOf refused with
            | Ok directory -> failwith $"%A{refused} derived %A{directory}, but should have been refused"
            | Error _ -> ()

/// What a guest reads as its base directory, for each way a host can name the assembly it
/// launches.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
[<Category("Guest")>]
[<Explicit "Runs a guest end-to-end under the interpreter">]
module TestAppContextBaseDirectoryGuest =

    /// Exits 0 if the host populated `APP_CONTEXT_BASE_DIRECTORY` as hostpolicy does: with the
    /// directory of the path `GetCommandLineArgs()[0]` reports, separator-terminated, which
    /// `AppContext.BaseDirectory` and `AppDomain.BaseDirectory` then hand back as the same object.
    /// This relationship holds on every real launch through `dotnet` or an apphost, whatever
    /// directory the guest was put in, so it is a cross-runtime fact.
    let private relationshipSource =
        """
using System;

class BaseDirectoryIsArgv0Directory
{
    static int Main()
    {
        string argv0 = Environment.GetCommandLineArgs()[0];
        object data = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");

        if (data == null)
        {
            return 11;
        }

        string s = data as string;
        if (s == null)
        {
            return 12;
        }

        char separator = System.IO.Path.DirectorySeparatorChar;
        if (s != argv0.Substring(0, argv0.LastIndexOf(separator) + 1))
        {
            return 13;
        }

        if (!ReferenceEquals(AppContext.BaseDirectory, s))
        {
            return 14;
        }

        if (!ReferenceEquals(AppDomain.CurrentDomain.BaseDirectory, s))
        {
            return 15;
        }

        return 0;
    }
}
"""

    /// Reports the base directory and whether the property is present, so that a test can
    /// assert exact bytes.
    let private echoSource =
        """
using System;

class EchoBaseDirectory
{
    static int Main()
    {
        object data = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
        Console.Write(data == null ? "<absent>" : "<present>");
        Console.Write("|");
        Console.Write(AppContext.BaseDirectory);
        return 0;
    }
}
"""

    let private hostConfigFor (assemblyPath : string option) (appContext : AppContextProperties) =
        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        { HostConfig.Default dotnetRuntimes with
            Guest =
                { GuestConfig.Default dotnetRuntimes with
                    AssemblyPath = assemblyPath
                    AppContext = appContext
                }
        }

    /// Run `image` under PawPrint, returning its exit code and what it wrote to stdout.
    let private runUnderPawPrint
        (assemblyPath : string option)
        (appContext : AppContextProperties)
        (image : byte[])
        : int * string
        =
        let _, loggerFactory = LoggerFactory.makeTest ()
        use loggerFactory = loggerFactory
        use peImage = new MemoryStream (image)

        match
            ExpectRun.ended (
                Program.run loggerFactory (Some "Guest.cs") peImage (hostConfigFor assemblyPath appContext)
            )
        with
        | RunOutcome.NormalExit (state, _, _) ->
            let stdout =
                OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                |> Seq.toArray
                |> Text.Encoding.UTF8.GetString

            state.LatchedExitCode, stdout
        | other -> failwith $"guest did not exit normally: %O{other}"

    /// Run `image` under PawPrint, returning the message it refused with. Fails the test if the
    /// run is accepted.
    let private refusalFor (assemblyPath : string option) (appContext : AppContextProperties) (image : byte[]) =
        let _, loggerFactory = LoggerFactory.makeTest ()
        use loggerFactory = loggerFactory
        use peImage = new MemoryStream (image)

        let exn =
            Assert.Throws (fun () ->
                Program.run loggerFactory (Some "Guest.cs") peImage (hostConfigFor assemblyPath appContext)
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        exn.Message

    [<Test>]
    let ``The base directory is the directory of the launched assembly, under both runtimes`` () : unit =
        let image = Roslyn.compile [ relationshipSource ]

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit code -> code |> shouldEqual 0
        | other -> failwith $"real runtime did not exit normally: %O{other}"

        image
        |> runUnderPawPrint (Some "/opt/app/Guest.dll") AppContextProperties.empty
        |> fst
        |> shouldEqual 0

    [<Test>]
    let ``An assembly in the root directory has the root as its base directory`` () : unit =
        // hostpolicy's `get_directory` strips the separator it splits on, and `get_app_dir`
        // appends one, so the root comes out as "/" and not as "" or "//".
        Roslyn.compile [ echoSource ]
        |> runUnderPawPrint (Some "/Guest.dll") AppContextProperties.empty
        |> shouldEqual (0, "<present>|/")

    [<Test>]
    let ``An unnamed assembly has no base directory property`` () : unit =
        // With no path, there is no directory to report: the property stays absent, and
        // `AppContext.BaseDirectory` takes CoreLib's fallback, which is empty because PawPrint
        // reports no file for the entry assembly (see docs/divergences.md).
        Roslyn.compile [ echoSource ]
        |> runUnderPawPrint None AppContextProperties.empty
        |> shouldEqual (0, "<absent>|")

    [<Test>]
    let ``A relative assembly path is refused`` () : unit =
        let message =
            Roslyn.compile [ echoSource ]
            |> refusalFor (Some "Guest.dll") AppContextProperties.empty

        message |> shouldContainText "GuestConfig.AssemblyPath"
        message |> shouldContainText "APP_CONTEXT_BASE_DIRECTORY"

    [<Test>]
    let ``An assembly path naming the root directory is refused`` () : unit =
        let message =
            Roslyn.compile [ echoSource ]
            |> refusalFor (Some "/") AppContextProperties.empty

        message |> shouldContainText "GuestConfig.AssemblyPath"

    [<Test>]
    let ``An assembly path containing a colon is refused`` () : unit =
        let message =
            Roslyn.compile [ echoSource ]
            |> refusalFor (Some "/opt/app:1/Guest.dll") AppContextProperties.empty

        message |> shouldContainText "GuestConfig.AssemblyPath"
        message |> shouldContainText "colon"

    [<Test>]
    let ``A host that also supplies the base directory itself is refused`` () : unit =
        // hostpolicy refuses the same collision as `LibHostDuplicateProperty`.
        let appContext =
            AppContextProperties.ofMap (Map.ofList [ "APP_CONTEXT_BASE_DIRECTORY", "/opt/app/" ])

        let message =
            Roslyn.compile [ echoSource ]
            |> refusalFor (Some "/opt/app/Guest.dll") appContext

        message |> shouldContainText "APP_CONTEXT_BASE_DIRECTORY"
        message |> shouldContainText "GuestConfig.AppContext"
