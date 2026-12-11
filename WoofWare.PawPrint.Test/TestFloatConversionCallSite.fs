namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `FloatConversionCallSite`: recognition over each supported runtime's own CoreLib, and when the
/// JIT's replacement of a call converts an operand of the other width as PawPrint can.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFloatConversionCallSite =

    /// The four conversions, as each CoreLib PawPrint supports declares them.
    let private expectedConversions : Set<string * FloatConversionCallSite> =
        Set.ofList
            [
                "Double",
                {
                    Parameter = FloatWidth.Double
                    Conversion = FloatToIntegerConversion.Saturating
                }
                "Double",
                {
                    Parameter = FloatWidth.Double
                    Conversion = FloatToIntegerConversion.Native
                }
                "Single",
                {
                    Parameter = FloatWidth.Single
                    Conversion = FloatToIntegerConversion.Saturating
                }
                "Single",
                {
                    Parameter = FloatWidth.Single
                    Conversion = FloatToIntegerConversion.Native
                }
            ]

    let everyRuntime : TestCaseData list = FrameworkUnderTest.everyRuntime

    [<TestCaseSource(nameof everyRuntime)>]
    let ``CoreLib's four float-to-integer conversions are recognised, and nothing else is``
        (runtime : EmulatedRuntime)
        : unit
        =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let corelib =
            Assembly.readFile loggerFactory (FrameworkUnderTest.requireCoreLibPathOf runtime)

        let recognised =
            [
                for KeyValue (handle, method) in corelib.Methods do
                    match FloatConversionCallSite.recognise corelib handle with
                    | None -> ()
                    | Some site ->
                        let declaring = corelib.TypeDefs.[method.RequiredDeclaringType.Definition.Get]

                        let expectedName =
                            match site.Conversion with
                            | FloatToIntegerConversion.Saturating -> "ConvertToInteger"
                            | FloatToIntegerConversion.Native -> "ConvertToIntegerNative"

                        method.Name |> shouldEqual expectedName
                        declaring.Namespace |> shouldEqual "System"
                        declaring.Name, site
            ]

        recognised |> List.length |> shouldEqual 4
        Set.ofList recognised |> shouldEqual expectedConversions

    /// `ConvertToInteger`'s replacement on .NET 10.
    let private saturating =
        FloatConversionReplacement.Saturating NarrowFloatConversion.LowBitsOfSaturatedInt32

    /// `ConvertToIntegerNative<int>`'s replacement on Arm64, the ordinary cast.
    let private arm64Int =
        FloatConversionReplacement.Native (
            NativeFloatConversion.Direct (OutOfRangeConversion.Saturates, WideInteger.Int32)
        )

    /// `ConvertToIntegerNative<int>`'s replacement on x64, the conversion instruction.
    let private x64Int =
        FloatConversionReplacement.Native (
            NativeFloatConversion.Direct (OutOfRangeConversion.IntegerIndefinite, WideInteger.Int32)
        )

    /// A float64 for a float32 parameter: the call rounds it to float32, which the replacement does
    /// not. A ReadyToRun caller keeps a `ConvertToIntegerNative` call until it is rejitted, so
    /// which answer it gets depends on the tier.
    [<Test>]
    let ``a float64 operand's expansion holds unless x64's instruction or a ReadyToRun caller's call converts it``
        ()
        : unit
        =
        let holds (caller : CallerCode) (replacement : FloatConversionReplacement) : bool =
            FloatConversionCallSite.expansionHolds caller FloatWidth.Single replacement FloatWidth.Double

        holds CallerCode.Jitted saturating |> shouldEqual true
        holds CallerCode.MayRunReadyToRunCode saturating |> shouldEqual true
        holds CallerCode.Jitted arm64Int |> shouldEqual true
        holds CallerCode.MayRunReadyToRunCode arm64Int |> shouldEqual false
        holds CallerCode.Jitted x64Int |> shouldEqual false
        holds CallerCode.MayRunReadyToRunCode x64Int |> shouldEqual false

    /// A float32 for a float64 parameter: the call widens it exactly, so a ReadyToRun caller's call
    /// agrees with the replacement, on every tier, wherever the replacement converts at the
    /// operand's own width.
    [<Test>]
    let ``a float32 operand's expansion holds for every caller unless x64's instruction converts it`` () : unit =
        let holds (caller : CallerCode) (replacement : FloatConversionReplacement) : bool =
            FloatConversionCallSite.expansionHolds caller FloatWidth.Double replacement FloatWidth.Single

        for caller in [ CallerCode.Jitted ; CallerCode.MayRunReadyToRunCode ] do
            holds caller saturating |> shouldEqual true
            holds caller arm64Int |> shouldEqual true
            holds caller x64Int |> shouldEqual false

    [<TestCaseSource(nameof everyRuntime)>]
    let ``a method of CoreLib is classed as a ReadyToRun caller`` (runtime : EmulatedRuntime) : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let corelib =
            Assembly.readFile loggerFactory (FrameworkUnderTest.requireCoreLibPathOf runtime)

        CallerCode.ofImage corelib.PEImageHeaders
        |> shouldEqual CallerCode.MayRunReadyToRunCode

    [<Test>]
    let ``a method of a compiler's image is classed as JIT-compiled`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let image =
            Roslyn.compile [ "public static class C { public static int Main() => 0; }" ]

        let dumped = Assembly.read loggerFactory None (new MemoryStream (image))
        CallerCode.ofImage dumped.PEImageHeaders |> shouldEqual CallerCode.Jitted
