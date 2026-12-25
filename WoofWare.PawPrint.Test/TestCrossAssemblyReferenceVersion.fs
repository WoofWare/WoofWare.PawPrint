namespace WoofWare.PawPrint.Test

open NUnit.Framework

/// Which build of an assembly a metadata reference binds, by the version the reference asks for.
/// CoreCLR binds one that is no older than that, and reports any other as not found.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCrossAssemblyReferenceVersion =

    let private library = "ReferenceVersion.Lib"

    /// A build of the library, whose one method returns `answer`.
    let private build (version : string) (answer : int) : CrossAssemblySpec =
        CrossAssemblySpec.library
            library
            []
            [
                $$"""
[assembly: System.Reflection.AssemblyVersion("{{version}}")]

public static class Lib
{
    public static int Answer() => {{answer}};
}
"""
            ]

    /// Exits with what the library's method returns, or with 32 if the library does not bind.
    let private entry : CrossAssemblySpec =
        CrossAssemblySpec.entryPoint
            "ReferenceVersion.Entry"
            [ library ]
            [
                """
using System.IO;
using System.Runtime.CompilerServices;

public static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Call() => Lib.Answer();

    public static int Main()
    {
        try
        {
            return Call();
        }
        catch (FileNotFoundException)
        {
            return 32;
        }
    }
}
"""
            ]

    let private compiledAgainst (version : string) (expected : int) : CrossAssemblyEndToEndTestCase =
        {
            Assemblies = [ build version 1 ; entry ]
            EntryAssemblyName = entry.Name
            ExpectedReturnCode = expected
        }

    [<TestCase("1.0.0.0", "2.0.0.0")>]
    [<TestCase("1.2.3.4", "1.2.3.4")>]
    [<TestCase("1.2.3.4", "1.2.3.5")>]
    [<TestCase("1.2.3.4", "1.3.0.0")>]
    let ``A reference binds an assembly no older than it asks for`` (asked : string, present : string) : unit =
        CrossAssemblyHarness.runTestReplacing [ build present 7 ] (compiledAgainst asked 7)

    [<TestCase("2.0.0.0", "1.0.0.0")>]
    [<TestCase("1.2.3.4", "1.2.3.3")>]
    [<TestCase("1.2.3.4", "1.1.9.9")>]
    let ``A reference does not bind an assembly older than it asks for`` (asked : string, present : string) : unit =
        CrossAssemblyHarness.runTestExpectingRefusal
            [ $"%s{library}, Version=%s{asked}" ]
            []
            [ build present 7 ]
            (compiledAgainst asked 32)

    /// CoreCLR folds the case of names by rules of its own, so the trusted platform assemblies hold only
    /// names in ASCII (`TpaRefusal.NonAsciiFileName`).
    [<Test>]
    let ``An application with an assembly whose name is not ASCII is refused`` () : unit =
        let library = "ReferenceVersion.Bibliothèque"

        CrossAssemblyHarness.runTestExpectingRefusal
            [ "NonAsciiFileName" ]
            []
            []
            {
                Assemblies =
                    [
                        CrossAssemblySpec.library
                            library
                            []
                            [ "public static class Lib { public static int Answer() => 7; }" ]
                        { entry with
                            References = [ library ]
                        }
                    ]
                EntryAssemblyName = entry.Name
                ExpectedReturnCode = 7
            }

    let private middle = "ReferenceVersion.Middle"

    /// A library that passes on what `ReferenceVersion.Lib` returns.
    let private middleSpec : CrossAssemblySpec =
        CrossAssemblySpec.library
            middle
            [ library ]
            [ "public static class Middle { public static int Answer() => Lib.Answer(); }" ]

    /// The entry's reference loads the library at the version it asks for. A second reference, which
    /// asks for a later one, then gets the loaded assembly or nothing.
    [<Test>]
    let ``A reference does not bind a loaded assembly older than it asks for`` () : unit =
        let entry =
            CrossAssemblySpec.entryPoint
                "ReferenceVersion.Entry"
                [ library ; middle ]
                [
                    """
using System.IO;
using System.Runtime.CompilerServices;

public static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Direct() => Lib.Answer();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Through() => Middle.Answer();

    public static int Main()
    {
        if (Direct() != 7) return 1;

        try
        {
            return Through();
        }
        catch (FileNotFoundException)
        {
            return 32;
        }
    }
}
"""
                ]

        CrossAssemblyHarness.runTestExpectingRefusal
            [ $"%s{library}, Version=2.0.0.0" ]
            []
            []
            {
                // Each referrer sees the build that comes before it, and the last one is what runs.
                Assemblies = [ build "2.0.0.0" 1 ; middleSpec ; build "1.0.0.0" 7 ; entry ]
                EntryAssemblyName = entry.Name
                ExpectedReturnCode = 32
            }

    /// CoreCLR offers a reference that binds nothing to the guest's `AssemblyResolve` handlers, which
    /// PawPrint does not call. So it refuses once there is one, even where the guest would otherwise be
    /// told only that there is no such type.
    [<TestCase true>]
    [<TestCase false>]
    let ``A failed reference is not answered over an AssemblyResolve handler`` (olderPresent : bool) : unit =
        let entry =
            CrossAssemblySpec.entryPoint
                "ReferenceVersion.Entry"
                [ library ]
                [
                    """
using System;
using System.Reflection;

public class Derived : Lib { }

public static class Program
{
    public static int Main()
    {
        bool resolving = false;

        AppDomain.CurrentDomain.AssemblyResolve += (_, _) =>
        {
            // The load below comes back here if it finds nothing.
            if (resolving) return null;
            resolving = true;

            try { return Assembly.Load("ReferenceVersion.Lib"); }
            catch (System.IO.FileNotFoundException) { return null; }
        };

        return Assembly.GetExecutingAssembly().GetType("Derived", false) == null ? 8 : 7;
    }
}
"""
                ]

        let openLibrary (version : string) : CrossAssemblySpec =
            CrossAssemblySpec.library
                library
                []
                [
                    $"[assembly: System.Reflection.AssemblyVersion(\"%s{version}\")] public class Lib {{ }}"
                ]

        CrossAssemblyHarness.runTestExpectingRefusal
            [ "AssemblyLoadContext.AssemblyResolve" ]
            (if olderPresent then [] else [ library ])
            [ openLibrary "1.0.0.0" ]
            {
                Assemblies = [ openLibrary "2.0.0.0" ; entry ]
                EntryAssemblyName = entry.Name
                ExpectedReturnCode = if olderPresent then 7 else 8
            }

    /// The library, at version 1.2.3.4 when the guest is compiled, is missing or older when it runs.
    /// `GetType` meets the reference as a base class, or as where a forwarder leads, and throws an
    /// exception that names the assembly as the reference does.
    [<TestCase("ReferenceVersion.Entry", "Derived", true)>]
    [<TestCase("ReferenceVersion.Entry", "Derived", false)>]
    [<TestCase("ReferenceVersion.Facade", "Lib", true)>]
    [<TestCase("ReferenceVersion.Facade", "Lib", false)>]
    let ``GetType names the assembly that a reference did not bind``
        (declaring : string, typeName : string, olderPresent : bool)
        : unit
        =
        let facade = "ReferenceVersion.Facade"

        let openLibrary (version : string) : CrossAssemblySpec =
            CrossAssemblySpec.library
                library
                []
                [
                    $"[assembly: System.Reflection.AssemblyVersion(\"%s{version}\")] public class Lib {{ }}"
                ]

        let entry =
            CrossAssemblySpec.entryPoint
                "ReferenceVersion.Entry"
                [ library ]
                [
                    $$"""
using System.IO;
using System.Reflection;

public class Derived : Lib { }

public static class Program
{
    public static int Main()
    {
        const string name = "{{library}}, Version=1.2.3.4, Culture=neutral, PublicKeyToken=null";

        try
        {
            Assembly.Load("{{declaring}}").GetType("{{typeName}}", true);
            return 1;
        }
        catch (FileNotFoundException e)
        {
            if (e.FileName != name) return 2;
            if (e.Message != $"Could not load file or assembly '{name}'. The system cannot find the file specified.\n") return 3;
            if (e.HResult != unchecked((int)0x80070002)) return 4;
            return 7;
        }
    }
}
"""
                ]

        let run =
            if olderPresent then
                CrossAssemblyHarness.runTestReplacing [ openLibrary "1.2.3.3" ]
            else
                CrossAssemblyHarness.runTestWithout [ library ]

        run
            {
                Assemblies =
                    [
                        openLibrary "1.2.3.4"
                        CrossAssemblySpec.library
                            facade
                            [ library ]
                            [ "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Lib))]" ]
                        entry
                    ]
                EntryAssemblyName = entry.Name
                ExpectedReturnCode = 7
            }
