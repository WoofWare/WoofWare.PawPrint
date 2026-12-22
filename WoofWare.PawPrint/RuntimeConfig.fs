namespace WoofWare.PawPrint

open System.IO
open WoofWare.DotnetRuntimeLocator

/// The properties a runtime host seeds `System.AppContext` with before any guest code runs.
///
/// On a real runtime these come from the app's `runtimeconfig.json`: the host reads
/// `runtimeOptions.configProperties` and hands the result to `AppContext.Setup` as a pair of
/// `char**` arrays. By the time managed code can see them every value is a string, whatever
/// its JSON type was — `AppContext.GetData` returns `object`, but the only thing ever stored
/// is a string. That is why this is a `Map<string, string>` and not a map to some JSON value
/// type: the string *is* the property, and the JSON type only decides which string.
///
/// Construct one with `RuntimeConfig.parse` (which reads the files as a real host does) or with
/// `AppContextProperties.ofMap` (for a host that knows its own mind, chiefly tests). The
/// representation is private so that the only way to get one from a config file is through
/// the parser.
///
/// Invariant: no name or value contains an interior NUL. hostpolicy stores both in a
/// `pal::string_t` assigned from a `char_t*`, which truncates there, so a NUL is not a
/// character a property can contain — and the difference is observable, because two names
/// that differ only after a NUL are *one* property to a real host.
type AppContextProperties =
    private
        {
            Values : Map<string, string>
        }

    override this.ToString () : string =
        this.Values
        |> Map.toSeq
        |> Seq.map (fun (k, v) -> $"%s{k}=%s{v}")
        |> String.concat ", "
        |> sprintf "{%s}"

[<RequireQualifiedAccess>]
module AppContextProperties =

    /// No properties at all.
    ///
    /// This is what `HostConfig.Default` supplies, so it is "no properties *from the host*"
    /// rather than "no properties": `Program.prepare` lays the host's over
    /// <see cref="runtimeBaseline"/>, so a guest launched this way still sees that. It is not
    /// what any real .NET process starts with either:
    /// a real host populates eight properties of its own — `TRUSTED_PLATFORM_ASSEMBLIES`,
    /// `APP_CONTEXT_BASE_DIRECTORY` and friends — before it so much as looks at
    /// `configProperties`, and of those PawPrint populates only `APP_CONTEXT_BASE_DIRECTORY`,
    /// and only when `GuestConfig.AssemblyPath` names a path. Nor is it "what a guest sees
    /// when there is no `runtimeconfig.json`": a real host never gets a guest as far as
    /// managed code in that case. See the "host-populated `AppContext` properties" entry in
    /// docs/divergences.md for both, and for why they are deliberate.
    let empty : AppContextProperties =
        {
            Values = Map.empty
        }

    /// Truncate at the first NUL, as hostpolicy's `pal::string_t` assignment from a
    /// `char_t*` does.
    let internal truncateAtNul (s : string) : string =
        match s.IndexOf '\000' with
        | -1 -> s
        | i -> s.Substring (0, i)

    /// Build a property set directly, applying the same NUL truncation a real host would.
    ///
    /// Two names that collide only after truncation are rejected rather than silently
    /// merged: from a `Map` there is no document order to say which should win, so the
    /// caller's intent is genuinely ambiguous.
    let ofMap (values : Map<string, string>) : AppContextProperties =
        let truncated =
            values
            |> Map.toList
            |> List.map (fun (k, v) -> truncateAtNul k, truncateAtNul v)

        let distinctNames = truncated |> List.map fst |> List.distinct

        if distinctNames.Length <> truncated.Length then
            let collisions =
                truncated
                |> List.countBy fst
                |> List.filter (fun (_, n) -> n > 1)
                |> List.map fst

            failwith
                $"AppContextProperties.ofMap: names %A{collisions} are distinct only after an interior NUL, which a real host truncates at, so they would be a single AppContext property. Supply one value per truncated name."

        {
            Values = Map.ofList truncated
        }

    let toMap (properties : AppContextProperties) : Map<string, string> = properties.Values

    let isEmpty (properties : AppContextProperties) : bool = Map.isEmpty properties.Values

    /// Lay `overrides` on top of `baseline`, key by key: a property both set has the value
    /// `overrides` gives it.
    let overlay (baseline : AppContextProperties) (overrides : AppContextProperties) : AppContextProperties =
        {
            Values =
                (baseline.Values, overrides.Values)
                ||> Map.fold (fun acc k v -> Map.add k v acc)
        }

    /// The properties PawPrint supplies on every run, before the host's own are laid over
    /// the top. These describe *this runtime*, not any guest or any host policy.
    ///
    /// There is exactly one, and it is
    /// `System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false`.
    /// PawPrint has no JIT, and its `System.Reflection.Emit` support is partial: it mints and
    /// runs a `DynamicMethod` a guest builds itself, and some of the invoke stubs CoreLib emits
    /// for `MethodBase.Invoke`, but not the stubs for a constructor or a by-ref parameter, not
    /// `Expression.Compile`'s code, and only part of `AssemblyBuilder`/`TypeBuilder`.
    /// docs/divergences.md lists, as measured, what a guest with the switch on stops on.
    /// That switch is precisely what the BCL consults before reaching for any of them: with it
    /// off, `Expression.Compile` takes its interpreter, `MethodInvokerCommon` keeps using the
    /// interpreted `RuntimeMethodHandle.InvokeMethod` path instead of building an invoke stub,
    /// and every Reflection.Emit entry point raises `PlatformNotSupportedException` from
    /// `AssemblyBuilder.EnsureDynamicCodeSupported`. This is the profile NativeAOT reports,
    /// so those fallbacks are well travelled rather than exotic, and it converts refusals deep
    /// inside the emit machinery into behaviour a guest can catch and a real host also produces
    /// when configured the same way.
    ///
    /// It is a *divergence from a stock host*, which defaults the switch to true, and it is
    /// recorded as one in docs/divergences.md. It is not a divergence from the real runtime
    /// *in this configuration*: a guest published with the switch false behaves the same way
    /// on CoreCLR.
    let runtimeBaseline : AppContextProperties =
        {
            Values =
                Map.ofList
                    [
                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "false"
                    ]
        }

    /// Lay the host's properties over <see cref="runtimeBaseline"/>.
    ///
    /// The host wins. A guest whose `runtimeconfig.json`
    /// declares the switch true observes true, because `AppContextSeed` is otherwise a
    /// faithful reproduction of what `hostpolicy` puts in `AppContext`, and would stop being
    /// one if PawPrint overwrote a value the guest's own configuration contains. Forcing the
    /// value would not even buy immutability — `AppContext.SetSwitch` remains available to
    /// the guest at any moment — while it would remove the only way to ask PawPrint to
    /// exercise the dynamic-code paths it does implement, which is how the `DynamicMethod`
    /// cases in `sourcesImpure` are registered.
    let withRuntimeBaseline (hostProperties : AppContextProperties) : AppContextProperties =
        overlay runtimeBaseline hostProperties

    /// The property in which CoreCLR's binder takes its application paths.
    [<Literal>]
    let internal AppPathsName = "APP_PATHS"

    /// Why PawPrint refuses to seed a guest with `properties` because they set `APP_PATHS`,
    /// or `None` if they do not set it.
    ///
    /// `properties` must not contain `APP_PATHS`, whatever its value. CoreCLR reads the
    /// property of exactly that name into its binder, which then probes the directories it
    /// lists for any assembly that the trusted platform assemblies do not provide. PawPrint's
    /// binder does not model application paths, so with that property a guest could bind an
    /// assembly on CoreCLR which it cannot bind under PawPrint. Any other spelling, such as
    /// `app_paths`, is an ordinary property, as it is to CoreCLR.
    ///
    /// A value that lists no directory, such as the empty string, is refused too. It binds
    /// nothing extra, but from .NET 11 `AppContext.GetData` reads `APP_PATHS` back from the
    /// binder, and so returns null for it, which PawPrint does not model either.
    ///
    /// The start of every run refuses properties for which this is `Some`, wherever they came
    /// from. `RuntimeConfig.parse` never gives any: it refuses a config setting `APP_PATHS`.
    ///
    /// This checks `APP_PATHS` and nothing else. `None` does not mean every other property
    /// is one PawPrint can seed faithfully.
    let internal appPathsRefusal (properties : AppContextProperties) : string option =
        // `Map` compares strings ordinally, as CoreCLR's `u16_strcmp` does.
        if properties.Values.ContainsKey AppPathsName then
            Some
                $"the AppContext property %s{AppPathsName} is set. CoreCLR's binder probes the directories it lists for any assembly the trusted platform assemblies do not provide, and PawPrint's binder does not model application paths, so the guest could bind an assembly on CoreCLR which it cannot bind under PawPrint. Remove the property."
        else
            None

    /// The property in which a real host names the application's directory, which
    /// `AppContext.BaseDirectory` reports.
    [<Literal>]
    let internal AppContextBaseDirectoryName = "APP_CONTEXT_BASE_DIRECTORY"

    /// The `APP_CONTEXT_BASE_DIRECTORY` a real host populates for an app it launches from
    /// `assemblyPath`: the directory that contains it, ending in `/`. `/opt/app/Guest.dll`
    /// gives `/opt/app/`, and `/Guest.dll` gives `/`.
    ///
    /// `Error`, saying why, unless `assemblyPath` names a file by an absolute path with no `.`
    /// or `..` segment, no repeated separator and no trailing separator. hostfxr passes the
    /// app's path through `realpath(3)` before hostpolicy takes its directory, so a real host
    /// only ever reports the directory of a path of that shape; for any other, the answer
    /// would depend on a filesystem walk that PawPrint does not make.
    ///
    /// `Error` too if `assemblyPath` contains a colon. No real host launches an app from such a
    /// path: CoreCLR reads a colon as a separator in the trusted platform assemblies list, which
    /// names the app, and refuses to start on the fragments that leaves.
    let baseDirectoryOf (assemblyPath : string) : Result<string, string> =
        match WoofWare.PosixKernel.AbsoluteUnixPath.parse assemblyPath with
        | Error e ->
            Error
                $"%A{assemblyPath} is not the absolute, canonical path a real host resolves an app to: %s{WoofWare.PosixKernel.AbsoluteUnixPath.describe e}"
        | Ok _ when assemblyPath = "/" -> Error "\"/\" names the root directory, not an assembly"
        | Ok _ when assemblyPath.Contains ':' ->
            Error
                $"%A{assemblyPath} contains a colon, which CoreCLR reads as a separator in the trusted platform assemblies list that names the app, so no real host launches an app from it"
        | Ok _ ->
            // hostpolicy's `get_directory` keeps what precedes the last run of separators, and
            // `get_app_dir` appends one. A parsed path other than the root has a single
            // separator there and none at its end.
            Ok (assemblyPath.Substring (0, assemblyPath.LastIndexOf '/') + "/")

/// Everything a real host reads an app's `configProperties` from.
type RuntimeConfigSources =
    {
        /// The whole contents of the `runtimeconfig.json` beside the app, or `None` if there is
        /// no such file. The path is `RuntimeConfig.pathForAssembly`.
        Main : byte[] option
        /// The whole contents of the `runtimeconfig.dev.json` beside the app, or `None` if there
        /// is no such file or it cannot be read, which a real host treats alike. The path is
        /// `RuntimeConfig.devPathForAssembly`.
        Dev : byte[] option
        /// The value of the environment variable `DOTNET_ROLL_FORWARD` in the environment the app
        /// is launched in, or `None` if it is unset. A real host refuses to launch an app whose
        /// configuration names a framework if this names no roll-forward policy.
        RollForwardVariable : string option
    }

/// Why an app's runtimeconfig files did not yield properties.
type RuntimeConfigError =
    /// A real host refuses to launch an app with these files.
    | HostWouldReject of message : string
    /// PawPrint cannot say what properties a real host would launch the app with. The answer may
    /// depend on which version of the host reads the files, or on its environment; or the host may
    /// write a value in a format PawPrint does not reproduce.
    | NotReproducible of message : string

    member this.Message : string =
        match this with
        | RuntimeConfigError.HostWouldReject message
        | RuntimeConfigError.NotReproducible message -> message

    override this.ToString () : string = this.Message

[<RequireQualifiedAccess>]
module RuntimeConfig =

    /// The path the SDK emits an assembly's runtime configuration to: the assembly's own
    /// path with its extension replaced by `.runtimeconfig.json`. Pure, so that the caller
    /// that actually touches the filesystem stays a one-liner and this convention stays
    /// testable.
    let pathForAssembly (assemblyPath : string) : string =
        Path.ChangeExtension (assemblyPath, ".runtimeconfig.json")

    /// The companion `runtimeconfig.dev.json`, which `dotnet build` emits beside the main
    /// config (mostly for `additionalProbingPaths`, but it may carry `configProperties` too).
    let devPathForAssembly (assemblyPath : string) : string =
        Path.ChangeExtension (assemblyPath, ".runtimeconfig.dev.json")

    /// The AppContext properties a real host takes from an app's runtimeconfig files, if .NET 7
    /// to 11 all take the same ones. The host's own properties, such as
    /// `TRUSTED_PLATFORM_ASSEMBLIES`, are not among them.
    ///
    /// Where both files are absent there are no properties. A real host gets no such app as far
    /// as managed code: see the "host-populated `AppContext` properties" entry in
    /// docs/divergences.md.
    ///
    /// The answer depends on `sources` alone. The files are read as the host on a Unix reads
    /// them, whatever machine this runs on, because every machine PawPrint emulates is a Unix.
    let parse (sources : RuntimeConfigSources) : Result<AppContextProperties, RuntimeConfigError> =
        let dev : DevRuntimeConfig =
            match sources.Dev with
            | None -> DevRuntimeConfig.Absent
            | Some contents -> DevRuntimeConfig.Of contents

        let result : ConfigPropertiesResult =
            ConfigProperties.Parse (
                Option.toObj sources.Main,
                dev,
                Option.toObj sources.RollForwardVariable,
                HostPlatform.Unix
            )

        result.Visit<Result<AppContextProperties, RuntimeConfigError>> (
            (fun properties ->
                properties
                |> Seq.map (fun (KeyValue (name, value)) -> name, value)
                |> Map.ofSeq
                |> AppContextProperties.ofMap
                |> Ok
            ),
            (fun reason -> RuntimeConfigError.HostWouldReject reason |> Error),
            (fun reason -> RuntimeConfigError.NotReproducible reason |> Error)
        )
