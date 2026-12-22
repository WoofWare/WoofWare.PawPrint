namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Threading
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open NUnit.Framework.Internal
open WoofWare.PawPrint

/// `RealRuntime.captureAssemblyInPlace` and its echoing form `RealRuntime.executeAssemblyInPlace`:
/// an assembly on disk runs where it lies, with the AppContext properties it is given, and
/// nothing is written into its directory.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRealRuntimeInPlace =

    /// A property no test ever passes, so it reads as null unless something other than the
    /// oracle's own runtimeconfig reached the guest.
    [<Literal>]
    let private AbsentProperty = "WoofWare.Test.Absent"

    /// The property the runtimeconfig beside the assembly names, in the tests that put one there.
    [<Literal>]
    let private BesideProperty = "WoofWare.Test.Beside"

    /// Prints a line `<name>=<value>` for each property its arguments name, the value as the
    /// four-digit hex of each UTF-16 code unit (so that any value is one line of ASCII), or `null`.
    let private printsPropertiesImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "PrintsProperties"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;
using System.Text;

public static class Program
{
    public static int Main(string[] args)
    {
        foreach (var name in args)
        {
            object value = AppContext.GetData(name);
            string shown;
            if (value is null)
            {
                shown = "null";
            }
            else if (value is string text)
            {
                var hex = new StringBuilder();
                foreach (char c in text)
                {
                    hex.Append(((int)c).ToString("X4"));
                }
                shown = hex.ToString();
            }
            else
            {
                shown = "not a string: " + value.GetType().FullName;
            }
            Console.WriteLine(name + "=" + shown);
        }
        return 0;
    }
}
"""
                ]

    /// What `printsPropertiesImage` prints for `name` when the guest sees `value`.
    let private printedLine (name : string) (value : string option) : string =
        let shown =
            match value with
            | None -> "null"
            | Some text -> text |> Seq.map (fun c -> (int c).ToString "X4") |> String.concat ""

        name + "=" + shown + Environment.NewLine

    /// A runtimeconfig that the host would refuse to start the guest with, since it names a
    /// framework version that does not exist and forbids rolling forward; and that names
    /// `BesideProperty`, so a guest started from it anyway would show it.
    let private besideRuntimeConfig : string =
        $$"""{
  "runtimeOptions": {
    "tfm": "net10.0",
    "rollForward": "Disable",
    "framework": { "name": "Microsoft.NETCore.App", "version": "0.0.1" },
    "configProperties": { "{{BesideProperty}}": "beside", "WoofWare.Test.Given": "beside" }
  }
}
"""

    /// The temp directory, as the oracle finds it: walked as the operating system walks it, since
    /// `TMPDIR` may be relative, or climb out of a symbolic link with `..`.
    let private tempDirectory () : string =
        FrameworkUnderTest.resolveLinks (Path.GetTempPath ())

    /// Write `image` as `<assemblyName>.dll` into a new directory of its own under `parent`, with
    /// `besideConfig` as its `<assemblyName>.runtimeconfig.json` if given; run `body` on the DLL's
    /// path; then remove the directory.
    let private laidOutUnder<'a>
        (parent : string)
        (assemblyName : string)
        (image : byte[])
        (besideConfig : string option)
        (body : string -> 'a)
        : 'a
        =
        let directory =
            Path.Combine (parent, "pawprint-in-place-test-" + Path.GetRandomFileName ())

        Directory.CreateDirectory directory |> ignore<DirectoryInfo>

        try
            let dllPath = Path.Combine (directory, assemblyName + ".dll")
            File.WriteAllBytes (dllPath, image)

            match besideConfig with
            | Some contents ->
                File.WriteAllText (Path.Combine (directory, assemblyName + ".runtimeconfig.json"), contents)
            | None -> ()

            body dllPath
        finally
            Directory.Delete (directory, true)

    /// `laidOutUnder` the temp directory.
    let private laidOut<'a>
        (assemblyName : string)
        (image : byte[])
        (besideConfig : string option)
        (body : string -> 'a)
        : 'a
        =
        laidOutUnder (tempDirectory ()) assemblyName image besideConfig body

    /// Every file in `dllPath`'s directory, by name, with its bytes: as text for a JSON file, so
    /// that a failure shows what changed, and otherwise as their SHA-256.
    let private directoryContents (dllPath : string) : (string * string) list =
        Directory.GetFiles (Path.GetDirectoryName dllPath)
        |> Array.sort
        |> Array.map (fun path ->
            let bytes = File.ReadAllBytes path

            let shown =
                if path.EndsWith (".json", StringComparison.Ordinal) then
                    "text: " + Text.Encoding.UTF8.GetString bytes
                else
                    "SHA-256: " + Convert.ToHexString (Security.Cryptography.SHA256.HashData bytes)

            Path.GetFileName path, shown
        )
        |> List.ofArray

    /// A property name: the test's own prefix, so that no name collides with one the host or the
    /// runtime gives meaning to.
    let private genName : Gen<string> =
        gen {
            let! length = Gen.choose (1, 12)

            let! chars =
                Gen.listOfLength length (Gen.elements ("abcdefghijklmnopqrstuvwxyz0123456789._-" |> List.ofSeq))

            return "WoofWare.Test.Generated." + System.String (Array.ofList chars)
        }

    /// A property value. JSON escaping, non-ASCII text and characters outside the BMP are what a
    /// runtimeconfig writer can get wrong; a lone surrogate has no UTF-8 encoding, so no
    /// runtimeconfig can carry one, and none is drawn.
    let private genValue : Gen<string> =
        let pieces =
            [
                "plain"
                ""
                " "
                "\""
                "\\"
                "/"
                "\n"
                "\t"
                "\u0001"
                "é"
                "中文"
                "\U0001F600"
                "="
                "{}"
                "null"
                "true"
                "0"
            ]

        gen {
            let! count = Gen.choose (0, 4)
            let! chosen = Gen.listOfLength count (Gen.elements pieces)
            return String.concat "" chosen
        }

    let private genProperties : Gen<Map<string, string>> =
        gen {
            let! count = Gen.choose (0, 4)
            let! names = Gen.listOfLength count genName
            let! values = Gen.listOfLength count genValue
            return List.zip names values |> Map.ofList
        }

    /// Run `printsPropertiesImage` at `dllPath` with `properties`, asking for each of them and
    /// for `AbsentProperty`, and check it printed exactly what it was given.
    let private seesExactly (dllPath : string) (properties : Map<string, string>) : unit =
        let names = (properties |> Map.toList |> List.map fst) @ [ AbsentProperty ]

        let run =
            RealRuntime.captureAssemblyInPlace (AppContextProperties.ofMap properties) [] (Array.ofList names) dllPath

        let expected =
            names
            |> List.map (fun name -> printedLine name (Map.tryFind name properties))
            |> String.concat ""

        (run.Result, run.Stdout, run.Stderr)
        |> shouldEqual (RealRuntimeResult.NormalExit 0, expected, "")

    [<Test>]
    let ``the guest sees exactly the AppContext properties it is given`` () : unit =
        laidOut
            "PrintsProperties"
            printsPropertiesImage.Value
            None
            (fun dllPath ->
                // Each case starts a process.
                Check.One (
                    Config.QuickThrowOnFailure.WithMaxTest 15,
                    Prop.forAll (Arb.fromGen genProperties) (seesExactly dllPath)
                )
            )

    [<Test>]
    let ``a runtimeconfig beside the assembly is neither read nor changed`` () : unit =
        laidOut
            "PrintsProperties"
            printsPropertiesImage.Value
            (Some besideRuntimeConfig)
            (fun dllPath ->
                let before = directoryContents dllPath

                let run =
                    RealRuntime.captureAssemblyInPlace
                        (AppContextProperties.ofMap (Map.ofList [ "WoofWare.Test.Given", "given" ]))
                        []
                        [| "WoofWare.Test.Given" ; BesideProperty |]
                        dllPath

                (run.Result, run.Stdout, run.Stderr)
                |> shouldEqual (
                    RealRuntimeResult.NormalExit 0,
                    printedLine "WoofWare.Test.Given" (Some "given")
                    + printedLine BesideProperty None,
                    ""
                )

                directoryContents dllPath |> shouldEqual before
            )

    /// Run `printsPropertiesImage` with `properties`, and return the message of the exception the
    /// oracle raises, failing if it raises none.
    let private refusal (properties : Map<string, string>) : string =
        laidOut
            "PrintsProperties"
            printsPropertiesImage.Value
            None
            (fun dllPath ->
                let names = properties |> Map.toList |> List.map fst |> Array.ofList

                let outcome =
                    try
                        Ok (
                            RealRuntime.captureAssemblyInPlace (AppContextProperties.ofMap properties) [] names dllPath
                        )
                    with e ->
                        Error e.Message

                match outcome with
                | Error message -> message
                | Ok run ->
                    failwith $"expected the oracle to refuse the properties %A{properties}, but it ran: %A{run}"
            )

    /// A real host refuses a runtimeconfig naming one of these before the guest starts, with an
    /// exit code that would otherwise read as the guest's.
    [<TestCase "TRUSTED_PLATFORM_ASSEMBLIES">]
    [<TestCase "HOST_RUNTIME_CONTRACT">]
    let ``a property the hosting layer populates is refused, not run`` (name : string) : unit =
        refusal (Map.ofList [ name, "value" ]) |> shouldContainText name

    [<Test>]
    let ``APP_PATHS alongside the switch that makes the host set it is refused, not run`` () : unit =
        refusal (
            Map.ofList
                [
                    "APP_PATHS", "value"
                    "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths", "true"
                ]
        )
        |> shouldContainText "APP_PATHS"

    /// A lone surrogate has no UTF-8 encoding, so no runtimeconfig can carry it as given.
    [<Test>]
    let ``a property name or value that is not well-formed UTF-16 is refused, not run`` () : unit =
        let loneSurrogate = string (char 0xD800)

        refusal (Map.ofList [ "WoofWare.Test.Value", "a" + loneSurrogate ])
        |> shouldContainText "WoofWare.Test.Value"

        refusal (Map.ofList [ "WoofWare.Test." + loneSurrogate, "value" ])
        |> shouldContainText "UTF-16"

    [<Test>]
    let ``concurrent runs of one assembly each see their own properties`` () : unit =
        // More than two, started together, and several rounds of them: two runs that read each
        // other's runtimeconfig only do so when their starts overlap, which nothing here can
        // force, so this makes the overlap likely rather than certain.
        let runsPerRound = 8

        laidOut
            "PrintsProperties"
            printsPropertiesImage.Value
            None
            (fun dllPath ->
                for round in 1..3 do
                    use barrier = new Barrier (runsPerRound)

                    let runs =
                        List.init
                            runsPerRound
                            (fun index ->
                                let value = $"round %d{round} run %d{index}"

                                let task =
                                    Tasks.Task.Factory.StartNew (
                                        (fun () ->
                                            barrier.SignalAndWait ()

                                            RealRuntime.captureAssemblyInPlace
                                                (AppContextProperties.ofMap (
                                                    Map.ofList [ "WoofWare.Test.Concurrent", value ]
                                                ))
                                                []
                                                [| "WoofWare.Test.Concurrent" |]
                                                dllPath
                                        ),
                                        Tasks.TaskCreationOptions.LongRunning
                                    )

                                value, task
                            )

                    // Every run is awaited before any failure is reported, so that none is still
                    // running when `laidOut` removes the assembly's directory.
                    (try
                        runs
                        |> List.map snd
                        |> Seq.cast<Tasks.Task>
                        |> Seq.toArray
                        |> Tasks.Task.WaitAll
                     with _ ->
                         ())

                    runs
                    |> List.map (fun (value, task) ->
                        let run = task.GetAwaiter().GetResult ()
                        value, (run.Result, run.Stdout, run.Stderr)
                    )
                    |> shouldEqual (
                        runs
                        |> List.map (fun (value, _) ->
                            value,
                            (RealRuntimeResult.NormalExit 0, printedLine "WoofWare.Test.Concurrent" (Some value), "")
                        )
                    )
            )

    /// A variable no test ever gives the guest, so it reads as null whatever the test host holds.
    [<Literal>]
    let private AbsentVariable = "WOOFWARE_TEST_ABSENT"

    /// Prints a line `<name>=<value>` for each environment variable its arguments name, the value
    /// as the four-digit hex of each UTF-16 code unit (so that any value is one line of ASCII), or
    /// `null`.
    let private printsEnvironmentImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "PrintsEnvironment"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;
using System.Text;

public static class Program
{
    public static int Main(string[] args)
    {
        foreach (var name in args)
        {
            string value = Environment.GetEnvironmentVariable(name);
            string shown;
            if (value is null)
            {
                shown = "null";
            }
            else
            {
                var hex = new StringBuilder();
                foreach (char c in value)
                {
                    hex.Append(((int)c).ToString("X4"));
                }
                shown = hex.ToString();
            }
            Console.WriteLine(name + "=" + shown);
        }
        return 0;
    }
}
"""
                ]

    /// A variable's name: the test's own prefix, so that no name collides with one the test host,
    /// the muxer or the runtime gives meaning to.
    let private genVariableName : Gen<string> =
        gen {
            let! length = Gen.choose (1, 12)

            let! chars =
                Gen.listOfLength
                    length
                    (Gen.elements ("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_" |> List.ofSeq))

            return "WOOFWARE_TEST_GENERATED_" + System.String (Array.ofList chars)
        }

    /// Distinct variables with their values. The values are `genValue`'s: free of NUL, which no
    /// environment entry can hold, and of lone surrogates, which have no UTF-8 encoding.
    let private genVariables : Gen<Map<string, string>> =
        gen {
            let! count = Gen.choose (0, 4)
            let! names = Gen.listOfLength count genVariableName
            let! values = Gen.listOfLength count genValue
            return List.zip names values |> Map.ofList
        }

    /// Run `printsEnvironmentImage` at `dllPath` with `variables` as its environment entries,
    /// asking for each of them and for `AbsentVariable`, and check it printed exactly what it was
    /// given, and null for `AbsentVariable`.
    let private readsEnvironment (dllPath : string) (variables : Map<string, string>) : unit =
        let names = (variables |> Map.toList |> List.map fst) @ [ AbsentVariable ]

        let entries =
            variables
            |> Map.toList
            |> List.map (fun (name, value) -> EnvironmentPal.nameValueEntry name value)

        let run =
            RealRuntime.captureAssemblyInPlace AppContextProperties.empty entries (Array.ofList names) dllPath

        let expected =
            names
            |> List.map (fun name -> printedLine name (Map.tryFind name variables))
            |> String.concat ""

        (run.Result, run.Stdout, run.Stderr)
        |> shouldEqual (RealRuntimeResult.NormalExit 0, expected, "")

    [<Test>]
    let ``the guest reads each environment variable it was given`` () : unit =
        laidOut
            "PrintsEnvironment"
            printsEnvironmentImage.Value
            None
            (fun dllPath ->
                // Each case starts a process.
                Check.One (
                    Config.QuickThrowOnFailure.WithMaxTest 15,
                    Prop.forAll (Arb.fromGen genVariables) (readsEnvironment dllPath)
                )
            )

    /// The two variables are the test's own, set in the test host for its duration under names no
    /// other test uses, so the test does not depend on what the test host was started with.
    [<Test>]
    let ``the guest reads an environment entry's value and none of the test host's`` () : unit =
        let suffix = Guid.NewGuid().ToString "N"
        let replaced = "WOOFWARE_TEST_REPLACED_" + suffix
        let unshared = "WOOFWARE_TEST_UNSHARED_" + suffix

        try
            Environment.SetEnvironmentVariable (replaced, "the test host's value")
            Environment.SetEnvironmentVariable (unshared, "the test host's alone")

            laidOut
                "PrintsEnvironment"
                printsEnvironmentImage.Value
                None
                (fun dllPath ->
                    let run =
                        RealRuntime.captureAssemblyInPlace
                            AppContextProperties.empty
                            [ EnvironmentPal.nameValueEntry replaced "the entry's value" ]
                            [| replaced ; unshared |]
                            dllPath

                    (run.Result, run.Stdout, run.Stderr)
                    |> shouldEqual (
                        RealRuntimeResult.NormalExit 0,
                        printedLine replaced (Some "the entry's value") + printedLine unshared None,
                        ""
                    )
                )

            // The entry is in the child's environment alone.
            Environment.GetEnvironmentVariable replaced
            |> shouldEqual "the test host's value"
        finally
            Environment.SetEnvironmentVariable (replaced, null)
            Environment.SetEnvironmentVariable (unshared, null)

    /// Prints the name of the culture `fr-FR` constructs, or the name of the exception
    /// constructing it throws.
    let private constructsCultureImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "ConstructsCulture"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;
using System.Globalization;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            Console.WriteLine("constructed " + new CultureInfo("fr-FR").Name);
        }
        catch (CultureNotFoundException)
        {
            Console.WriteLine("CultureNotFoundException");
        }
        return 0;
    }
}
"""
                ]

    /// CoreLib reads `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` first and the AppContext property
    /// only when the variable is unset or unparseable.
    ///
    /// Here the variable is the one the kernel sets by default.
    [<Test>]
    let ``the kernel's default DOTNET_SYSTEM_GLOBALIZATION_INVARIANT decides over the AppContext property`` () : unit =
        laidOut
            "ConstructsCulture"
            constructsCultureImage.Value
            None
            (fun dllPath ->
                let run =
                    RealRuntime.captureAssemblyInPlace
                        (AppContextProperties.ofMap (Map.ofList [ "System.Globalization.Invariant", "false" ]))
                        []
                        [||]
                        dllPath

                (run.Result, run.Stdout, run.Stderr)
                |> shouldEqual (RealRuntimeResult.NormalExit 0, "CultureNotFoundException" + Environment.NewLine, "")
            )

    /// Writes an empty file `ran` into its working directory.
    let private marksImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "Marks"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System.IO;

public static class Program
{
    public static int Main(string[] args)
    {
        File.WriteAllText("ran", "");
        return 0;
    }
}
"""
                ]

    /// Prints the value of the environment variable its first argument names, and then its second
    /// argument, each on a line.
    let private printsArgumentsImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "PrintsArguments"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;

public static class Program
{
    public static int Main(string[] args)
    {
        Console.WriteLine(Environment.GetEnvironmentVariable(args[0]) ?? "unset");
        Console.WriteLine(args[1]);
        return 0;
    }
}
"""
                ]

    /// Run `marksImage` with `entries`, and return the message of the exception the oracle
    /// raises, failing if it raises none or if the guest ran.
    let private environmentRefusal (entries : string list) : string =
        laidOut
            "Marks"
            marksImage.Value
            None
            (fun dllPath ->
                let outcome =
                    try
                        Ok (RealRuntime.captureAssemblyInPlace AppContextProperties.empty entries [||] dllPath)
                    with e ->
                        Error e.Message

                File.Exists (Path.Combine (Path.GetDirectoryName dllPath, "ran"))
                |> shouldEqual false

                match outcome with
                | Error message -> message
                | Ok run -> failwith $"expected the oracle to refuse the environment %A{entries}, but it ran: %A{run}"
            )

    /// The oracle gives a child each variable once, by name, so it cannot give it an entry with no
    /// name, nor two values for one name, both of which PawPrint's kernel can hold.
    [<TestCase("WOOFWARE_TEST_NO_EQUALS", "", "WOOFWARE_TEST_NO_EQUALS")>]
    [<TestCase("=WOOFWARE_TEST_LEADING_EQUALS", "", "=WOOFWARE_TEST_LEADING_EQUALS")>]
    [<TestCase("WOOFWARE_TEST_TWICE=1", "WOOFWARE_TEST_TWICE=2", "WOOFWARE_TEST_TWICE")>]
    let ``an environment entry the oracle cannot express is refused, not run``
        (first : string)
        (second : string)
        (named : string)
        : unit
        =
        [ first ; second ]
        |> List.filter (fun entry -> entry <> "")
        |> environmentRefusal
        |> shouldContainText named

    /// A NUL would end the entry early, and an unpaired surrogate has no UTF-8 encoding, so the
    /// guest would see another value; PawPrint's kernel refuses both.
    [<Test>]
    let ``an environment entry no process could hold intact is refused, not run`` () : unit =
        environmentRefusal [ "WOOFWARE_TEST_NUL=before" + string (char 0) + "after" ]
        |> shouldContainText "WOOFWARE_TEST_NUL"

        environmentRefusal [ "WOOFWARE_TEST_SURROGATE=a" + string (char 0xD800) ]
        |> shouldContainText "WOOFWARE_TEST_SURROGATE"

    /// Each of these changes how real .NET starts the guest, where it writes files of its own, or
    /// how it encodes what the guest prints, and PawPrint gives none of them that meaning.
    [<TestCase("DOTNET_ROLL_FORWARD", "LatestMajor")>]
    [<TestCase("DOTNET_ROLL_FORWARD_TO_PRERELEASE", "1")>]
    [<TestCase("DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX", "2")>]
    [<TestCase("DOTNET_DISABLE_RUNTIME_VERSIONS", "10.0.0")>]
    [<TestCase("DOTNET_ADDITIONAL_DEPS", "/nonexistent")>]
    [<TestCase("DOTNET_SHARED_STORE", "/nonexistent")>]
    [<TestCase("DOTNET_STARTUP_HOOKS", "/nonexistent.dll")>]
    [<TestCase("DOTNET_RUNTIME_ID", "linux-x64")>]
    [<TestCase("DOTNET_HOST_TRACE", "1")>]
    [<TestCase("COREHOST_TRACE", "1")>]
    [<TestCase("CORE_SERVICING", "/nonexistent")>]
    [<TestCase("CORE_BREADCRUMBS", ".")>]
    [<TestCase("TMPDIR", "./")>]
    [<TestCase("TMPDIR", "/tmp")>]
    [<TestCase("LC_ALL", "en_US.ISO-8859-1")>]
    [<TestCase("LC_MESSAGES", "en_US.US-ASCII")>]
    [<TestCase("LANG", "en_US.ISO-8859-1@euro")>]
    let ``an environment entry that changes how real .NET runs the guest is refused, not run``
        (name : string)
        (value : string)
        : unit
        =
        environmentRefusal [ EnvironmentPal.nameValueEntry name value ]
        |> shouldContainText name

    /// The controls for the refusals above: neither a UTF-8 locale, nor one naming no encoding,
    /// nor an empty `TMPDIR` changes what they refuse for. The guest's output has to
    /// survive the locale, so what it prints is not ASCII.
    [<TestCase("TMPDIR", "")>]
    [<TestCase("LC_ALL", "")>]
    [<TestCase("LC_ALL", "C")>]
    [<TestCase("LC_ALL", "fr_FR@euro")>]
    [<TestCase("LC_ALL", "en_US.UTF-8")>]
    [<TestCase("LANG", "en_US.utf8")>]
    let ``an environment entry that leaves the launch and the output's encoding alone reaches the guest``
        (name : string)
        (value : string)
        : unit
        =
        laidOut
            "PrintsArguments"
            printsArgumentsImage.Value
            None
            (fun dllPath ->
                let run =
                    RealRuntime.captureAssemblyInPlace
                        AppContextProperties.empty
                        [ EnvironmentPal.nameValueEntry name value ]
                        [| name ; "\u00e9\u4e2d" |]
                        dllPath

                (run.Result, run.Stdout, run.Stderr)
                |> shouldEqual (
                    RealRuntimeResult.NormalExit 0,
                    value + Environment.NewLine + "\u00e9\u4e2d" + Environment.NewLine,
                    ""
                )
            )

    /// Writes two lines to stdout, the second with no newline and the first ended by "\r\n", one
    /// line to stderr, and exits 3; or, given the argument `throw`, writes one line to stdout and
    /// throws.
    let private writesImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "Writes"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "throw")
        {
            Console.Out.Write("before the throw\n");
            Console.Out.Flush();
            throw new InvalidOperationException("thrown by the guest");
        }
        Console.Out.Write("first\r\nsecond");
        Console.Error.Write("on stderr\n");
        return 3;
    }
}
"""
                ]

    [<Test>]
    let ``stdout, stderr and the ending are captured, as lines`` () : unit =
        laidOut
            "Writes"
            writesImage.Value
            None
            (fun dllPath ->
                RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [||] dllPath
                |> shouldEqual
                    {
                        Result = RealRuntimeResult.NormalExit 3
                        Stdout = "first" + Environment.NewLine + "second" + Environment.NewLine
                        Stderr = "on stderr" + Environment.NewLine
                    }

                let thrown =
                    RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "throw" |] dllPath

                thrown.Stdout |> shouldEqual ("before the throw" + Environment.NewLine)

                match thrown.Result with
                | RealRuntimeResult.UnhandledException report ->
                    report
                    |> shouldContainText "System.InvalidOperationException: thrown by the guest"
                | other -> failwith $"expected an unhandled exception, got %A{other}"
            )

    /// Exits as its first argument says: `exit <n>`, `throw`, or `failfast`; or, given `args`,
    /// prints its command line joined by `|`, the first element by its file name alone, and exits
    /// 0; or, given `framework`, prints the directory CoreLib was loaded from and exits 0; or,
    /// given `cwd`, prints the name of its working directory and whether `EndsAsTold.dll` is in
    /// it, and exits 0.
    ///
    /// The host resolves symbolic links in these paths (`/tmp` on macOS, the Nix store's links),
    /// so the guest cannot print one as the test spells it.
    let private endsAsToldImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "EndsAsTold"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;
using System.IO;

public static class Program
{
    public static int Main(string[] args)
    {
        switch (args[0])
        {
            case "exit":
                return int.Parse(args[1]);
            case "throw":
                throw new InvalidOperationException("thrown by the guest");
            case "failfast":
                Environment.FailFast("failed fast by the guest");
                return 1;
            case "args":
                var commandLine = Environment.GetCommandLineArgs();
                commandLine[0] = Path.GetFileName(commandLine[0]);
                Console.WriteLine("command line: " + string.Join("|", commandLine));
                return 0;
            case "framework":
                Console.WriteLine("framework: " + Path.GetDirectoryName(typeof(object).Assembly.Location));
                return 0;
            case "cwd":
                Console.WriteLine("working directory: " + Path.GetFileName(Directory.GetCurrentDirectory()) + " " + File.Exists("EndsAsTold.dll"));
                return 0;
            default:
                return 100;
        }
    }
}
"""
                ]

    [<Test>]
    let ``executeAssemblyInPlace reports how the guest ended`` () : unit =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                RealRuntime.executeAssemblyInPlace [| "exit" ; "42" |] dllPath
                |> shouldEqual (RealRuntimeResult.NormalExit 42)

                match RealRuntime.executeAssemblyInPlace [| "throw" |] dllPath with
                | RealRuntimeResult.UnhandledException report ->
                    report
                    |> shouldContainText "System.InvalidOperationException: thrown by the guest"
                | other -> failwith $"expected an unhandled exception, got %A{other}"

                match RealRuntime.executeAssemblyInPlace [| "failfast" |] dllPath with
                | RealRuntimeResult.Aborted (ObservedFatalError.FailFast, report) ->
                    report |> shouldContainText "failed fast by the guest"
                | other -> failwith $"expected a FailFast abort, got %A{other}"
            )

    /// The oracle's scratch directory goes in the test host's temp directory, and the guest's
    /// runtime creates files of its own in `/tmp`, so an assembly lying directly in either would see
    /// them in its own directory.
    [<Test>]
    let ``an assembly directly in the temp directory is refused, not run`` ([<Values>] guests : bool) : unit =
        let temp = if guests then "/tmp" else tempDirectory ()

        let dllPath =
            Path.Combine (temp, "pawprint-in-place-test-" + Path.GetRandomFileName () + ".dll")

        File.WriteAllBytes (dllPath, endsAsToldImage.Value)

        try
            let outcome =
                try
                    Ok (RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "exit" ; "0" |] dllPath)
                with e ->
                    Error e.Message

            match outcome with
            | Error message -> message |> shouldContainText "temp directory"
            | Ok run -> failwith $"expected the oracle to refuse an assembly in the temp directory, but it ran: %A{run}"
        finally
            File.Delete dllPath

    /// As above, with the temp directory reached through a symbolic link, which the oracle must
    /// see through.
    [<Test>]
    let ``an assembly in the temp directory, reached through a symbolic link, is refused, not run`` () : unit =
        let name = "pawprint-in-place-test-" + Path.GetRandomFileName ()
        let dllPath = Path.Combine (tempDirectory (), name + ".dll")
        let linkParent = Path.Combine (tempDirectory (), name)
        Directory.CreateDirectory linkParent |> ignore<DirectoryInfo>

        try
            File.WriteAllBytes (dllPath, endsAsToldImage.Value)
            let link = Path.Combine (linkParent, "temp")

            // Absolute, since a relative target is relative to the link's own directory.
            Directory.CreateSymbolicLink (link, tempDirectory ()) |> ignore<FileSystemInfo>

            let outcome =
                try
                    Ok (
                        RealRuntime.captureAssemblyInPlace
                            AppContextProperties.empty
                            []
                            [| "exit" ; "0" |]
                            (Path.Combine (link, name + ".dll"))
                    )
                with e ->
                    Error e.Message

            match outcome with
            | Error message -> message |> shouldContainText "temp directory"
            | Ok run -> failwith $"expected the oracle to refuse an assembly in the temp directory, but it ran: %A{run}"
        finally
            File.Delete dllPath
            // Not recursive, so as to remove the link and not what it names.
            Directory.Delete (Path.Combine (linkParent, "temp"))
            Directory.Delete linkParent

    /// The host runs a link's target from the target's directory, which might be the temp
    /// directory, as here; the oracle refuses a linked assembly file outright.
    [<Test>]
    let ``an assembly file that is a symbolic link is refused, not run`` () : unit =
        let target =
            Path.Combine (tempDirectory (), "pawprint-in-place-test-" + Path.GetRandomFileName () + ".dll")

        File.WriteAllBytes (target, endsAsToldImage.Value)

        try
            laidOut
                "Unused"
                [||]
                None
                (fun unusedPath ->
                    let link = Path.Combine (Path.GetDirectoryName unusedPath, "EndsAsTold.dll")
                    File.CreateSymbolicLink (link, target) |> ignore<FileSystemInfo>

                    let outcome =
                        try
                            Ok (
                                RealRuntime.captureAssemblyInPlace
                                    AppContextProperties.empty
                                    []
                                    [| "exit" ; "0" |]
                                    link
                            )
                        with e ->
                            Error e.Message

                    match outcome with
                    | Error message -> message |> shouldContainText "symbolic link"
                    | Ok run ->
                        failwith
                            $"expected the oracle to refuse an assembly in the temp directory, but it ran: %A{run}"
                )
        finally
            File.Delete target

    /// As above, with the temp directory spelled in other case, which a case-insensitive
    /// filesystem takes for the same directory. Ignored on a case-sensitive one, where the
    /// spelling does not reach the assembly.
    [<Test>]
    let ``an assembly in the temp directory, spelled in other case, is refused, not run`` () : unit =
        let temp = Path.TrimEndingDirectorySeparator (tempDirectory ())

        let flipped =
            Path.Combine (
                Path.GetDirectoryName temp,
                Path.GetFileName temp
                |> String.map (fun c ->
                    if Char.IsUpper c then
                        Char.ToLowerInvariant c
                    else
                        Char.ToUpperInvariant c
                )
            )

        let name = "pawprint-in-place-test-" + Path.GetRandomFileName () + ".dll"
        let dllPath = Path.Combine (temp, name)
        File.WriteAllBytes (dllPath, endsAsToldImage.Value)

        try
            if flipped = temp || not (File.Exists (Path.Combine (flipped, name))) then
                Assert.Ignore $"the temp directory %s{temp} has no other spelling on this filesystem"

            let outcome =
                try
                    Ok (
                        RealRuntime.captureAssemblyInPlace
                            AppContextProperties.empty
                            []
                            [| "exit" ; "0" |]
                            (Path.Combine (flipped, name))
                    )
                with e ->
                    Error e.Message

            match outcome with
            | Error message -> message |> shouldContainText "temp directory"
            | Ok run -> failwith $"expected the oracle to refuse an assembly in the temp directory, but it ran: %A{run}"
        finally
            File.Delete dllPath

    [<Test>]
    let ``a relative path to the assembly names the same assembly`` () : unit =
        // Under the test host's working directory, since a relative path climbing out of it with
        // `..` is refused, so the relative path is a directory and a file name, which names
        // nothing from the guest's working directory.
        laidOutUnder
            Environment.CurrentDirectory
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                let relative = Path.GetRelativePath (Environment.CurrentDirectory, dllPath)

                relative
                |> shouldEqual (Path.Combine (Path.GetFileName (Path.GetDirectoryName dllPath), "EndsAsTold.dll"))

                File.Exists (Path.Combine (Path.GetDirectoryName dllPath, relative))
                |> shouldEqual false

                RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "exit" ; "5" |] relative
                |> _.Result
                |> shouldEqual (RealRuntimeResult.NormalExit 5)
            )

    /// A `.` inside the path changes nothing, so it is accepted.
    [<Test>]
    let ``a path with . inside it names the same assembly`` () : unit =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                let dotted =
                    Path.Combine (Path.GetDirectoryName dllPath, ".", Path.GetFileName dllPath)

                RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "exit" ; "5" |] dotted
                |> _.Result
                |> shouldEqual (RealRuntimeResult.NormalExit 5)
            )

    /// A Unix file name may hold a backslash, which hostfxr, deriving one runtimeconfig's name
    /// from another's, takes for a separator.
    [<Test>]
    let ``an assembly whose file name holds a backslash runs`` () : unit =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "a backslash separates directories on Windows"

        laidOut
            "Ends\\AsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                Path.GetFileName dllPath |> shouldEqual "Ends\\AsTold.dll"

                RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "exit" ; "5" |] dllPath
                |> _.Result
                |> shouldEqual (RealRuntimeResult.NormalExit 5)
            )

    /// A final `.` names a directory to the operating system, so `EndsAsTold.dll/.` names
    /// nothing; `Path.GetFullPath` would drop it and run the file.
    [<Test>]
    let ``a path ending in . is refused, not run`` () : unit =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                let dotted = dllPath + string<char> Path.DirectorySeparatorChar + "."

                let outcome =
                    try
                        Ok (RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "exit" ; "5" |] dotted)
                    with e ->
                        Error e.Message

                match outcome with
                | Error message -> message |> shouldContainText "'.'"
                | Ok run -> failwith $"expected the oracle to refuse a path with '.' in it, but it ran: %A{run}"
            )

    /// A `..` after a symbolic link climbs from the link's target as the operating system walks
    /// the path, but from the directory holding the link as `System.IO` reads it, so the oracle
    /// refuses a path with `..` in it rather than run a different assembly from the one named.
    [<Test>]
    let ``a path with .. in it is refused, not run`` () : unit =
        laidOut
            "Unused"
            [||]
            None
            (fun unusedPath ->
                let root = Path.GetDirectoryName unusedPath
                let package = Path.Combine (root, "package")

                Directory.CreateDirectory (Path.Combine (package, "sub"))
                |> ignore<DirectoryInfo>

                File.WriteAllBytes (Path.Combine (package, "EndsAsTold.dll"), endsAsToldImage.Value)
                let app = Path.Combine (root, "app")
                Directory.CreateDirectory app |> ignore<DirectoryInfo>

                Directory.CreateSymbolicLink (Path.Combine (app, "current"), Path.Combine (package, "sub"))
                |> ignore<FileSystemInfo>

                // Spelled out rather than through `Path.Combine`, which keeps the `..` anyway.
                let climbing =
                    String.Join (
                        string<char> Path.DirectorySeparatorChar,
                        [| app ; "current" ; ".." ; "EndsAsTold.dll" |]
                    )

                // The decoy that a reading by spelling would run.
                File.WriteAllBytes (Path.Combine (app, "EndsAsTold.dll"), endsAsToldImage.Value)

                let outcome =
                    try
                        Ok (
                            RealRuntime.captureAssemblyInPlace
                                AppContextProperties.empty
                                []
                                [| "exit" ; "5" |]
                                climbing
                        )
                    with e ->
                        Error e.Message

                match outcome with
                | Error message -> message |> shouldContainText "'..'"
                | Ok run -> failwith $"expected the oracle to refuse a path with '..' in it, but it ran: %A{run}"
            )

    [<Test>]
    let ``the guest's working directory is the assembly's directory`` () : unit =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                let run =
                    RealRuntime.captureAssemblyInPlace AppContextProperties.empty [] [| "cwd" |] dllPath

                (run.Result, run.Stdout)
                |> shouldEqual (
                    RealRuntimeResult.NormalExit 0,
                    $"working directory: %s{Path.GetFileName (Path.GetDirectoryName dllPath)} True"
                    + Environment.NewLine
                )
            )

    [<Test>]
    let ``executeAssemblyInPlace starts the guest with its arguments after the assembly's path`` () : unit =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            None
            (fun dllPath ->
                RealRuntime.executeAssemblyInPlace [| "args" ; "two words" ; "" |] dllPath
                |> shouldEqual (RealRuntimeResult.NormalExit 0)

                // Echoed to the test's own output.
                TestExecutionContext.CurrentContext.CurrentResult.Output
                |> shouldContainText ("command line: EndsAsTold.dll|args|two words|" + Environment.NewLine)

                let run =
                    RealRuntime.captureAssemblyInPlace
                        AppContextProperties.empty
                        []
                        [| "args" ; "two words" ; "" |]
                        dllPath

                (run.Result, run.Stdout)
                |> shouldEqual (
                    RealRuntimeResult.NormalExit 0,
                    "command line: EndsAsTold.dll|args|two words|" + Environment.NewLine
                )
            )

    [<Test>]
    let ``executeAssemblyInPlace runs the framework under test and leaves the runtimeconfig beside the assembly alone``
        ()
        : unit
        =
        laidOut
            "EndsAsTold"
            endsAsToldImage.Value
            (Some besideRuntimeConfig)
            (fun dllPath ->
                let before = directoryContents dllPath

                RealRuntime.executeAssemblyInPlace [| "framework" |] dllPath
                |> shouldEqual (RealRuntimeResult.NormalExit 0)

                // Echoed to the test's own output.
                let printed =
                    TestExecutionContext.CurrentContext.CurrentResult.Output.Split Environment.NewLine
                    |> Array.choose (fun line ->
                        if line.StartsWith ("framework: ", StringComparison.Ordinal) then
                            Some (line.Substring "framework: ".Length)
                        else
                            None
                    )

                printed
                |> Array.map FrameworkUnderTest.resolveLinks
                |> shouldEqual
                    [|
                        FrameworkUnderTest.resolveLinks (FrameworkUnderTest.sharedFrameworkDirectory ())
                    |]

                directoryContents dllPath |> shouldEqual before
            )
