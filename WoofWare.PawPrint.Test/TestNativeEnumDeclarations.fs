namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Natives whose C passes an `int32_t` which CoreLib declares as an enum private to itself. A guest may declare
/// its own type of that enum's name, and real .NET passes that type as what it is rather than as what it is
/// called.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeEnumDeclarations =

    /// Somewhere that a native's declaration names such an enum.
    type private Site =
        {
            EnumName : string
            Declaration : string
            /// Calls the native with `default` for the enum, and is true if it answered as it should.
            Call : string
            /// The declarations that the native's handler says it implements.
            Implemented : string
        }

    let private sites : Site list =
        [
            {
                EnumName = "Error"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_ConvertErrorPlatformToPal\")] static extern Error Native(int raw);"
                Call = "Native(0).Equals(default(Error))"
                Implemented = "Error (int), where Error is an enum over int"
            }
            {
                EnumName = "Error"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_ConvertErrorPalToPlatform\")] static extern int Native(Error pal);"
                Call = "Native(default) == 0"
                Implemented = "int (Error), where Error is an enum over int"
            }
            {
                EnumName = "SysLogPriority"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_SysLog\")] static extern void Native(SysLogPriority priority, byte* message, byte* argument);"
                Call = "Log()"
                Implemented = "void (SysLogPriority, byte*, byte*), where SysLogPriority is an enum over int"
            }
            {
                EnumName = "Signals"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_Kill\")] static extern int Native(int pid, Signals signal);"
                Call = "Native(Environment.ProcessId, default) == 0"
                Implemented = "int (int, Signals) or int (int, int), where Signals is an enum over int"
            }
        ]

    /// A program that declares `site`'s native with `definition` for the enum, and calls it. It exits with 0 if the
    /// native answered as it should.
    let private source (site : Site) (definition : string) : string =
        let log =
            if site.EnumName = "SysLogPriority" then
                "static bool Log() { fixed (byte* format = \"%s\\0\"u8, argument = \"x\\0\"u8) { Native(default, format, argument); } return true; }"
            else
                ""

        $$"""
using System;
using System.Runtime.InteropServices;

public {{definition}}

public static unsafe class Program
{
    private const string Lib = "libSystem.Native";

    {{site.Declaration}}

    {{log}}

    public static int Main(string[] args)
    {
        return {{site.Call}} ? 0 : 1;
    }
}
"""

    let private run (site : Site) (definition : string) : RunEnd =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compile [ source site definition ])

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let name = "NativeEnumDeclaration.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

    let private case (site : Site) (definition : string) : TestCaseData =
        TestCaseData(site.Implemented, definition).SetArgDisplayNames (site.Implemented, definition)

    let private siteOf (implemented : string) : Site =
        sites
        |> List.filter (fun site -> site.Implemented = implemented)
        |> List.exactlyOne

    let otherTypes : TestCaseData list =
        [
            for site in sites do
                yield case site $"struct %s{site.EnumName} {{ public object Field; }}"
                // Shaped as an enum is, and not one.
                yield case site $"struct %s{site.EnumName} {{ public int value__; }}"

                for underlying in [ "long" ; "ulong" ; "uint" ; "short" ; "ushort" ; "sbyte" ; "byte" ] do
                    yield case site $"enum %s{site.EnumName} : %s{underlying} {{ }}"
        ]

    [<TestCaseSource(nameof otherTypes)>]
    let ``a type that only shares the enum's name is refused`` (implemented : string, definition : string) : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run (siteOf implemented) definition |> ignore<RunEnd>)

        exc.Message
        |> shouldContainText $"has a keyed handler, which implements only %s{implemented};"

    let int32Enums : TestCaseData list =
        sites |> List.map (fun site -> case site $"enum %s{site.EnumName} {{ }}")

    [<TestCaseSource(nameof int32Enums)>]
    let ``an enum over int of the enum's name is accepted`` (implemented : string, definition : string) : unit =
        match run (siteOf implemented) definition |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"
