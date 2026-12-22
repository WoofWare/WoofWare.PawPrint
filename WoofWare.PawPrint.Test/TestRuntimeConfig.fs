namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Text.Json
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Tests for reading AppContext properties from runtimeconfig files.
///
/// `WoofWare.DotnetRuntimeLocator` does the reading, and holds itself to the real hosts in its own
/// tests. These pin what PawPrint relies on it for, and that PawPrint gives it the right question.
///
/// The expected strings in `theMeasuredHostpolicyMapping` below were *measured*, by handing a real
/// .NET 10 host a `runtimeconfig.json` containing each shape and printing what
/// `AppContext.GetData` returned.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRuntimeConfig =

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    /// Wrap a `configProperties` body in the surrounding document the SDK emits.
    let private document (configProperties : string) : string =
        $$"""
        {
          "runtimeOptions": {
            "tfm": "net10.0",
            "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
            "configProperties": {{configProperties}}
          }
        }
        """

    /// `parse`, given files which exist and an environment without `DOTNET_ROLL_FORWARD`.
    let private parseFiles
        (dev : byte[] option)
        (main : byte[] option)
        : Result<Map<string, string>, RuntimeConfigError>
        =
        RuntimeConfig.parse
            {
                Main = main
                Dev = dev
                RollForwardVariable = None
            }
        |> Result.map AppContextProperties.toMap

    /// `parse` takes the file's bytes, because the encoding rules are part of what it is
    /// reproducing; the overwhelming majority of these tests care only about the JSON, so
    /// they go through UTF-8 here and the encoding-specific ones build their own bytes.
    let private parseBytesOk (json : byte[]) : Map<string, string> =
        match parseFiles None (Some json) with
        | Ok props -> props
        | Error e -> failwith $"expected a successful parse, but got: %s{e.Message}"

    let private parseBytesErrorCase (json : byte[]) : RuntimeConfigError =
        match parseFiles None (Some json) with
        | Error e -> e
        | Ok props -> failwith $"expected a failed parse, but got: %O{Map.toList props}"

    let private parseBytesError (json : byte[]) : string = (parseBytesErrorCase json).Message

    let private parseOk (json : string) : Map<string, string> =
        parseBytesOk (Text.Encoding.UTF8.GetBytes json)

    let private parseError (json : string) : string =
        parseBytesError (Text.Encoding.UTF8.GetBytes json)

    /// Why PawPrint cannot say what a real host makes of `json`, which must be so.
    let private parseNotReproducible (json : string) : string =
        match parseBytesErrorCase (Text.Encoding.UTF8.GetBytes json) with
        | RuntimeConfigError.NotReproducible message -> message
        | RuntimeConfigError.HostWouldReject message ->
            failwith $"expected NotReproducible, but got HostWouldReject: %s{message}"

    // ------------------------------------------------------------------
    // The measured oracle.
    // ------------------------------------------------------------------

    /// Every row here was produced by a real .NET 10 host, not by reading hostpolicy's
    /// source. If one of these ever fails, PawPrint has started lying to guests about
    /// what their own `runtimeconfig.json` says.
    let private theMeasuredHostpolicyMapping : (string * string) list =
        [
            // Strings arrive unescaped: hostpolicy takes `GetString()`, so what the guest
            // sees is the *decoded* value, not the JSON spelling of it.
            "\"hello world\"", "hello world"
            "\"he said \\\"hi\\\"\"", "he said \"hi\""
            "\"a\\\\b\\tc\\nd\"", "a\\b\tc\nd"
            "\"\"", ""
            "\"\\ud83d\\udc36 pawprint\"", "\U0001F436 pawprint"
            // Booleans are the shape every feature switch uses, `EventSource.IsSupported`
            // included, and are what `AppContext.TryGetSwitch` can `bool.TryParse`.
            "true", "true"
            "false", "false"
            // Integers keep full int64/uint64 precision: rapidjson stores them as integers,
            // so this is exact rather than routed through a double.
            "50", "50"
            "-7", "-7"
            "2147483648", "2147483648"
            "9007199254740993", "9007199254740993" // not representable as a double
            "0", "0"
            "-0", "0" // canonicalised: rapidjson has no negative integer zero
            "-9223372036854775808", "-9223372036854775808" // int64 min
            "18446744073709551615", "18446744073709551615" // uint64 max
            "null", "null"
            // Arrays and objects are written back out without whitespace.
            """[1, "two", false]""", """[1,"two",false]"""
            """{"a": 1, "b": [2]}""", """{"a":1,"b":[2]}"""
        ]

    [<Test>]
    let ``matches the measured hostpolicy mapping`` () =
        for jsonValue, expected in theMeasuredHostpolicyMapping do
            let parsed = parseOk (document $"""{{ "P": {jsonValue} }}""")
            parsed |> shouldEqual (Map.ofList [ "P", expected ])

    // ------------------------------------------------------------------
    // Values we deliberately refuse.
    // ------------------------------------------------------------------

    /// Reals are re-serialised by rapidjson's `Writer`, which means Grisu2 plus `dtoa.h`'s
    /// five-branch `Prettify` — `1e2` becomes `100.0`, `0.1000000000000000055511151231257827`
    /// becomes `0.1`, `1e-7` stays `1e-7`. Nothing here reproduces that formatting, so rather than
    /// seed a string that differs from what the guest would see on CoreCLR, we refuse the file.
    /// Each of these was measured too; `wouldHaveBeen` is what a real host produces.
    let private theRefusedNumbers : (string * string) list =
        [
            "1.5", "1.5"
            "1.0", "1.0"
            "1e2", "100.0"
            "1E+2", "100.0"
            "-0.0", "-0.0"
            "5.0", "5.0"
            "1e-7", "1e-7"
            "0.1000000000000000055511151231257827", "0.1"
            // Integer-shaped, but wider than uint64, so a real host holds it as a double.
            "99999999999999999999", "100000000000000000000.0"
        ]

    [<Test>]
    let ``refuses the numbers whose formatting we do not reproduce`` () =
        for number, _wouldHaveBeen in theRefusedNumbers do
            for value in [ number ; $"[%s{number}]" ; $"{{\"k\": %s{number}}}" ] do
                let err = parseNotReproducible (document $"""{{ "Some.Property": %s{value} }}""")
                // The diagnostic has to name the offending property, or a user with a 40-property
                // config has no way to find it.
                err |> shouldContainText "Some.Property"
                err |> shouldContainText number

    [<Test>]
    let ``a refused value does not discard the properties around it`` () =
        // The whole file is refused: seeding a partial property set would leave a
        // guest silently missing a feature switch, which is the failure we are avoiding.
        parseError (document """{ "Good": "yes", "Bad": 1.5, "AlsoGood": true }""")
        |> shouldContainText "Bad"

    // ------------------------------------------------------------------
    // Names the hosting layer owns.
    // ------------------------------------------------------------------

    /// Populated by `hostpolicy_context.cpp` *before* it walks `configProperties`, so a config
    /// entry reusing one of these names makes `coreclr_property_bag_t::add` return false and
    /// the launch fail with `LibHostDuplicateProperty` — plus `HOST_RUNTIME_CONTRACT`, which
    /// is added afterwards but checked the same way.
    let private hostOwnedNames : string list =
        [
            "TRUSTED_PLATFORM_ASSEMBLIES"
            "NATIVE_DLL_SEARCH_DIRECTORIES"
            "PLATFORM_RESOURCE_ROOTS"
            "APP_CONTEXT_BASE_DIRECTORY"
            "APP_CONTEXT_DEPS_FILES"
            "FX_DEPS_FILE"
            "PROBING_DIRECTORIES"
            "RUNTIME_IDENTIFIER"
            "HOST_RUNTIME_CONTRACT"
        ]

    [<Literal>]
    let private SetAppPathsSwitch = "Microsoft.NETCore.DotNetHostPolicy.SetAppPaths"

    /// A runtimeconfig file setting `properties` and nothing else, as strings.
    let private fileSetting (properties : Map<string, string>) : byte[] =
        JsonSerializer.Serialize properties |> document |> Text.Encoding.UTF8.GetBytes

    /// What `parse` makes of a `runtimeconfig.dev.json` and a `runtimeconfig.json` setting these.
    let private combineResult
        (dev : Map<string, string>)
        (main : Map<string, string>)
        : Result<Map<string, string>, RuntimeConfigError>
        =
        // Two files which both name a framework are read differently by different hosts, which is
        // not what these tests are about.
        let dev =
            $$"""{ "runtimeOptions": { "configProperties": {{JsonSerializer.Serialize dev}} } }"""
            |> Text.Encoding.UTF8.GetBytes

        parseFiles (Some dev) (Some (fileSetting main))

    let private combineOk (dev : Map<string, string>) (main : Map<string, string>) : Map<string, string> =
        match combineResult dev main with
        | Ok props -> props
        | Error e -> failwith $"expected properties, but got: %s{e.Message}"

    let private combineError (dev : Map<string, string>) (main : Map<string, string>) : string =
        match combineResult dev main with
        | Error e -> e.Message
        | Ok props -> failwith $"expected a refusal, but got: %O{Map.toList props}"

    [<Test>]
    let ``a property the hosting layer owns is refused`` () =
        // Accepting one would run a configuration that cannot launch on a real runtime, and
        // would hand the guest a forged built-in: PawPrint populates none of these itself
        // (see docs/divergences.md), so there is nothing to collide with and the value would
        // simply be believed.
        for name in hostOwnedNames do
            combineError Map.empty (Map.ofList [ name, "forged" ]) |> shouldContainText name

    [<Test>]
    let ``a host-owned name is fatal wherever it came from`` () =
        // hostpolicy merges the dev sidecar into the same `m_properties` the main config
        // writes to, and the duplicate is only detected afterwards, when `hostpolicy_context`
        // fills the property bag from the merged set. So a host-owned name in the *dev* file
        // is just as fatal, and must not be quietly dropped as "a broken dev file".
        for name in hostOwnedNames do
            combineError (Map.ofList [ name, "forged" ]) Map.empty |> shouldContainText name

    [<Test>]
    let ``the comparison is case-sensitive, as the host's is`` () =
        // `coreclr_property_bag_t::add` looks the key up in an `unordered_map` with default
        // equality, so only the exact spelling collides. A lowercased name is an ordinary
        // property to a real host, and must be one here.
        combineOk Map.empty (Map.ofList [ "trusted_platform_assemblies", "not the real one" ])
        |> shouldEqual (Map.ofList [ "trusted_platform_assemblies", "not the real one" ])

    [<Test>]
    let ``STARTUP_HOOKS is refused, because the environment has a say in it`` () =
        // A config is a supported source of it, but the host puts `DOTNET_STARTUP_HOOKS` from the
        // environment before the config's value.
        for dev, main in
            [
                Map.empty, Map.ofList [ "STARTUP_HOOKS", "/hooks/one.dll" ]
                Map.ofList [ "STARTUP_HOOKS", "/hooks/one.dll" ], Map.empty
            ] do
            match combineResult dev main with
            | Error (RuntimeConfigError.NotReproducible message) -> message |> shouldContainText "STARTUP_HOOKS"
            | other -> failwith $"expected STARTUP_HOOKS to be refused as not reproducible, but got %A{other}"

    /// The host's own refusal: the pair of `APP_PATHS` and the switch is a duplicate property.
    let private shouldBeHostDuplicateOfAppPaths (result : Result<Map<string, string>, RuntimeConfigError>) : unit =
        match result with
        | Error (RuntimeConfigError.HostWouldReject message) -> message |> shouldContainText "APP_PATHS"
        | other -> failwith $"expected the host to reject APP_PATHS as a duplicate, but got %A{other}"

    /// A real host may launch it, but what the guest reads back differs between versions.
    let private shouldRefuseAppPaths (result : Result<Map<string, string>, RuntimeConfigError>) : unit =
        match result with
        | Error (RuntimeConfigError.NotReproducible message) -> message |> shouldContainText "APP_PATHS"
        | other -> failwith $"expected APP_PATHS to be refused as not reproducible, but got %A{other}"

    [<Test>]
    let ``APP_PATHS is host-owned only when the SetAppPaths switch asks for it`` () =
        // The conditional case: `APP_PATHS` is added after the loop and only when
        // `Microsoft.NETCore.DotNetHostPolicy.SetAppPaths` is true, so only the pair is a
        // duplicate. Alone, a real host passes it to CoreCLR, and PawPrint refuses it for its
        // own reason (see the section on application paths below).
        combineResult Map.empty (Map.ofList [ "APP_PATHS", "/somewhere" ])
        |> shouldRefuseAppPaths

        combineResult Map.empty (Map.ofList [ "APP_PATHS", "/somewhere" ; SetAppPathsSwitch, "true" ])
        |> shouldBeHostDuplicateOfAppPaths

        // The switch is compared case-insensitively in both name and value (`pal::strcasecmp`),
        // and anything other than "true" leaves APP_PATHS to the config.
        combineResult
            Map.empty
            (Map.ofList
                [
                    "APP_PATHS", "/somewhere"
                    "microsoft.netcore.dotnethostpolicy.setapppaths", "TRUE"
                ])
        |> shouldBeHostDuplicateOfAppPaths

        combineResult Map.empty (Map.ofList [ "APP_PATHS", "/somewhere" ; SetAppPathsSwitch, "false" ])
        |> shouldRefuseAppPaths

    [<Test>]
    let ``the APP_PATHS pair is fatal even when split across the two sidecars`` () =
        // Neither file is a duplicate alone: a real host reads both into one set of properties,
        // and only then discovers the pair.
        combineResult (Map.ofList [ "APP_PATHS", "/somewhere" ]) (Map.ofList [ SetAppPathsSwitch, "true" ])
        |> shouldBeHostDuplicateOfAppPaths

        combineResult (Map.ofList [ SetAppPathsSwitch, "true" ]) (Map.ofList [ "APP_PATHS", "/somewhere" ])
        |> shouldBeHostDuplicateOfAppPaths

    [<Test>]
    let ``APP_PATHS with configs which disagree about the switch is not reproducible`` () =
        // Whether the pair is fatal depends on which file's value of the switch the host keeps,
        // so this must not be reported as an app no real host launches.
        combineResult
            (Map.ofList [ "APP_PATHS", "/somewhere" ; SetAppPathsSwitch, "true" ])
            (Map.ofList [ SetAppPathsSwitch, "false" ])
        |> shouldRefuseAppPaths

    // ------------------------------------------------------------------
    // Application paths, which PawPrint's binder does not model.
    // ------------------------------------------------------------------

    // CoreCLR reads the property named exactly `APP_PATHS` into its binder
    // (`CorHost2::CreateAppDomainWithManager` in `corhost.cpp`, compared with `u16_strcmp`), and
    // the binder probes those directories for any name the trusted platform assemblies lack.
    // Measured on real .NET 10.0.14 and 11.0.0-rc.3 (2026-11-19): a config whose `APP_PATHS`
    // names a directory holding an assembly which no `deps.json` names binds that assembly by
    // name, and the same config spelled `app_paths` or `App_Paths` does not.

    [<Test>]
    let ``a config setting APP_PATHS is refused: the binder does not model application paths`` () =
        combineResult Map.empty (Map.ofList [ "APP_PATHS", "/somewhere" ])
        |> shouldRefuseAppPaths

        // The dev sidecar's properties reach CoreCLR too.
        combineResult (Map.ofList [ "APP_PATHS", "/somewhere" ]) Map.empty
        |> shouldRefuseAppPaths

        // Even a value that lists no directory. It binds nothing extra, but .NET 11 reads it
        // back from the binder, so `AppContext.GetData("APP_PATHS")` is null there (measured
        // 2026-11-19, where .NET 10 returns the empty string), and PawPrint does not model that.
        combineResult Map.empty (Map.ofList [ "APP_PATHS", "" ]) |> shouldRefuseAppPaths

    [<Test>]
    let ``another spelling of APP_PATHS is an ordinary property`` () =
        for name in
            [
                "app_paths"
                "App_Paths"
                "APP_PATHS "
                " APP_PATHS"
                "APP-PATHS"
                "APP_PATH"
            ] do
            combineOk Map.empty (Map.ofList [ name, "/somewhere" ])
            |> shouldEqual (Map.ofList [ name, "/somewhere" ])

    [<Test>]
    let ``only the exact spelling of APP_PATHS is refused, over every casing of it`` () =
        // CoreCLR compares with `u16_strcmp`, so every recasing but the identity is an ordinary
        // property. The name has eight letters, so all 256 casings are enumerated: the identity
        // is one of them, and an insensitive comparison fails on each of the other 255.
        let letterPositions =
            "APP_PATHS"
            |> Seq.indexed
            |> Seq.filter (fun (_, c) -> Char.IsLetter c)
            |> Seq.map fst
            |> Seq.toList

        letterPositions.Length |> shouldEqual 8

        let casing (mask : int) : string =
            "APP_PATHS"
            |> Seq.mapi (fun i c ->
                match List.tryFindIndex ((=) i) letterPositions with
                | Some bit when (mask >>> bit) &&& 1 = 1 -> Char.ToLowerInvariant c
                | _ -> c
            )
            |> Seq.toArray
            |> System.String

        let names = [ 0..255 ] |> List.map casing
        names |> List.distinct |> List.length |> shouldEqual 256

        for name in names do
            let result = combineResult Map.empty (Map.ofList [ name, "/somewhere" ])

            if String.Equals (name, "APP_PATHS", StringComparison.Ordinal) then
                shouldRefuseAppPaths result
            else
                match result with
                | Ok props -> props |> shouldEqual (Map.ofList [ name, "/somewhere" ])
                | Error e -> failwith $"expected %s{name} to be an ordinary property, but got %s{e.Message}"

    [<Test>]
    let ``a hand-built GuestConfig cannot carry APP_PATHS past the refusal`` () =
        // The refusal is where every AppContext seed passes, not only where a runtimeconfig is
        // read: a host can build `GuestConfig.AppContext` with `ofMap` and never call `parse`.
        let image =
            Roslyn.compile [ "class AppPathsHandBuilt { static int Main() { return 0; } }" ]

        // The default kernel's flavour, so that `APP_PATHS` is the only thing wrong with this run.
        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let _, loggerFactory = LoggerFactory.makeTest ()
        use loggerFactory = loggerFactory

        use peImage = new MemoryStream (image)

        let hostConfig =
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        AppContext = AppContextProperties.ofMap (Map.ofList [ "APP_PATHS", "/somewhere" ])
                    }
            }

        let exn =
            Assert.Throws<exn> (fun () ->
                Program.run loggerFactory (Some "AppPathsHandBuilt.cs") peImage hostConfig
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        exn.Message |> shouldContainText "GuestConfig.AppContext"
        exn.Message |> shouldContainText "does not model application paths"

    // ------------------------------------------------------------------
    // Document structure.
    // ------------------------------------------------------------------

    [<Test>]
    let ``absent configProperties yields no properties`` () =
        // hostpolicy's `FindMember` simply misses, which is not an error: a
        // runtimeconfig.json with no configProperties is completely normal.
        parseOk """{ "runtimeOptions": { "tfm": "net10.0" } }"""
        |> shouldEqual Map.empty

        parseOk """{ "runtimeOptions": {} }""" |> shouldEqual Map.empty
        parseOk (document "{}") |> shouldEqual Map.empty

    [<Test>]
    let ``a present document with no runtimeOptions is invalid`` () =
        // `ensure_parsed` returns false when the document has no `runtimeOptions` member, so
        // a real host rejects the config outright. Only an *absent* file is benign, and that
        // distinction belongs to the caller — `HostRuntimeConfig` makes it.
        parseError """{}""" |> shouldContainText "runtimeOptions"
        parseError """{ "notRuntimeOptions": {} }""" |> ignore

    [<Test>]
    let ``an explicitly null runtimeOptions supplies nothing`` () =
        // `parse_opts` short-circuits to success on a null value, so this is a valid config
        // rather than a wrong-shape error.
        parseOk """{ "runtimeOptions": null }""" |> shouldEqual Map.empty

    [<Test>]
    let ``duplicate sections take the first occurrence`` () =
        // rapidjson's `FindMember` returns the first match. `JsonElement.TryGetProperty`
        // returns the *last*, so this is exactly where a naive reader silently disagrees with
        // the host about which block is in force.
        parseOk
            """{ "runtimeOptions": { "configProperties": { "P": "first" } },
                 "runtimeOptions": { "configProperties": { "P": "second" } } }"""
        |> shouldEqual (Map.ofList [ "P", "first" ])

        parseOk
            """{ "runtimeOptions": { "configProperties": { "P": "first" },
                                     "configProperties": { "P": "second" } } }"""
        |> shouldEqual (Map.ofList [ "P", "first" ])

    [<Test>]
    let ``sibling runtimeOptions keys are ignored`` () =
        // `tfm`, `framework`, `rollForward`, … are hostfxr's business, not ours.
        parseOk (document """{ "P": "v" }""") |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``a property set twice to different values is refused`` () =
        // .NET 11 keeps the first and .NET 7 to 10 keep the last, so which the guest would see
        // depends on the host.
        let err = parseNotReproducible (document """{ "P": "first", "P": "second" }""")
        err |> shouldContainText "'P'"
        err |> shouldContainText "first"
        err |> shouldContainText "second"

        parseNotReproducible (document """{ "P": 1.5, "P": "final" }""")
        |> shouldContainText "'P'"

        parseNotReproducible (document """{ "P": "fine", "P": 1.5 }""")
        |> shouldContainText "'P'"

    [<Test>]
    let ``a property set twice to one value has that value`` () =
        parseOk (document """{ "P": "same", "P": "same" }""")
        |> shouldEqual (Map.ofList [ "P", "same" ])

        // By what the host makes of the value, not by its spelling.
        parseOk (document """{ "P": "true", "P": true, "P": "tr\u0075e" }""")
        |> shouldEqual (Map.ofList [ "P", "true" ])

    [<Test>]
    let ``names and values are truncated at an interior NUL`` () =
        // Both go into a `pal::string_t` assigned from a `char_t*`, which stops at the NUL.
        // For values this is invisible either way (the guest's `new string(char*)` would stop
        // there too), but for *names* it decides identity: these two are one property to a
        // real host. Were they kept distinct, both would reach `AppContext.Setup` and its
        // `Dictionary.Add` would throw on the duplicate key.
        parseOk (document "{ \"A\\u0000X\": \"one\", \"A\\u0000Y\": \"one\" }")
        |> shouldEqual (Map.ofList [ "A", "one" ])

        parseNotReproducible (document "{ \"A\\u0000X\": \"one\", \"A\\u0000Y\": \"two\" }")
        |> shouldContainText "'A'"

        parseOk (document "{ \"P\": \"keep\\u0000drop\" }")
        |> shouldEqual (Map.ofList [ "P", "keep" ])

    [<Test>]
    let ``comments are permitted`` () =
        // The host parses with `kParseCommentsFlag` (json_parser.cpp), so a config with
        // comments is one a real runtime would accept; refusing it would make PawPrint
        // stricter than the thing it emulates.
        parseOk (
            document
                """{ /* why */ "P": "v" // trailing
            }"""
        )
        |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``malformed documents are refused`` () =
        parseError "" |> ignore
        parseError "not json at all" |> ignore
        parseError """{ "runtimeOptions": """ |> ignore
        // rapidjson is not given kParseTrailingCommasFlag, so nor do we allow them.
        parseError (document """{ "P": "v", }""") |> ignore

    // ------------------------------------------------------------------
    // Encoding and framing, which are properties of the *bytes*.
    // ------------------------------------------------------------------

    [<Test>]
    let ``content after the root value is ignored`` () =
        // The host parses with `kParseStopWhenDoneFlag`, which suppresses rapidjson's
        // "document root not singular" error, so it launches these happily. Refusing them
        // would make PawPrint unable to run a program that really runs.
        parseOk (document """{ "P": "v" }""" + """ {"another": "document"}""")
        |> shouldEqual (Map.ofList [ "P", "v" ])

        parseOk (document """{ "P": "v" }""" + " not even json")
        |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``nesting we never look at does not make a document invalid`` () =
        // rapidjson has no configured depth limit, so a real host parses this without comment.
        let deep = String.replicate 200 "[" + String.replicate 200 "]"

        let json =
            $$"""{ "runtimeOptions": { "ignoredSection": {{deep}}, "configProperties": { "P": "v" } } }"""

        parseOk json |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``but nesting is still bounded, and exceeding it is a clean error`` () =
        // A real host has no bound but its stack, so past some depth whether it reads the file
        // depends on the machine. What matters is that reaching ours yields an `Error`, rather than
        // an escaping exception or a wait.
        let deep = String.replicate 100_000 "[" + String.replicate 100_000 "]"

        parseNotReproducible $$"""{ "runtimeOptions": { "ignoredSection": {{deep}} } }"""
        |> shouldContainText "nests"

    /// A one-property document whose name and value bytes are spliced in raw, so that a test
    /// can put bytes there which no `string` could have held.
    let private documentWithRawBytes (nameBytes : byte list) (valueBytes : byte list) : byte[] =
        [
            yield! Text.Encoding.UTF8.GetBytes "{ \"runtimeOptions\": { \"configProperties\": { \""
            yield! nameBytes
            yield! Text.Encoding.UTF8.GetBytes "\": \""
            yield! valueBytes
            yield! Text.Encoding.UTF8.GetBytes "\" } } }"
        ]
        |> Array.ofList

    /// `C0 AF` is an overlong encoding of `/`: a JSON string token as far as the reader is
    /// concerned, but not valid UTF-8.
    let private invalidUtf8 : byte list = [ 0xC0uy ; 0xAFuy ]

    let private asciiBytes (s : string) : byte list =
        Text.Encoding.UTF8.GetBytes s |> List.ofArray

    [<Test>]
    let ``invalid UTF-8 in a value is refused, not thrown`` () =
        // A host on a Unix hands the bytes on, and CoreCLR substitutes U+FFFD for them in a way
        // nothing here reproduces.
        let err = parseBytesError (documentWithRawBytes (asciiBytes "P") invalidUtf8)
        err |> shouldContainText "P"
        err |> shouldContainText "UTF-8"

    [<Test>]
    let ``invalid UTF-8 in a name is refused, not thrown`` () =
        let err =
            parseBytesError (documentWithRawBytes (asciiBytes "Good" @ invalidUtf8) (asciiBytes "v"))

        err |> shouldContainText "UTF-8"

    [<Test>]
    let ``invalid UTF-8 elsewhere in the document is nobody's business`` () =
        // hostpolicy does not validate encoding either (rapidjson is not given
        // `kParseValidateEncodingFlag`), so bytes we never materialise into a property must
        // not condemn a file that a real host reads without complaint.
        let bytes =
            [
                yield! Text.Encoding.UTF8.GetBytes "{ \"runtimeOptions\": { \"ignoredSection\": { \"k\": \""
                yield! invalidUtf8
                yield! Text.Encoding.UTF8.GetBytes "\" }, \"configProperties\": { \"P\": \"v\" } } }"
            ]
            |> Array.ofList

        parseBytesOk bytes |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``invalid UTF-8 in an ignored member's name is nobody's business either`` () =
        // Not just ignored *values*: a sibling member nobody reads must not take the launch down.
        let bytes =
            [
                yield! Text.Encoding.UTF8.GetBytes "{ \"ignored"
                yield! invalidUtf8
                yield!
                    Text.Encoding.UTF8.GetBytes
                        "\": 1, \"runtimeOptions\": { \"configProperties\": { \"P\": \"v\" } } }"
            ]
            |> Array.ofList

        parseBytesOk bytes |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``an escaped section name still matches`` () =
        // rapidjson decodes escapes in names, so `runtimeOptions` is `runtimeOptions` to a real host, and a section
        // spelled that way has to keep working here.
        // Both section names carry their leading letter as a JSON `\u` escape: a spelling no
        // SDK emits, but one every JSON parser must treat as the plain name.
        let r = "\\u0072"
        let c = "\\u0063"

        parseOk $$"""{ "{{r}}untimeOptions": { "{{c}}onfigProperties": { "P": "v" } } }"""
        |> shouldEqual (Map.ofList [ "P", "v" ])

    // ------------------------------------------------------------------
    // Which kind of failure it was.
    // ------------------------------------------------------------------

    /// `parse` fails for two quite different reasons, and a caller has to be able to tell "this
    /// app does not launch on .NET" from "PawPrint cannot say".
    let private classificationCases : (string * byte[] * bool) list =
        // (description, bytes, isHostWouldReject)
        [
            "malformed JSON", Text.Encoding.UTF8.GetBytes "}{ not json", true
            "no runtimeOptions", Text.Encoding.UTF8.GetBytes """{ "other": 1 }""", true
            "runtimeOptions of the wrong shape", Text.Encoding.UTF8.GetBytes """{ "runtimeOptions": [] }""", true
            // The host takes this for an object without checking, which is undefined behaviour.
            "configProperties of the wrong shape",
            Text.Encoding.UTF8.GetBytes """{ "runtimeOptions": { "configProperties": [] } }""",
            false
            "a root that is not an object", Text.Encoding.UTF8.GetBytes "[]", true
            // hostpolicy parses UTF-8 and skips only a UTF-8 BOM, so it refuses this outright.
            "a UTF-16 document",
            Array.append
                (Text.Encoding.Unicode.GetPreamble ())
                (Text.Encoding.Unicode.GetBytes (document """{ "P": "v" }""")),
            true
            // rapidjson stores every number as an int64/uint64 or a double, and errors with
            // kParseErrorNumberTooBig when it fits in none of them — so a magnitude past
            // double's range makes a real host refuse the whole file, wherever in it the number is.
            "a numeric value that overflows a double", Text.Encoding.UTF8.GetBytes (document """{ "P": 1e400 }"""), true
            "a negative overflow", Text.Encoding.UTF8.GetBytes (document """{ "P": -1e400 }"""), true
            "an integer-shaped overflow",
            Text.Encoding.UTF8.GetBytes (document ("""{ "P": 1""" + String.replicate 400 "0" + " }")),
            true
            "an overflow in a section nothing reads",
            Text.Encoding.UTF8.GetBytes """{ "unread": 1e400, "runtimeOptions": {} }""",
            true
            "an unpaired surrogate escape", Text.Encoding.UTF8.GetBytes (document """{ "P": "\ud800" }"""), true
            // These a real host reads without complaint; only we cannot reproduce them.
            "a real-valued property", Text.Encoding.UTF8.GetBytes (document """{ "P": 1.5 }"""), false
            "invalid UTF-8 in a value", documentWithRawBytes (asciiBytes "P") invalidUtf8, false
            // The overflow is a *parse* fault, not a rendering one, so a second occurrence of the
            // property does not save the document. Measured on .NET 10: this file exits 147.
            "an overflowing number in an occurrence a later duplicate shadows",
            Text.Encoding.UTF8.GetBytes (document """{ "P": 1e400, "P": "final" }"""),
            true
        ]

    [<Test>]
    let ``failures are classified by whether a real host would also refuse the file`` () =
        for description, bytes, expectedHostWouldReject in classificationCases do
            let actual =
                match parseBytesErrorCase bytes with
                | RuntimeConfigError.HostWouldReject _ -> true
                | RuntimeConfigError.NotReproducible _ -> false

            if actual <> expectedHostWouldReject then
                failwith $"%s{description}: expected HostWouldReject=%b{expectedHostWouldReject} but got %b{actual}"

    [<Test>]
    let ``a UTF-8 BOM is skipped`` () =
        // `parse_file` steps over exactly these three bytes and parses the rest.
        let bom = [| 0xEFuy ; 0xBBuy ; 0xBFuy |]

        let bytes =
            Array.append bom (Text.Encoding.UTF8.GetBytes (document """{ "P": "v" }"""))

        parseBytesOk bytes |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``other encodings are refused`` () =
        // hostpolicy mmaps the file and parses it as UTF-8, skipping only a UTF-8 BOM, so a
        // UTF-16 or UTF-32 config fails there with "Invalid value" at offset 0 and the app
        // does not launch. `File.ReadAllText` would have sniffed the BOM and decoded it,
        // which is why `parse` takes bytes rather than a string.
        let json = document """{ "P": "v" }"""

        parseBytesError (
            Text.Encoding.Unicode.GetPreamble () |> Array.append
            <| Text.Encoding.Unicode.GetBytes json
        )
        |> ignore

        parseBytesError (
            Text.Encoding.UTF32.GetPreamble () |> Array.append
            <| Text.Encoding.UTF32.GetBytes json
        )
        |> ignore

        // ... and a sanity check that the same document in UTF-8 is fine, so the assertions
        // above are about the encoding rather than about the document.
        parseOk json |> shouldEqual (Map.ofList [ "P", "v" ])

    [<Test>]
    let ``sections of the wrong shape are refused`` () =
        // `parse_opts` returns false for a non-object, non-null `runtimeOptions`, and calls
        // `GetObject()` on `configProperties` without checking — undefined behaviour on any
        // other kind, so there is no behaviour to match and we refuse.
        parseError """{ "runtimeOptions": [] }""" |> ignore
        parseError """{ "runtimeOptions": "no" }""" |> ignore
        parseError """{ "runtimeOptions": { "configProperties": [] } }""" |> ignore
        parseError """{ "runtimeOptions": { "configProperties": "no" } }""" |> ignore
        parseError """{ "runtimeOptions": { "configProperties": null } }""" |> ignore
        parseError """[]""" |> ignore

    // ------------------------------------------------------------------
    // Properties.
    // ------------------------------------------------------------------

    /// A string that can appear as a JSON key or value. Unpaired surrogates are excluded
    /// because they cannot survive a UTF-8 round trip through a real file, so hostpolicy
    /// would never see one; everything else — control characters, quotes, backslashes,
    /// astral planes, and embedded NULs — is fair game.
    let private jsonStringGen : Gen<string> =
        gen {
            let! chars =
                ArbMap.defaults
                |> ArbMap.generate<char>
                |> Gen.filter (Char.IsSurrogate >> not)
                |> Gen.listOf

            let! includeAstral = Gen.frequency [ 1, Gen.constant true ; 4, Gen.constant false ]

            let chars =
                if includeAstral then
                    '\uD83D' :: '\uDC36' :: chars
                else
                    chars

            return System.String (List.toArray chars)
        }

    [<Test>]
    let ``string values survive verbatim up to NUL truncation`` () =
        // The whole rule for string values in one property: what a guest sees is the JSON
        // string *decoded* (so every escape the serialiser chose has to be undone) and then
        // cut at its first NUL, with names cut the same way. Where that leaves one name several
        // times, some hosts keep the first value and others the last, so it is refused if those
        // differ.
        //
        // NULs stay in the generator's alphabet rather than being filtered out. Truncation is
        // the specified behaviour, not an inconvenience, and a generator that dodged it would
        // stop the property from saying anything about the case where it bites.
        let expected (entries : (string * string) list) : Map<string, string> option =
            // Deliberately restated with `Split` rather than the implementation's
            // `IndexOf`/`Substring`, so this is a second opinion and not a transcription.
            let cut (s : string) = s.Split('\000').[0]

            let cutEntries = entries |> List.map (fun (k, v) -> cut k, cut v)
            // `Map.ofList` keeps the last of each name.
            let lastWins = Map.ofList cutEntries
            let firstWins = Map.ofList (List.rev cutEntries)
            if firstWins = lastWins then Some lastWins else None

        let property (entries : (string * string) list) : bool =
            let body =
                entries
                |> List.map (fun (k, v) -> $"{JsonSerializer.Serialize k}: {JsonSerializer.Serialize v}")
                |> String.concat ", "

            let bytes = Text.Encoding.UTF8.GetBytes (document $"{{ {body} }}")

            match parseFiles None (Some bytes), expected entries with
            | Ok actual, Some expected -> actual = expected
            | Error (RuntimeConfigError.NotReproducible _), None -> true
            | _, _ -> false

        // Names which are often one name once cut, with values which are often equal.
        let nameGen =
            Gen.frequency [ 3, jsonStringGen ; 2, Gen.elements [ "P" ; "P\000a" ; "P\000b" ; "Q\000" ] ]

        let valueGen =
            Gen.frequency [ 3, jsonStringGen ; 2, Gen.elements [ "x" ; "x\000z" ; "y" ] ]

        let gen = Gen.zip nameGen valueGen |> Gen.listOf

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

        // The hosts agree about this one, whatever they make of the value in the middle.
        property [ "P", "x" ; "P\000a", "y" ; "P\000b", "x" ] |> shouldEqual true

        expected [ "P", "x" ; "P\000a", "y" ; "P\000b", "x" ]
        |> shouldEqual (Some (Map.ofList [ "P", "x" ]))

    [<Test>]
    let ``integers render as their canonical decimal form`` () =
        // int64 and uint64 between them are exactly the range rapidjson keeps as an
        // integer; anything wider becomes a double, which we refuse.
        let property (i : int64) : bool =
            parseOk (document $"""{{ "P": {i} }}""") = Map.ofList [ "P", string<int64> i ]

        Check.One (config, Prop.forAll (ArbMap.defaults |> ArbMap.arbitrary<int64>) property)

    [<Test>]
    let ``unsigned integers above int64 render as their canonical decimal form`` () =
        let property (u : uint64) : bool =
            parseOk (document $"""{{ "P": {u} }}""") = Map.ofList [ "P", string<uint64> u ]

        Check.One (config, Prop.forAll (ArbMap.defaults |> ArbMap.arbitrary<uint64>) property)

    // ------------------------------------------------------------------
    // Direct construction.
    // ------------------------------------------------------------------

    [<Test>]
    let ``ofMap applies the same NUL truncation`` () =
        AppContextProperties.ofMap (Map.ofList [ "A\000X", "v\000w" ])
        |> AppContextProperties.toMap
        |> shouldEqual (Map.ofList [ "A", "v" ])

    [<Test>]
    let ``overlay lets the later config win key by key`` () =
        let baseline =
            AppContextProperties.ofMap (Map.ofList [ "Shared", "baseline" ; "BaselineOnly", "b" ])

        let overrides =
            AppContextProperties.ofMap (Map.ofList [ "Shared", "override" ; "OverrideOnly", "o" ])

        AppContextProperties.overlay baseline overrides
        |> AppContextProperties.toMap
        |> shouldEqual (Map.ofList [ "Shared", "override" ; "BaselineOnly", "b" ; "OverrideOnly", "o" ])

    [<Test>]
    let ``ofMap rejects names that collide only after truncation`` () =
        // A `Map` has no document order, so there is no principled way to pick a winner;
        // silently dropping one would hand the caller a property set that is not the one they
        // asked for.
        let exn =
            Assert.Throws<exn> (fun () ->
                AppContextProperties.ofMap (Map.ofList [ "A\000X", "one" ; "A\000Y", "two" ])
                |> ignore
            )

        exn.Message |> shouldContainText "NUL"

    // ------------------------------------------------------------------
    // Path derivation.
    // ------------------------------------------------------------------

    [<Test>]
    let ``the config sits beside the assembly`` () =
        RuntimeConfig.pathForAssembly "/a/b/App.dll"
        |> shouldEqual "/a/b/App.runtimeconfig.json"

        // A dot in a directory name must not be mistaken for the extension, and only the
        // final extension of a multi-dot filename is replaced.
        RuntimeConfig.pathForAssembly "/a/v1.2/My.App.dll"
        |> shouldEqual "/a/v1.2/My.App.runtimeconfig.json"

        RuntimeConfig.pathForAssembly "App.dll" |> shouldEqual "App.runtimeconfig.json"

    [<Test>]
    let ``the dev config sits beside the assembly too`` () =
        RuntimeConfig.devPathForAssembly "/a/b/App.dll"
        |> shouldEqual "/a/b/App.runtimeconfig.dev.json"

        RuntimeConfig.devPathForAssembly "/a/v1.2/My.App.dll"
        |> shouldEqual "/a/v1.2/My.App.runtimeconfig.dev.json"

    // ------------------------------------------------------------------
    // The CLI's filesystem half.
    // ------------------------------------------------------------------

    /// Lay out a scratch directory containing a fake `App.dll` plus whichever sidecars the
    /// test wants, and ask `HostRuntimeConfig` what a guest there would be seeded with.
    let private withSidecars (main : string option) (dev : string option) (f : string -> unit) : unit =
        let dir =
            Path.Combine (Path.GetTempPath (), $"pawprint-runtimeconfig-%s{Path.GetRandomFileName ()}")

        Directory.CreateDirectory dir |> ignore

        try
            let dll = Path.Combine (dir, "App.dll")
            File.WriteAllText (dll, "not a real assembly; nothing here opens it")

            match main with
            | None -> ()
            | Some contents -> File.WriteAllText (RuntimeConfig.pathForAssembly dll, contents)

            match dev with
            | None -> ()
            | Some contents -> File.WriteAllText (RuntimeConfig.devPathForAssembly dll, contents)

            f dll
        finally
            Directory.Delete (dir, true)

    [<Test>]
    let ``the guest gets the properties of both configs`` () =
        withSidecars
            (Some (document """{ "Shared": "both", "MainOnly": "main" }"""))
            (Some """{ "runtimeOptions": { "configProperties": { "Shared": "both", "DevOnly": "dev" } } }""")
            (fun dll ->
                HostRuntimeConfig.forAssembly [] dll
                |> AppContextProperties.toMap
                |> shouldEqual (Map.ofList [ "Shared", "both" ; "DevOnly", "dev" ; "MainOnly", "main" ])
            )

    [<Test>]
    let ``configs which disagree about a property stop the launch`` () =
        // .NET 11 lets the dev config win, and .NET 7 to 10 the main one.
        withSidecars
            (Some (document """{ "Shared": "from main" }"""))
            (Some """{ "runtimeOptions": { "configProperties": { "Shared": "from dev" } } }""")
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "Shared"
                exn.Message |> shouldContainText "from main"
                exn.Message |> shouldContainText "from dev"
            )

    [<Test>]
    let ``DOTNET_ROLL_FORWARD in the guest's environment is held to the host's rule`` () =
        withSidecars
            (Some (document """{ "P": "v" }"""))
            None
            (fun dll ->
                for environment in
                    [
                        []
                        [ "DOTNET_ROLL_FORWARD=" ]
                        [ "DOTNET_ROLL_FORWARD=latestmajor" ]
                        // Not that variable.
                        [ "XDOTNET_ROLL_FORWARD=junk" ; "DOTNET_ROLL_FORWARD_TO_PRERELEASE=1" ]
                        // `getenv` gives the first.
                        [ "DOTNET_ROLL_FORWARD=Major" ; "DOTNET_ROLL_FORWARD=junk" ]
                    ] do
                    HostRuntimeConfig.forAssembly environment dll
                    |> AppContextProperties.toMap
                    |> shouldEqual (Map.ofList [ "P", "v" ])

                let exn =
                    Assert.Throws<exn> (fun () ->
                        HostRuntimeConfig.forAssembly [ "A=b" ; "DOTNET_ROLL_FORWARD=junk" ] dll
                        |> ignore
                    )

                exn.Message |> shouldContainText "DOTNET_ROLL_FORWARD"
                exn.Message |> shouldContainText "would refuse to launch"
            )

    [<Test>]
    let ``a dev config alone still supplies properties`` () =
        // hostpolicy reads the dev config whether or not the main one exists, so a switch set
        // only there must still reach the guest.
        withSidecars
            None
            (Some (document """{ "DevOnly": "dev" }"""))
            (fun dll ->
                HostRuntimeConfig.forAssembly [] dll
                |> AppContextProperties.toMap
                |> shouldEqual (Map.ofList [ "DevOnly", "dev" ])
            )

    [<Test>]
    let ``a broken dev config is not fatal`` () =
        // `ensure_dev_config_parsed`'s failures are swallowed: `ensure_parsed` emits a verbose
        // trace and carries on, and `parse_opts`' return value is discarded at the call site.
        // A dev config is a developer convenience; a broken one must not stop the app.
        for broken in [ "}{ not json" ; """{}""" ; """{ "runtimeOptions": [] }""" ] do
            withSidecars
                (Some (document """{ "P": "v" }"""))
                (Some broken)
                (fun dll ->
                    HostRuntimeConfig.forAssembly [] dll
                    |> AppContextProperties.toMap
                    |> shouldEqual (Map.ofList [ "P", "v" ])
                )

    /// Strip every permission bit from `path`, and report whether that actually made it
    /// unreadable — it does not for root, who bypasses the mode entirely.
    let private makeUnreadable (path : string) : bool =
        File.SetUnixFileMode (path, UnixFileMode.None)

        try
            File.ReadAllBytes path |> ignore
            false
        with _ ->
            true

    [<Test>]
    let ``an unreadable dev config is not fatal`` () =
        // hostpolicy does not distinguish "will not open" from "will not parse": both are
        // `parse_file` returning false, and for the dev config `ensure_parsed` merely traces
        // that and carries on. So a dev sidecar we cannot read must be as harmless as a dev
        // sidecar full of nonsense — losing the app to a stray permission bit or a deletion
        // race would be ours alone.
        if OperatingSystem.IsWindows () then
            Assert.Ignore "file modes are a Unix concept"

        withSidecars
            (Some (document """{ "P": "v" }"""))
            (Some (document """{ "DevOnly": "dev" }"""))
            (fun dll ->
                if not (makeUnreadable (RuntimeConfig.devPathForAssembly dll)) then
                    Assert.Ignore "could not make the file unreadable; running as root?"

                HostRuntimeConfig.forAssembly [] dll
                |> AppContextProperties.toMap
                |> shouldEqual (Map.ofList [ "P", "v" ])
            )

    [<Test>]
    let ``an unreadable main config is fatal`` () =
        // The other side of the asymmetry above, pinned so that nobody tidies the two into
        // agreement: for the main config `ensure_parsed` propagates `parse_file`'s failure,
        // and the app does not launch. Running the guest with its feature switches silently
        // dropped is the failure being avoided.
        if OperatingSystem.IsWindows () then
            Assert.Ignore "file modes are a Unix concept"

        withSidecars
            (Some (document """{ "P": "v" }"""))
            None
            (fun dll ->
                if not (makeUnreadable (RuntimeConfig.pathForAssembly dll)) then
                    Assert.Ignore "could not make the file unreadable; running as root?"

                // The exact exception is the filesystem's business (macOS and Linux differ on
                // whether this is an `UnauthorizedAccessException` or an `IOException`); what
                // this test pins is that it escapes rather than being swallowed.
                let exn = Assert.Catch (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "App.runtimeconfig.json"
            )

    [<Test>]
    let ``a dev config with invalid UTF-8 fails cleanly rather than throwing`` () =
        // A real host on a Unix reads these bytes, and the runtime substitutes U+FFFD, so the
        // property exists on a real launch. Dropping the file would start the guest a property
        // short.
        let dir =
            Path.Combine (Path.GetTempPath (), $"pawprint-runtimeconfig-%s{Path.GetRandomFileName ()}")

        Directory.CreateDirectory dir |> ignore

        try
            let dll = Path.Combine (dir, "App.dll")
            File.WriteAllText (dll, "not a real assembly; nothing here opens it")
            File.WriteAllText (RuntimeConfig.pathForAssembly dll, document """{ "P": "v" }""")

            File.WriteAllBytes (
                RuntimeConfig.devPathForAssembly dll,
                documentWithRawBytes (asciiBytes "DevOnly") invalidUtf8
            )

            let exn =
                Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

            exn.Message |> shouldContainText "UTF-8"
            exn.Message |> shouldContainText "App.dll"
        finally
            Directory.Delete (dir, true)

    [<Test>]
    let ``a broken main config is fatal`` () =
        // The opposite of the dev config: this one is the guest's actual configuration, and
        // running with its feature switches silently dropped is the failure we are avoiding.
        withSidecars
            (Some "}{ not json")
            None
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "App.dll"
            )

    [<Test>]
    let ``a dev config we cannot reproduce is fatal, unlike one that is merely broken`` () =
        // `parse` fails for two quite different reasons, and only one of them is hostpolicy's
        // own. A value rapidjson renders perfectly well and we decline to approximate is a
        // file a real launch *acts on*; dropping it would start the guest with a property
        // missing. Contrast `a broken dev config is not fatal` directly above, where the file
        // is one hostpolicy also refuses.
        withSidecars
            (Some (document """{ "P": "v" }"""))
            (Some (document """{ "DevOnly": 1.5 }"""))
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "DevOnly"
            )

    [<Test>]
    let ``an unreproducible dev value cannot smuggle a host-owned name past the check`` () =
        // The case that requires the error split: CoreCLR renders `[]` happily, so the
        // property exists and the launch dies on the duplicate. Swallowing our refusal to
        // render it would drop the property, and with it the collision — PawPrint would run
        // a configuration that cannot start on a real runtime.
        withSidecars
            (Some (document """{ "P": "v" }"""))
            (Some (document """{ "APP_CONTEXT_BASE_DIRECTORY": [] }"""))
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "APP_CONTEXT_BASE_DIRECTORY"
            )

    [<Test>]
    let ``a host-owned name in the dev sidecar stops the launch`` () =
        // The whole point of validating after the merge: this file parses perfectly well, so
        // "a broken dev config is not fatal" must not swallow it. A real host keeps the
        // property and dies with LibHostDuplicateProperty; dropping it would launch a guest
        // whose configuration could never have run.
        withSidecars
            (Some (document """{ "P": "v" }"""))
            (Some (document """{ "APP_CONTEXT_BASE_DIRECTORY": "/forged" }"""))
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "APP_CONTEXT_BASE_DIRECTORY"
            )

    [<Test>]
    let ``the APP_PATHS pair split across sidecars stops the launch`` () =
        withSidecars
            (Some (document $$"""{ "{{SetAppPathsSwitch}}": "true" }"""))
            (Some (document """{ "APP_PATHS": "/somewhere" }"""))
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "APP_PATHS"
            )

    [<Test>]
    let ``a config setting APP_PATHS stops the launch`` () =
        withSidecars
            (Some (document """{ "APP_PATHS": "/somewhere" }"""))
            None
            (fun dll ->
                let exn =
                    Assert.Throws<exn> (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)

                exn.Message |> shouldContainText "APP_PATHS"
            )

    [<Test>]
    let ``a main config that is a directory is fatal, not absent`` () =
        // `pal::fullpath` is `realpath`, which succeeds for a directory, so hostpolicy goes on
        // to mmap it, fails, and treats the main configuration as invalid — the app does not
        // launch. Only ENOENT is "not existing is not an error" there, so only a genuine
        // absence may be absence here; `File.Exists` alone would call this a missing sidecar
        // and start the guest with no properties at all.
        let dir =
            Path.Combine (Path.GetTempPath (), $"pawprint-runtimeconfig-%s{Path.GetRandomFileName ()}")

        Directory.CreateDirectory dir |> ignore

        try
            let dll = Path.Combine (dir, "App.dll")
            File.WriteAllText (dll, "not a real assembly; nothing here opens it")
            Directory.CreateDirectory (RuntimeConfig.pathForAssembly dll) |> ignore

            Assert.Catch (fun () -> HostRuntimeConfig.forAssembly [] dll |> ignore)
            |> ignore
        finally
            Directory.Delete (dir, true)

    [<Test>]
    let ``no sidecars at all means no properties`` () =
        // PawPrint is routinely pointed at a bare dll, and `ensure_parsed` treats a
        // non-existent config as success.
        withSidecars
            None
            None
            (fun dll ->
                HostRuntimeConfig.forAssembly [] dll
                |> AppContextProperties.toMap
                |> shouldEqual Map.empty
            )
