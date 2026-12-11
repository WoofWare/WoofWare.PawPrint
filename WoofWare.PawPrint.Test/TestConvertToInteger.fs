namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `double.ConvertToInteger<T>` and `float.ConvertToInteger<T>`. A direct call at a primitive `T`
/// gets the JIT's replacement, the runtime's unchecked conversion to `T`; a call through a delegate
/// runs CoreLib's IL, which saturates. On .NET 10 the two differ for a `T` narrower than 32 bits.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConvertToInteger =

    /// A guest that converts each of `TestConvertToIntegerNative.guestInputs`, and its narrowing to
    /// float32, to every `PrimitiveInteger`, both by a direct call and through a delegate, and
    /// returns 0 if every direct call gives what `narrow` says and every delegate call saturates,
    /// or 1 after naming the first that does not.
    let guest (narrow : NarrowFloatConversion) : string =
        let inputs = TestConvertToIntegerNative.guestInputs

        let doubles =
            inputs
            |> List.map (fun x -> $"BitConverter.Int64BitsToDouble(%d{BitConverter.DoubleToInt64Bits x}L)")
            |> String.concat ", "

        let singles =
            inputs
            |> List.map (fun x -> $"BitConverter.Int32BitsToSingle(%d{BitConverter.SingleToInt32Bits (float32 x)})")
            |> String.concat ", "

        let checksOf (result : PrimitiveInteger) : string =
            let name = TestConvertToIntegerNative.csharpName result
            let literal = TestConvertToIntegerNative.literal result

            [
                $"        Func<double, %s{name}> viaDouble = double.ConvertToInteger<%s{name}>;"
                $"        Func<float, %s{name}> viaFloat = float.ConvertToInteger<%s{name}>;"
                for i, x in List.indexed inputs do
                    let narrowed = float (float32 x)

                    let direct = literal (TestFloatToInteger.referenceConvertToInteger narrow result x)

                    $"        if (double.ConvertToInteger<%s{name}>(D[%d{i}]) != %s{direct}) return Fail(\"direct double %s{name} D[%d{i}]\");"

                    let direct =
                        literal (TestFloatToInteger.referenceConvertToInteger narrow result narrowed)

                    $"        if (float.ConvertToInteger<%s{name}>(F[%d{i}]) != %s{direct}) return Fail(\"direct float %s{name} F[%d{i}]\");"

                    let viaIl =
                        literal (TestFloatToInteger.referenceConvertToInteger NarrowFloatConversion.Saturates result x)

                    $"        if (viaDouble(D[%d{i}]) != %s{viaIl}) return Fail(\"delegate double %s{name} D[%d{i}]\");"

                    let viaIl =
                        literal (
                            TestFloatToInteger.referenceConvertToInteger NarrowFloatConversion.Saturates result narrowed
                        )

                    $"        if (viaFloat(F[%d{i}]) != %s{viaIl}) return Fail(\"delegate float %s{name} F[%d{i}]\");"
            ]
            |> String.concat "\n"

        let methods =
            PrimitiveInteger.all
            |> List.map (fun result ->
                $"    static int Check%A{result}()\n    {{\n%s{checksOf result}\n        return 0;\n    }}"
            )
            |> String.concat "\n\n"

        let calls =
            PrimitiveInteger.all
            |> List.map (fun result -> $"        if (Check%A{result}() != 0) return 1;")
            |> String.concat "\n"

        $"""using System;

public class Program
{{
    static readonly double[] D = new double[] {{ %s{doubles} }};
    static readonly float[] F = new float[] {{ %s{singles} }};

    static int Fail(string check)
    {{
        Console.WriteLine("ConvertToInteger check failed: " + check);
        return 1;
    }}

%s{methods}

    public static int Main(string[] args)
    {{
%s{calls}
        return 0;
    }}
}}
"""

    /// Real dotnet, on the framework under test, converts as `NarrowFloatConversion.ofRuntime` says
    /// for its runtime. `PAWPRINT_TEST_RUNTIME` selects the runtime whose JIT this holds to the
    /// rule, which the host properties in `TestFloatToInteger` cannot do because they run on the
    /// test host's own.
    [<Test>]
    let ``real dotnet converts a direct call as its runtime's unchecked conversion`` () : unit =
        let narrow = NarrowFloatConversion.ofRuntime (FrameworkUnderTest.runtime ())

        match RealRuntime.executeWithRealRuntime [||] (Roslyn.compile [ guest narrow ]) with
        | RealRuntimeResult.NormalExit exitCode -> exitCode |> shouldEqual 0
        | other -> failwith $"expected the guest to exit normally on real dotnet, got %A{other}"

/// `TestConvertToInteger`'s guest under PawPrint, on each kernel flavour's pack.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
[<Category("Guest")>]
[<Explicit "Runs a guest end-to-end under the interpreter">]
module TestConvertToIntegerGuests =

    let flavours : TestCaseData list = TestConvertToIntegerNative.flavours

    [<TestCaseSource(nameof flavours)>]
    let ``a guest's direct calls convert as its runtime's unchecked conversion``
        (platform : SimulatedUnixPlatform)
        (_target : JitTarget)
        : unit
        =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        let narrow = NarrowFloatConversion.ofRuntime (FrameworkUnderTest.runtime ())

        let name = "ConvertToInteger.cs"
        let image = Roslyn.compile [ TestConvertToInteger.guest narrow ]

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
        |> TestConvertToIntegerNative.expectAllChecksPassed
