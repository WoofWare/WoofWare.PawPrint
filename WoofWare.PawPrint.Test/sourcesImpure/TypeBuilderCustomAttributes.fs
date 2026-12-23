namespace WoofWare.PawPrint.Test.ImpureGuests

open System.IO
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributes.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributes =

    /// `TypeBuilderCustomAttributes.cs` has defined custom attributes in modules `Order` and `Parents`. This checks the
    /// rows no reflection API shows. `Order`: every row in RID order (its owner's token, its constructor and its blob),
    /// interleaved over `A` (TypeDef 2), `B` (TypeDef 3) and the assembly, as CoreCLR hands out the tokens; and the index
    /// of the image, which gives each owner its rows in RID order. `Parents`: each row's owner and constructor tokens as
    /// SRM reads them from the image, so that a swapped tag is seen without reflection.
    let private assertCustomAttributeRows (state : IlMachineState) : unit =
        let order = ImpureCase.dynamicScopeNamed state "Order"

        // `MultiInhAttribute(int)`'s blob: the prolog, the argument, and no named arguments.
        let multi (n : int) : byte list =
            [
                1uy
                0uy
                byte n
                byte (n >>> 8)
                byte (n >>> 16)
                byte (n >>> 24)
                0uy
                0uy
            ]

        let expected =
            [
                for i in 0..29 do
                    yield (if i % 3 = 0 then 0x02000002 else 0x02000003), multi i

                    if i = 12 then
                        yield 0x20000001, multi 112
                yield 0x02000003, multi 998
                yield 0x20000001, multi 999
            ]

        let constructor = MethodDefOrRef.MemberRef (EmitScope.tryMemberRefRid 1 order).Value

        EmitScope.customAttributes order
        |> Seq.map (fun row -> row.Parent.Token, row.Constructor, List.ofSeq (EmitScope.blobAt row.Value order))
        |> List.ofSeq
        |> shouldEqual (expected |> List.map (fun (owner, blob) -> owner, constructor, blob))

        use dumped =
            Assembly.read
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
                (Some "Order.dll")
                (new MemoryStream (EmitScopeImage.write order))

        for owner in [ 0x02000002 ; 0x02000003 ; 0x20000001 ] do
            List.ofSeq dumped.CustomAttributesByParentToken.[owner]
            |> shouldEqual
                [
                    for i, (o, _) in List.indexed expected do
                        if o = owner then
                            yield 0x0C000000 ||| (i + 1)
                ]

        let pe, reader =
            EmitScopeGen.readImage (EmitScopeImage.write (ImpureCase.dynamicScopeNamed state "Parents"))

        use _ = pe

        [
            for i in
                1 .. System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
                    reader,
                    System.Reflection.Metadata.Ecma335.TableIndex.CustomAttribute
                ) do
                let row =
                    reader.GetCustomAttribute (
                        System.Reflection.Metadata.Ecma335.MetadataTokens.CustomAttributeHandle i
                    )

                yield EmitScopeGen.token row.Parent, EmitScopeGen.token row.Constructor
        ]
        |> shouldEqual
            [
                // `M2`'s generic parameter, written when `DefineConstructor` tokenises `M2`.
                0x2A000001, 0x0A000001
                0x20000001, 0x0A000001
                0x02000002, 0x0A000001
                0x00000001, 0x0A000001
                0x06000001, 0x0A000001
                0x04000001, 0x0A000001
                0x02000002, 0x0A000001
                0x06000003, 0x0A000001
                0x17000001, 0x0A000001
                0x14000001, 0x0A000001
                0x08000001, 0x0A000001
                0x20000001, 0x0A000001
                0x02000002, 0x0A000001
                // `DebuggableAttribute` on the module.
                0x00000001, 0x0A000002
                // `G`'s generic parameter, written when `G` is created.
                0x2A000002, 0x0A000001
            ]

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_DefineCustomAttribute`, through every builder's `SetCustomAttribute`, read back through
            // reflection; `assertCustomAttributeRows` reads the rows of two of its modules. Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11
            // to exit 0, and a control expecting `B`'s seventeenth and eighteenth attributes swapped exits 83 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertCustomAttributeRows
                }
        ]
