namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The ways `RealRuntime` starts a guest that take environment entries.
[<RequireQualifiedAccess>]
type OracleEntryPoint =
    | Seeded
    | InPlace
    | Concurrent

/// The environment a guest of the real-runtime oracle starts with: what PawPrint's kernel holds for
/// the same entries, the variables by which the oracle has the host trace the guest, and nothing of
/// the test host's, whichever way the oracle starts it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRealRuntimeEnvironment =

    /// Exits 0 if its environment is exactly the `NAME=VALUE` entries its arguments give, and
    /// otherwise prints the names of the variables that differ and exits 1: a value that is not
    /// expected could be a secret of the test host's. On macOS, CoreFoundation sets
    /// `__CF_USER_TEXT_ENCODING` within a process that loads it, as the runtime does, so the guest
    /// does not count that variable there; nor the ones by which the oracle has the host trace it,
    /// whose absence would fail the run anyway.
    let private hasEnvironmentImage : Lazy<byte[]> =
        lazy
            Roslyn.compileAssembly
                "HasEnvironment"
                OutputKind.ConsoleApplication
                []
                [
                    """
using System;
using System.Collections;
using System.Collections.Generic;

public static class Program
{
    static readonly string[] HostTrace = { "DOTNET_HOST_TRACE", "DOTNET_HOST_TRACE_VERBOSITY", "DOTNET_HOST_TRACEFILE" };

    public static int Main(string[] args)
    {
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (OperatingSystem.IsMacOS() && (string)entry.Key == "__CF_USER_TEXT_ENCODING") continue;
            if (Array.IndexOf(HostTrace, (string)entry.Key) >= 0) continue;
            actual.Add(entry.Key + "=" + entry.Value);
        }

        var expected = new HashSet<string>(args, StringComparer.Ordinal);
        foreach (var entry in actual) if (!expected.Contains(entry)) Console.WriteLine("unexpected value of " + entry.Split('=')[0]);
        foreach (var entry in expected) if (!actual.Contains(entry)) Console.WriteLine("missing: " + entry.Split('=')[0]);
        return actual.SetEquals(expected) ? 0 : 1;
    }
}
"""
                ]

    /// Run `image` on the real runtime through `entryPoint`, with the environment `entries`.
    let private run
        (entryPoint : OracleEntryPoint)
        (assemblyName : string)
        (image : byte[])
        (entries : string list)
        (args : string list)
        : RealRuntimeResult
        =
        match entryPoint with
        | OracleEntryPoint.Seeded ->
            RealRuntime.executeWithSeed
                FileSystemSeed.empty
                entries
                StandardStreamsConfig.piped
                (Array.ofList args)
                image
        | OracleEntryPoint.Concurrent ->
            RealRuntime.executeConcurrently
                OracleFrameworks.NetCoreApp
                AppContextProperties.empty
                entries
                [
                    {
                        Image = image
                        Args = args
                    }
                ]
            |> List.exactlyOne
            |> _.Result
        | OracleEntryPoint.InPlace ->
            let directory =
                Path.Combine (
                    FrameworkUnderTest.resolveLinks (Path.GetTempPath ()),
                    "pawprint-environment-test-" + Path.GetRandomFileName ()
                )

            Directory.CreateDirectory directory |> ignore<DirectoryInfo>

            try
                let dllPath = Path.Combine (directory, assemblyName + ".dll")
                File.WriteAllBytes (dllPath, image)

                (RealRuntime.captureAssemblyInPlace AppContextProperties.empty entries (Array.ofList args) dllPath)
                    .Result
            finally
                Directory.Delete (directory, true)

    /// The environment PawPrint's kernel holds for a process launched with `entries`.
    let private kernelEnvironment (entries : string list) : string list =
        let supplied = entries |> List.map (fun entry -> entry.Split('=').[0])

        (EmulatedKernel.defaultEnvironment
         |> List.filter (fun entry -> not (List.contains (entry.Split('=').[0]) supplied)))
        @ entries

    /// The test host always has variables of its own, such as `PATH`, so this fails if any of them
    /// reaches the guest.
    [<Test>]
    let ``the guest's environment is the one PawPrint's kernel would hold``
        ([<Values>] displacesDefault : bool)
        ([<ValueSource("entryPoints")>] entryPoint : OracleEntryPoint)
        : unit
        =
        Environment.GetEnvironmentVariables().Count |> shouldBeGreaterThan 0

        let entries =
            [
                yield EnvironmentPal.nameValueEntry "WOOFWARE_TEST_GIVEN" "a value = with \u00e9"
                yield EnvironmentPal.nameValueEntry "WOOFWARE_TEST_EMPTY" ""

                if displacesDefault then
                    yield EnvironmentPal.nameValueEntry "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" "true"
            ]

        run entryPoint "HasEnvironment" hasEnvironmentImage.Value entries (kernelEnvironment entries)
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    let entryPoints : OracleEntryPoint list =
        [
            OracleEntryPoint.Seeded
            OracleEntryPoint.InPlace
            OracleEntryPoint.Concurrent
        ]

    /// The shell that leaves the signals ignored exports variables of its own, which must not
    /// reach the guest.
    [<Test>]
    let ``a guest started with ignored signals has the kernel's default environment`` () : unit =
        // SIGHUP, which is 1 on Linux and Darwin alike.
        RealRuntime.executeWithInheritedIgnores
            [ 1 ]
            (Array.ofList EmulatedKernel.defaultEnvironment)
            hasEnvironmentImage.Value
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    [<TestCaseSource("entryPoints")>]
    let ``every entry point refuses a variable that changes how the host starts the guest``
        (entryPoint : OracleEntryPoint)
        : unit
        =
        let refused =
            try
                run entryPoint "HasEnvironment" hasEnvironmentImage.Value [ "DOTNET_ROLL_FORWARD=LatestMajor" ] []
                |> Ok
            with e ->
                Error e.Message

        match refused with
        | Error message -> message |> shouldContainText "DOTNET_ROLL_FORWARD"
        | Ok result -> failwith $"expected a refusal, but the guest ran: %O{result}"
