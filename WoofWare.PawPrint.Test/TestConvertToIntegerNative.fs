namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection.PortableExecutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `double.ConvertToIntegerNative<int>`, whose result for NaN or an out-of-range value is the
/// architecture's (`JitTarget.ofCoreLib`).
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConvertToIntegerNative =

    let private coffMachine (path : string) : Machine =
        use stream = File.OpenRead path
        use reader = new PEReader (stream)
        reader.PEHeaders.CoffHeader.Machine

    /// Returns 1 for x64's answers, 2 for Arm64's, and something else for anything else.
    let private guest : string =
        """
public class Program
{
    public static int Main(string[] args)
    {
        if (double.ConvertToIntegerNative<int>(3.75) != 3) return 10;
        if (double.ConvertToIntegerNative<int>(-3.75) != -3) return 11;
        if (double.ConvertToIntegerNative<int>(2147483647.5) != int.MaxValue) return 12;
        if (double.ConvertToIntegerNative<int>(-2147483648.5) != int.MinValue) return 13;

        int nan = double.ConvertToIntegerNative<int>(double.NaN);
        int high = double.ConvertToIntegerNative<int>(1e10);
        int low = double.ConvertToIntegerNative<int>(-1e10);
        int inf = double.ConvertToIntegerNative<int>(double.PositiveInfinity);

        if (nan == int.MinValue && high == int.MinValue && low == int.MinValue && inf == int.MinValue) return 1;
        if (nan == 0 && high == int.MaxValue && low == int.MinValue && inf == int.MaxValue) return 2;
        return 3;
    }
}
"""

    /// What `guest` returns when it gets `target`'s answers.
    let private exitCodeFor (target : JitTarget) : int =
        match target with
        | JitTarget.X64 -> 1
        | JitTarget.Arm64 -> 2

    /// Real dotnet, on the framework under test, gives the guest the answers of the architecture
    /// its CoreLib names. `PAWPRINT_TEST_RUNTIME` selects the runtime whose JIT this holds to the
    /// rule, which the host property in `TestFloatToInteger` cannot do because it runs on the test
    /// host's own. The oracle's process runs that framework's native runtime, so that CoreLib's
    /// machine, not the test host's architecture, names the JIT it gets.
    [<Test>]
    let ``real dotnet gives the guest its CoreLib's architecture's answers`` () : unit =
        let target =
            match NativeRuntimeMachine.ofCoreLibMachine (coffMachine (FrameworkUnderTest.coreLibPath ())) with
            | Some native -> JitTarget.ofNativeRuntime native
            | None ->
                failwith $"the framework under test's CoreLib %s{FrameworkUnderTest.coreLibPath ()} names no JIT target"

        match RealRuntime.executeWithRealRuntime [||] (Roslyn.compile [ guest ]) with
        | RealRuntimeResult.NormalExit exitCode -> exitCode |> shouldEqual (exitCodeFor target)
        | other -> failwith $"expected the guest to exit normally on real dotnet, got %A{other}"

    let private exitCodeOf (outcome : RunOutcome) : int =
        match outcome with
        | RunOutcome.NormalExit (state, _, _)
        | RunOutcome.ProcessExit (state, _, _) -> state.LatchedExitCode
        | other -> failwith $"expected the guest to terminate cleanly, got %O{other}"

    let private flavours : TestCaseData list =
        [
            TestCaseData(SimulatedUnixPlatform.linuxX64, exitCodeFor JitTarget.X64)
                .SetArgDisplayNames ("linuxX64", "x64")
            TestCaseData(SimulatedUnixPlatform.macOsArm64, exitCodeFor JitTarget.Arm64)
                .SetArgDisplayNames ("macOsArm64", "Arm64")
        ]

    /// A guest runs on its kernel flavour's pack, whose CoreLib names the JIT target whose
    /// answers it gets, on any host.
    [<TestCaseSource(nameof flavours)>]
    let ``a guest gets the answers of its CoreLib's architecture``
        (platform : SimulatedUnixPlatform)
        (expected : int)
        : unit
        =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        let name = "ConvertToIntegerNative.cs"
        let image = Roslyn.compile [ guest ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        BoundedRun.run
            loggerFactory
            name
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                    }
            }
        |> ExpectRun.ended
        |> exitCodeOf
        |> shouldEqual expected
