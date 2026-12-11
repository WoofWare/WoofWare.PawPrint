namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `FloatConversionCallSite.recognise`, over each supported runtime's own CoreLib.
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
