namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeMetadataImport =
    let private metadataImportSource =
        """
public class MetadataFields
{
    public int InstanceField;
    public static string StaticField;
    public const int LiteralField = 7;
}

public class EmptyMetadataFields
{
}

public class ManyMetadataFields
{
    public int Field00;
    public int Field01;
    public int Field02;
    public int Field03;
    public int Field04;
    public int Field05;
    public int Field06;
    public int Field07;
    public int Field08;
    public int Field09;
    public int Field10;
    public int Field11;
    public int Field12;
    public int Field13;
    public int Field14;
    public int Field15;
    public int Field16;
}

public class GenericMetadataFields<T>
{
    public T GenericField;
    public int Count;
}

[System.Obsolete]
public class HasParameterlessAttribute
{
}

[System.Obsolete("deprecated")]
public class HasArgumentAttribute
{
}

public class OuterMetadataField
{
    public class InnerMetadataField
    {
    }
}

public class OuterWithSeveralNested
{
    public class NestedPublicFirst
    {
    }

    // Private on purpose: the QCall enumerates the NestedClass table and does no visibility
    // filtering — `RuntimeType.PopulateNestedClasses` applies binding flags afterwards. A
    // handler that filtered here would silently drop this one.
    private class NestedPrivateSecond
    {
    }

    public class NestedThirdWithOwnNested
    {
        // Nesting is not transitive: this belongs to NestedThirdWithOwnNested's list, never to
        // OuterWithSeveralNested's.
        public class DeeplyNested
        {
        }
    }
}

// One field per interesting FIELD-signature shape (ECMA-335 II.23.2.4). `VolatileField` is here
// because `volatile` prefixes the field's type with `modreq(IsVolatile)`, whose coded token is
// image-dependent: it is the shape that a hand-written expectation cannot cover but the host CLR
// can.
public class FieldSignatureShapes
{
    public int Int32Field;
    public string StringField;
    public int[] Int32ArrayField;
    public volatile int VolatileField;
}

// One literal per Constant-table type code the C# compiler can emit, plus the two encodings that
// are easy to confuse: `NullString` is ELEMENT_TYPE_CLASS (four zero bytes), and `EmptyString` has
// a zero-length blob that the runtime reports as a null pointer. `NotAConstant` has no Constant row
// at all, which is a third thing again (ELEMENT_TYPE_VOID).
public class ConstantShapes
{
    public const bool BoolConst = true;
    public const char CharConst = 'q';
    public const sbyte SByteConst = -1;
    public const byte ByteConst = 200;
    public const short Int16Const = -300;
    public const ushort UInt16Const = 40000;
    public const int Int32Const = 42;
    public const uint UInt32Const = 3000000000;
    public const long Int64Const = -1234567890123L;
    public const ulong UInt64Const = 18446744073709551615UL;
    public const float SingleConst = 0.25f;
    public const double DoubleConst = 0.5;
    public const string StringConst = "hello";
    public const string EmptyStringConst = "";
    public const string NullStringConst = null;
    public static int NotAConstant = 7;
}

// `GetName` hands back the `#Strings` entry verbatim, so the interesting axis is the encoding, not
// the field's kind: `Größe` is five characters but seven UTF-8 bytes, which is what distinguishes a
// real UTF-8 encode from an ASCII or UTF-16 one. Both a literal and a non-literal field are here
// because the handler cannot tell them apart (a FieldDef is a FieldDef), even though only the
// literal ones are reachable from a guest — a plain field's name comes from `RtFieldInfo`, which
// uses the `RuntimeFieldHandle.GetName` QCall instead.
public class FieldNames
{
    public int PlainNamedField;
    public const int LiteralNamedField = 3;
    public const int Größe = 5;
}

public class ReferencesOtherAssemblyMembers
{
    // `string.Empty` is a static field on a corelib type, so the reference is a MemberRef row
    // carrying a FIELD signature blob rather than a METHOD one.
    public static string FieldMemberRef() => string.Empty;

    // A call to a corelib instance method is a MemberRef row with a METHOD signature blob.
    public static string MethodMemberRef(int x) => x.ToString();
}

public class PropertyBase
{
    public int Inherited { get; set; }
}

// Every shape the QCall must *not* filter out. `MetadataImport_Enum` walks the PropertyMap run
// verbatim: `RuntimeType.PopulateProperties` is what applies binding flags and drops inherited or
// private members afterwards, so a handler that filtered here would silently lose all but `Alpha`.
// `Größe` is five characters and seven UTF-8 bytes, which is what separates a real UTF-8 name from
// an ASCII or UTF-16 one; the indexer is the shape whose metadata name (`Item`) is not its C#
// spelling. Deriving from `PropertyBase` makes "declared-only" observable: enumeration is per-type,
// and the managed side walks the base chain itself.
public class PropertyShapes : PropertyBase
{
    public int Alpha { get; set; }
    public string Beta { get { return "b"; } }
    private int Hidden { get; set; }
    public static int Stat { get; set; }
    public int this[int i] { get { return i; } }
    public int Größe { get; set; }

    // The two below go last, so that they take the highest tokens and the declaration-order
    // expectations above only grow at the tail.

    // Every property C# normally emits has `Property.Flags = 0`, so without this one a flags
    // assertion over this type would be vacuous and a handler that always answered 0 would pass.
    // `[SpecialName]` on a property does set the row's `SpecialName` bit (0x0200) — checked against
    // both the raw Property row and the host CLR's `PropertyInfo.Attributes`.
    [System.Runtime.CompilerServices.SpecialName]
    public int Special { get; set; }

    // The only property here whose MethodSemantics run does not lead with a Getter row. Every other
    // property C# emits has either a getter alone or a getter followed by a setter, so without this
    // one an associates handler that assumed row 0 of a run is the getter — or that a one-row run
    // is a getter — would pass. The accessor body is explicit rather than `set;` so that this adds
    // no backing field, leaving the FieldDef expectations for this type alone.
    public int WriteOnly { set { } }
}

// A PROPERTY signature whose Type is ELEMENT_TYPE_VAR (`28 00 13 00`), which is the shape a handler
// that reconstructed the blob from PawPrint's parsed type model — rather than handing back the
// metadata bytes — would get wrong. Its own type rather than a property on `GenericMetadataFields`,
// because a property brings a `k__BackingField` with it and would churn that type's FieldDef
// enumeration expectations for no benefit.
public class GenericPropertyHolder<T>
{
    public T GenericProperty { get; set; }
}

public class TypesWithMembers
{
    public int InstanceMethod(int x, string y) => x + y.Length;

    public T GenericMethod<T>(T value) => value;

    public event System.EventHandler MyEvent;

    public int MyProperty { get; set; }
}

// The `Enum` QCall over `mdtParamDef` walks the method's Param run verbatim, and that run is not the
// method's parameter list: `Sequence` 0 is the return value, and a parameter with neither a name nor
// attributes gets no row at all. `ReturnRow` is what puts a sequence-0 row in a run — C# emits one
// only when the return value carries an attribute — so without it every method here would have
// exactly one row per parameter and a handler that confused the two would pass everything.
public class ParameterShapes
{
    public int Several(int alpha, string beta, double gamma) => alpha;

    public void None() { }

    public void Modifiers(out int outArg, ref string refArg, in double inArg) { outArg = 0; refArg = null; }

    public void Defaulted(int mandatory, int optional = 7) { }

    // Every default here differs from every other, and from `Defaulted`'s 7: an implementation that
    // resolved some *other* parameter's Constant row would then report a value that is wrong rather
    // than one that coincidentally matches. `noConstant` is the control with no Constant row at all,
    // and the trailing paw print is astral, so `astral` is two UTF-16 code units in one code point —
    // the only shape that separates a code-unit length from a code-point one.
    public void DefaultShapes(
        int noConstant,
        int i = 11,
        string s = "alpha",
        double d = 0.125,
        bool b = true,
        char c = 'z',
        long l = -5000000000L,
        byte by = 253,
        string nul = null,
        string empty = "",
        string astral = "mäß\U0001F43E")
    {
    }

    public void Variadic(params int[] rest) { }

    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public bool ReturnRow(int only) => true;

    // `maß` is three characters and four UTF-8 bytes, which is what separates a real UTF-8 encode
    // from an ASCII or UTF-16 one.
    public int NonAsciiParam(int maß) => maß;

    // Seventeen parameters: one more than the QCall's inline buffer holds, so this is the method
    // whose enumeration must take the large-result escape hatch.
    public void ManyParameters(
        int p00, int p01, int p02, int p03, int p04, int p05, int p06, int p07, int p08,
        int p09, int p10, int p11, int p12, int p13, int p14, int p15, int p16)
    {
    }
}

// One field per FieldMarshal shape (ECMA-335 II.22.17), whose NativeType blob is a MarshalSpec
// (II.23.4). `Plain` is the control with no FieldMarshal row at all, which is a different answer
// from an empty blob and from an error. `BigByValArray` is the only shape whose `SizeConst` needs
// two bytes of ECMA-335 II.23.2 compressed integer, so without it the blob's compressed-integer
// encoding would only ever be exercised on its one-byte branch. `Custom` is the shape carrying
// length-prefixed UTF-8 strings, which is what separates handing back the row's bytes from
// reconstructing them.
//
// No `SafeArray` shape: CoreCLR's `MetadataImport_GetMarshalAs` reports `SafeArraySubType` only
// under FEATURE_COMINTEROP (managedmdimport.cpp:57-71), so the host CLR's decoded view of one
// differs between a Windows host and a Unix host — and this fixture uses the host as an oracle.
public class MarshalShapes
{
    public int Plain;

    [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    public bool Simple;

    [System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.ByValArray,
        SizeConst = 4,
        ArraySubType = System.Runtime.InteropServices.UnmanagedType.I4)]
    public int[] ByValArray;

    [System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.ByValArray,
        SizeConst = 200,
        ArraySubType = System.Runtime.InteropServices.UnmanagedType.I4)]
    public int[] BigByValArray;

    [System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.LPArray,
        ArraySubType = System.Runtime.InteropServices.UnmanagedType.U1,
        SizeParamIndex = 2)]
    public byte[] LpArray;

    [System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.CustomMarshaler,
        MarshalType = "Some.Marshaller",
        MarshalCookie = "ck")]
    public object Custom;

    [System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.ByValTStr,
        SizeConst = 8)]
    public string ByValTStr;

    // A ParamDef parent, which is the other half of the HasFieldMarshal coded index (II.24.2.6) and
    // the half a real guest reaches: `RuntimeParameterInfo`'s pseudo-attribute path is served,
    // `RuntimeFieldInfo`'s is not yet.
    public static void Params(int plain,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string marshalled)
    {
    }
}

// Every event shape C# compiles in one type, so that the Event enumeration is seen to filter nothing:
// a public, a private, a static, a protected and a custom-accessor event. The custom accessors add no
// raise method; no compiler writes one, or other methods, or event flags (`TestFabricatedEventAccessors`
// writes those).
public class EventShapes
{
    public event System.EventHandler Public;
    private event System.Action Private;
    public static event System.Action Static;
    protected event System.Action<string> Protected;
    System.Action custom;
    public event System.Action Custom { add { custom += value; } remove { custom -= value; } }
    void Touch() { Public?.Invoke(null, null); Private?.Invoke(); Static?.Invoke(); Protected?.Invoke(""); }
}

// The enumeration is per type: `RuntimeType.PopulateEvents` walks the base chain itself.
public class EventBase
{
    public event System.Action BaseEvent;
    void Touch() { BaseEvent?.Invoke(); }
}

public class EventDerived : EventBase
{
    public event System.Action DerivedEvent;
    void Touch() { DerivedEvent?.Invoke(); }
}

// One more event than the QCall's inline buffer holds.
public class SeventeenEvents
{
    public event System.Action E00, E01, E02, E03, E04, E05, E06, E07, E08, E09, E10, E11, E12, E13, E14, E15, E16;
    void Touch()
    {
        E00?.Invoke(); E01?.Invoke(); E02?.Invoke(); E03?.Invoke(); E04?.Invoke(); E05?.Invoke();
        E06?.Invoke(); E07?.Invoke(); E08?.Invoke(); E09?.Invoke(); E10?.Invoke(); E11?.Invoke();
        E12?.Invoke(); E13?.Invoke(); E14?.Invoke(); E15?.Invoke(); E16?.Invoke();
    }
}

public interface IEventInterface
{
    event System.EventHandler Changed;
}
"""

    type private MetadataImportFixture =
        {
            LoggerFactory : ILoggerFactory
            BaseClassTypes : BaseClassTypes<DumpedAssembly>
            Assembly : DumpedAssembly
            /// The raw bytes Roslyn produced, so a test can also hand the same image to the host
            /// CLR and use it as an outside oracle.
            Image : byte array
            TargetType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            EmptyType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ManyFieldsType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            GenericType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ParameterlessAttrType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ArgumentAttrType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            OuterType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            InnerType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            SeveralNestedType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            SignatureShapesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ConstantShapesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            FieldNamesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            PropertyShapesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            GenericPropertyType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            MembersType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ParameterShapesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            MarshalShapesType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            InstanceField : FieldInfo<GenericParamFromMetadata, TypeDefn>
            StaticField : FieldInfo<GenericParamFromMetadata, TypeDefn>
            LiteralField : FieldInfo<GenericParamFromMetadata, TypeDefn>
            ConstArrayType : TypeInfo<GenericParamFromMetadata, TypeDefn>
            ConstArrayHandle : ConcreteTypeHandle
            ByteHandle : ConcreteTypeHandle
            State : IlMachineState
        }

    [<RequireQualifiedAccess>]
    type private EnumResultStorage =
        | ShortResult
        | LongResult

    let private requiredTopLevelType
        (assembly : DumpedAssembly)
        (namespaceName : string)
        (typeName : string)
        : TypeInfo<GenericParamFromMetadata, TypeDefn>
        =
        assembly.TryGetTopLevelTypeDef namespaceName typeName
        |> Option.defaultWith (fun () -> failwith $"type %s{namespaceName}.%s{typeName} not found")

    let private concretizeCorelibType
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : IlMachineState
        =
        let typeDefn =
            LoadedTypeInfo.typeInfoToTypeDefn' baseClassTypes state.TypeSystem._LoadedAssemblies typeInfo

        let state, _ =
            IlMachineState.concretizeType
                loggerFactory
                baseClassTypes
                state
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                typeDefn

        state

    let private makeFixture () : MetadataImportFixture =
        let image =
            Roslyn.compileAssembly
                "MetadataImportTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ metadataImportSource ]

        let _, loggerFactory = LoggerFactory.makeTest ()

        let corelibPath = HostImage.coreLibPath

        let corelib =
            global.WoofWare.PawPrint.AssemblyApi.readFile loggerFactory corelibPath

        let baseClassTypes = BaseClassTypes.ofCorelib corelib

        use assemblyStream = new MemoryStream (image)

        let assembly =
            global.WoofWare.PawPrint.AssemblyApi.read loggerFactory None assemblyStream

        let targetType = requiredTopLevelType assembly "" "MetadataFields"
        let emptyType = requiredTopLevelType assembly "" "EmptyMetadataFields"
        let manyFieldsType = requiredTopLevelType assembly "" "ManyMetadataFields"
        let genericType = requiredTopLevelType assembly "" "GenericMetadataFields`1"

        let parameterlessAttrType =
            requiredTopLevelType assembly "" "HasParameterlessAttribute"

        let argumentAttrType = requiredTopLevelType assembly "" "HasArgumentAttribute"
        let outerType = requiredTopLevelType assembly "" "OuterMetadataField"

        let innerType =
            assembly.TryGetNestedTypeDef outerType.TypeDefHandle "" "InnerMetadataField"
            |> Option.defaultWith (fun () -> failwith "nested type InnerMetadataField not found")

        let severalNestedType = requiredTopLevelType assembly "" "OuterWithSeveralNested"

        let signatureShapesType = requiredTopLevelType assembly "" "FieldSignatureShapes"

        let constantShapesType = requiredTopLevelType assembly "" "ConstantShapes"

        let fieldNamesType = requiredTopLevelType assembly "" "FieldNames"

        let propertyShapesType = requiredTopLevelType assembly "" "PropertyShapes"

        let genericPropertyType = requiredTopLevelType assembly "" "GenericPropertyHolder`1"

        let membersType = requiredTopLevelType assembly "" "TypesWithMembers"

        let parameterShapesType = requiredTopLevelType assembly "" "ParameterShapes"

        let marshalShapesType = requiredTopLevelType assembly "" "MarshalShapes"

        let constArrayType = requiredTopLevelType corelib "System.Reflection" "ConstArray"

        let fieldByName (name : string) : FieldInfo<GenericParamFromMetadata, TypeDefn> =
            targetType.Fields |> List.find (fun field -> field.Name = name)

        let state : IlMachineState =
            let initialState =
                IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime assembly

            initialState.WithLoadedAssembly corelib

        let state =
            (state,
             [
                 baseClassTypes.Object
                 baseClassTypes.Int32
                 baseClassTypes.IntPtr
                 baseClassTypes.Byte
                 baseClassTypes.Int64
             ])
            ||> List.fold (concretizeCorelibType loggerFactory baseClassTypes)

        let state, constArrayHandle =
            IlMachineState.concretizeType
                loggerFactory
                baseClassTypes
                state
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (constArrayType.Identity, SignatureTypeKind.ValueType))

        let byteHandle =
            AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes baseClassTypes.Byte

        {
            LoggerFactory = loggerFactory
            BaseClassTypes = baseClassTypes
            Assembly = assembly
            Image = image
            TargetType = targetType
            EmptyType = emptyType
            ManyFieldsType = manyFieldsType
            GenericType = genericType
            ParameterlessAttrType = parameterlessAttrType
            ArgumentAttrType = argumentAttrType
            OuterType = outerType
            InnerType = innerType
            SeveralNestedType = severalNestedType
            SignatureShapesType = signatureShapesType
            ConstantShapesType = constantShapesType
            FieldNamesType = fieldNamesType
            PropertyShapesType = propertyShapesType
            GenericPropertyType = genericPropertyType
            MembersType = membersType
            ParameterShapesType = parameterShapesType
            MarshalShapesType = marshalShapesType
            InstanceField = fieldByName "InstanceField"
            StaticField = fieldByName "StaticField"
            LiteralField = fieldByName "LiteralField"
            ConstArrayType = constArrayType
            ConstArrayHandle = constArrayHandle
            ByteHandle = byteHandle
            State = state
        }

    let private metadataImportMethod
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        (methodName : string)
        (parameterCount : int)
        : IlMachineState *
          TypeInfo<GenericParamFromMetadata, TypeDefn> *
          MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let metadataImportType =
            requiredTopLevelType fixture.BaseClassTypes.Corelib "System.Reflection" "MetadataImport"

        let rawMethod =
            metadataImportType.Methods
            |> List.filter (fun method -> method.Name = methodName && (MethodInfo.arity method) = parameterCount)
            |> function
                | [ method ] -> method
                | [] ->
                    failwith $"MetadataImport method %s{methodName} with %d{parameterCount} parameters was not found"
                | methods ->
                    failwith
                        $"MetadataImport method %s{methodName} with %d{parameterCount} parameters was ambiguous: %d{methods.Length} matches"

        let state, methodResult =
            ExecutionConcretization.concretizeMethodWithTypeGenerics
                fixture.LoggerFactory
                fixture.BaseClassTypes
                ImmutableArray.Empty
                rawMethod
                None
                fixture.BaseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                state

        let method, _ = BindingResult.value methodResult

        state, metadataImportType, method

    /// Look up a `MetadataImport` QCall stub by its `[LibraryImport]` entry-point name
    /// rather than by its IL method name. The Roslyn LibraryImport source generator emits
    /// a marshalling stub whose synthesised IL name (e.g. `<Enum>g____PInvoke|N_M`) carries
    /// source-generator counters that drift across runtime builds; the entry-point name on
    /// the `NativeImport` attribute is the stable identifier.
    let private metadataImportQCallMethod
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        (entryPointName : string)
        : IlMachineState *
          TypeInfo<GenericParamFromMetadata, TypeDefn> *
          MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let metadataImportType =
            requiredTopLevelType fixture.BaseClassTypes.Corelib "System.Reflection" "MetadataImport"

        let rawMethod =
            metadataImportType.Methods
            |> List.filter (fun method ->
                match method.TryNativeImport with
                | Some import -> import.ModuleName = "QCall" && import.EntryPointName = entryPointName
                | None -> false
            )
            |> function
                | [ method ] -> method
                | [] -> failwith $"MetadataImport QCall stub with entry point %s{entryPointName} was not found"
                | methods ->
                    failwith
                        $"MetadataImport QCall stub with entry point %s{entryPointName} was ambiguous: %d{methods.Length} matches"

        let state, methodResult =
            ExecutionConcretization.concretizeMethodWithTypeGenerics
                fixture.LoggerFactory
                fixture.BaseClassTypes
                ImmutableArray.Empty
                rawMethod
                None
                fixture.BaseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                state

        let method, _ = BindingResult.value methodResult

        state, metadataImportType, method

    let private allocateInt32Buffer
        (fixture : MetadataImportFixture)
        (length : int)
        (value : int32)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        let int32Handle =
            AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes fixture.BaseClassTypes.Int32

        let arrayAddr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero int32Handle)
                (fun () -> CliType.Numeric (CliNumericType.Int32 value))
                length
                state

        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arrayAddr, 0)
                Projections = []
            },
        state

    let private allocateInt32Out
        (fixture : MetadataImportFixture)
        (value : int32)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        allocateInt32Buffer fixture 1 value state

    let private readInt32Out
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (ptr : ManagedPointerSource)
        : int32
        =
        match
            IlMachineState.readManagedByref baseClassTypes state (ManagedPointerSource.requireAddressed ptr)
            |> CliType.unwrapPrimitiveLikeDeep
        with
        | CliType.Numeric (CliNumericType.Int32 value) -> value
        | other -> failwith $"expected Int32 out value, got %O{other}"

    let private readInt32BufferElement (state : IlMachineState) (ptr : ManagedPointerSource) (index : int) : int32 =
        match ptr with
        | ManagedPointerSource.Byref {
                                         Root = ByrefRoot.ArrayElement (arrayAddr, baseIndex)
                                         Projections = []
                                     } ->
            match
                ManagedHeap.getArrayValue arrayAddr (baseIndex + index) state.ManagedHeap
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.Numeric (CliNumericType.Int32 value) -> value
            | other -> failwith $"expected Int32 buffer element, got %O{other}"
        | other -> failwith $"expected ArrayElement Int32 buffer, got %O{other}"

    let private typeDefToken (handle : TypeDefinitionHandle) : int32 =
        let handle : EntityHandle = TypeDefinitionHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private fieldDefToken (handle : FieldDefinitionHandle) : int32 =
        let handle : EntityHandle = FieldDefinitionHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private fieldDefTokens (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : int32 list =
        typeInfo.Fields |> List.map (fun field -> fieldDefToken field.Handle)

    let private allocateObjectOut
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        let objectHandle =
            AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes fixture.BaseClassTypes.Object

        let arrayAddr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero objectHandle)
                (fun () -> CliType.ObjectRef None)
                1
                state

        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arrayAddr, 0)
                Projections = []
            },
        state

    let private objectHandleOnStack
        (fixture : MetadataImportFixture)
        (target : ManagedPointerSource)
        (state : IlMachineState)
        : CliType * IlMachineState
        =
        let objectHandleOnStackType =
            requiredTopLevelType fixture.BaseClassTypes.Corelib "System.Runtime.CompilerServices" "ObjectHandleOnStack"

        let state, objectHandleOnStackHandle =
            IlMachineState.concretizeType
                fixture.LoggerFactory
                fixture.BaseClassTypes
                state
                fixture.BaseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (objectHandleOnStackType.Identity, SignatureTypeKind.ValueType))

        let zero, state =
            IlMachineState.cliTypeZeroOfHandle state fixture.BaseClassTypes objectHandleOnStackHandle

        let value =
            match zero with
            | CliType.ValueType vt ->
                let ptrField =
                    IlMachineState.requiredOwnInstanceFieldId state objectHandleOnStackHandle "_ptr"

                CliValueType.WithFieldSetById ptrField (CliType.RuntimePointer (CliRuntimePointer.Managed target)) vt
                |> CliType.ValueType
            | other -> failwith $"ObjectHandleOnStack zero value was not a value type: %O{other}"

        value, state

    /// The `IMDInternalImport` handle of the loaded assembly named by `assemblyFullName`.
    let private metadataImportHandleOf (assemblyFullName : string) : CliType =
        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.MetadataImportHandle assemblyFullName))

    let private metadataImportHandle (fixture : MetadataImportFixture) : CliType =
        metadataImportHandleOf fixture.Assembly.Name.FullName

    let private invokeMetadataImportNative
        (fixture : MetadataImportFixture)
        (metadataImportType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (arguments : CliType list)
        (state : IlMachineState)
        : IlMachineState
        =
        let thread = ThreadId 0

        let methodState =
            match
                MethodState.Empty
                    state.TypeSystem.ConcreteTypes
                    fixture.BaseClassTypes
                    state.TypeSystem._LoadedAssemblies
                    fixture.BaseClassTypes.Corelib
                    method
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (ImmutableArray.CreateRange arguments)
                    None
            with
            | Ok methodState -> methodState
            | Error missing ->
                failwith $"Unexpected missing assembly references creating MetadataImport frame: %O{missing}"

        let state =
            { state with
                ThreadState = Map.empty |> Map.add thread (ThreadState.New methodState)
            }

        let ctx : NativeCallContext =
            {
                LoggerFactory = fixture.LoggerFactory
                BaseClassTypes = fixture.BaseClassTypes
                Thread = thread
                State = state
                Instruction = state.ThreadState.[thread].MethodState
                TargetAssembly = fixture.BaseClassTypes.Corelib
                TargetType = metadataImportType
            }

        match NativeDispatch.tryExecute ctx with
        | Some (NativeHandlerResult.Completed (state, _)) -> state
        | Some result -> failwith $"unexpected MetadataImport execution result: %O{result}"
        | None -> failwith "MetadataImport native method did not match"

    /// `MetadataImport.Enum` over the loaded assembly named by `assemblyFullName`, which `state` must hold.
    let private invokeEnumIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (tokenType : int32)
        (parent : int32)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        let state, metadataImportType, enumMethod =
            metadataImportQCallMethod fixture state "MetadataImport_Enum"

        let lengthOut, state = allocateInt32Out fixture -1 state
        let shortResult, state = allocateInt32Buffer fixture 16 0 state
        let longResult, state = allocateObjectOut fixture state
        let longResultHandle, state = objectHandleOnStack fixture longResult state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                enumMethod
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 tokenType)
                    CliType.Numeric (CliNumericType.Int32 parent)
                    CliType.RuntimePointer (CliRuntimePointer.Managed lengthOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed shortResult)
                    longResultHandle
                ]
                state

        let length = readInt32Out fixture.BaseClassTypes state lengthOut

        let tokens, storage =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed longResult)
            with
            | CliType.ObjectRef (Some arrayAddr) ->
                let tokens =
                    [ 0 .. int length - 1 ]
                    |> List.map (fun index ->
                        match
                            ManagedHeap.getArrayValue arrayAddr index state.ManagedHeap
                            |> CliType.unwrapPrimitiveLikeDeep
                        with
                        | CliType.Numeric (CliNumericType.Int32 token) -> token
                        | other -> failwith $"expected Int32 token in long result, got %O{other}"
                    )

                tokens, EnumResultStorage.LongResult
            | CliType.ObjectRef None ->
                [ 0 .. int length - 1 ] |> List.map (readInt32BufferElement state shortResult),
                EnumResultStorage.ShortResult
            | other -> failwith $"expected object reference in long result slot, got %O{other}"

        length, tokens, storage, state

    let private invokeEnum
        (fixture : MetadataImportFixture)
        (tokenType : int32)
        (parent : int32)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnumIn fixture fixture.Assembly.Name.FullName tokenType parent state

    /// `MetadataTokenType.FieldDef`, as `MetadataImport.EnumFields` passes it.
    let private invokeEnumFields
        (fixture : MetadataImportFixture)
        (targetType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnum fixture 0x04000000 (typeDefToken targetType.TypeDefHandle) state

    /// `MetadataTokenType.TypeDef`, as `MetadataImport.EnumNestedTypes` passes it — which asks for
    /// the parent's *nested classes*, not for TypeDefs at large.
    let private invokeEnumNestedTypes
        (fixture : MetadataImportFixture)
        (targetType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnum fixture 0x02000000 (typeDefToken targetType.TypeDefHandle) state

    /// `MetadataTokenType.Property`, as `MetadataImport.EnumProperties` passes it.
    let private invokeEnumProperties
        (fixture : MetadataImportFixture)
        (targetType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnum fixture 0x17000000 (typeDefToken targetType.TypeDefHandle) state

    /// The property tokens the *host* CLR reports for a type in the fixture's image, in the order it
    /// reports them. `PropertyInfo.MetadataToken` is the raw `mdtProperty` token, so this is an
    /// oracle from outside PawPrint's own parse rather than a restatement of it.
    ///
    /// `DeclaredOnly` is what makes the comparison exact: `RuntimeType.PopulateProperties` walks the
    /// base chain and can drop inherited privates and vtable-slot duplicates, and none of that
    /// filtering is the QCall's job. Restricted to one type's own rows, the managed result is the
    /// PropertyMap run itself.
    let private hostDeclaredProperties (hostType : System.Type) : System.Reflection.PropertyInfo array =
        hostType.GetProperties (
            System.Reflection.BindingFlags.DeclaredOnly
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Instance
            ||| System.Reflection.BindingFlags.Static
        )

    let private hostPropertyTokens (image : byte array) (typeName : string) : int32 list =
        (System.Reflection.Assembly.Load image).GetType (typeName, true)
        |> hostDeclaredProperties
        |> Array.map (fun property -> property.MetadataToken)
        |> List.ofArray

    /// Every property row in the image, as the host CLR sees it. Used where the assertion should
    /// range over the whole image rather than over the handful of shapes anyone thought to write
    /// down, so a property added to the fixture is covered without anyone remembering to extend a
    /// list.
    let private hostPropertiesOfImage (image : byte array) : System.Reflection.PropertyInfo array =
        (System.Reflection.Assembly.Load image).GetTypes ()
        |> Array.collect hostDeclaredProperties

    /// The host CLR's `PropertyInfo` for one named property. Used as the source of the *token* to
    /// poke PawPrint with, so that a handler bug cannot pick its own input.
    let private hostPropertyNamed
        (image : byte array)
        (typeName : string)
        (propertyName : string)
        : System.Reflection.PropertyInfo
        =
        (System.Reflection.Assembly.Load image).GetType (typeName, true)
        |> hostDeclaredProperties
        |> Array.find (fun property -> property.Name = propertyName)

    let private invokeGetFieldDefProps
        (fixture : MetadataImportFixture)
        (field : FieldInfo<GenericParamFromMetadata, TypeDefn>)
        (state : IlMachineState)
        : EvalStackValue * int32 * IlMachineState
        =
        let state, metadataImportType, getFieldDefPropsMethod =
            metadataImportMethod fixture state "GetFieldDefProps" 3

        let attributesOut, state = allocateInt32Out fixture 0 state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getFieldDefPropsMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 (fieldDefToken field.Handle))
                    CliType.RuntimePointer (CliRuntimePointer.Managed attributesOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, readInt32Out fixture.BaseClassTypes state attributesOut, state

    let private allocateConstArrayOut
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        let zero, state =
            IlMachineState.cliTypeZeroOfHandle state fixture.BaseClassTypes fixture.ConstArrayHandle

        let arrayAddr, state =
            IlMachineState.allocateArray fixture.ConstArrayHandle (fun () -> zero) 1 state

        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arrayAddr, 0)
                Projections = []
            },
        state

    /// Read back a `ConstArray` written through `ptr`: its `m_length`, the bytes its `m_constArray`
    /// addresses, and the raw `m_constArray` pointer itself. The pointer is returned because it is
    /// part of the contract and not merely a route to the bytes: a handler that hands back the right
    /// bytes over the wrong pointer shape breaks the guest's `ConstArray[i]` while satisfying every
    /// content assertion.
    let private readConstArrayOut
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        (ptr : ManagedPointerSource)
        : int32 * byte array * ManagedPointerSource
        =
        let cli =
            IlMachineState.readManagedByref fixture.BaseClassTypes state (ManagedPointerSource.requireAddressed ptr)

        let valueType =
            match cli with
            | CliType.ValueType vt -> vt
            | other -> failwith $"expected ConstArray ValueType, got %O{other}"

        let lengthFieldId =
            IlMachineState.requiredOwnInstanceFieldId state fixture.ConstArrayHandle "m_length"

        let pointerFieldId =
            IlMachineState.requiredOwnInstanceFieldId state fixture.ConstArrayHandle "m_constArray"

        let length =
            match
                CliValueType.DereferenceFieldById lengthFieldId valueType
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.Numeric (CliNumericType.Int32 n) -> n
            | other -> failwith $"expected Int32 ConstArray.m_length, got %O{other}"

        let pointer =
            match
                CliValueType.DereferenceFieldById pointerFieldId valueType
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ptr) -> ptr
            | other -> failwith $"expected managed pointer for ConstArray.m_constArray, got %O{other}"

        let bytes =
            match pointer with
            | ManagedPointerSource.Null ->
                if length = 0 then
                    [||]
                else
                    failwith $"ConstArray with length %d{length} but null pointer"
            | ManagedPointerSource.Byref {
                                             Root = ByrefRoot.ArrayElement (arrayAddr, baseIndex)
                                             Projections = []
                                         } ->
                Array.init
                    length
                    (fun i ->
                        match
                            ManagedHeap.getArrayValue arrayAddr (baseIndex + i) state.ManagedHeap
                            |> CliType.unwrapPrimitiveLikeDeep
                        with
                        | CliType.Numeric (CliNumericType.UInt8 b) -> UInt8Source.value "ConstArray byte" b
                        | other -> failwith $"expected UInt8 in ConstArray storage, got %O{other}"
                    )
            | ManagedPointerSource.Byref {
                                             Root = ByrefRoot.PeByteRange _
                                             Projections = _
                                         } ->
                // Read through the pointer itself, byte cursor and all, as a guest's
                // `ConstArray[i]` does: a pointer into the whole `#Blob` heap carries the blob's
                // offset in that cursor, so reading the root from zero would read the wrong bytes.
                NativeCall.readCountedBytes "readConstArrayOut" fixture.BaseClassTypes state pointer length
            | other -> failwith $"unexpected ConstArray.m_constArray pointer %O{other}"

        length, bytes, pointer

    let private invokeGetCustomAttributeProps
        (fixture : MetadataImportFixture)
        (attrToken : int32)
        (state : IlMachineState)
        : EvalStackValue * int32 * (int32 * byte array * ManagedPointerSource) * IlMachineState
        =
        let state, metadataImportType, getCustomAttributePropsMethod =
            metadataImportMethod fixture state "GetCustomAttributeProps" 4

        let ctorOut, state = allocateInt32Out fixture 0 state
        let signatureOut, state = allocateConstArrayOut fixture state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getCustomAttributePropsMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 attrToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed ctorOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed signatureOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        let ctorToken = readInt32Out fixture.BaseClassTypes state ctorOut
        let constArray = readConstArrayOut fixture state signatureOut
        returnValue, ctorToken, constArray, state

    let private singleCustomAttributeForType
        (assembly : DumpedAssembly)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : int32 * WoofWare.PawPrint.CustomAttribute
        =
        let parentToken =
            let handle : EntityHandle = TypeDefinitionHandle.op_Implicit typeInfo.TypeDefHandle
            MetadataTokens.GetToken handle

        let tokens =
            match assembly.CustomAttributesByParentToken.TryGetValue parentToken with
            | true, t -> t
            | false, _ -> failwith $"no CustomAttributes for parent token 0x%08x{parentToken}"

        match tokens.Length with
        | 1 -> ()
        | n -> failwith $"expected exactly one CustomAttribute for parent token 0x%08x{parentToken}, got %d{n}"

        let attrToken = tokens.[0]

        let attrHandle =
            match MetadataToken.ofInt attrToken with
            | MetadataToken.CustomAttribute h -> h
            | other -> failwith $"expected CustomAttribute token, got %O{other}"

        attrToken, assembly.Attributes.[attrHandle]

    [<Test>]
    let ``MetadataImport Enum returns FieldDef tokens for TypeDef`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumFields fixture fixture.TargetType fixture.State

        length |> shouldEqual 3
        storage |> shouldEqual EnumResultStorage.ShortResult

        tokens
        |> shouldEqual
            [
                fieldDefToken fixture.InstanceField.Handle
                fieldDefToken fixture.StaticField.Handle
                fieldDefToken fixture.LiteralField.Handle
            ]

    [<Test>]
    let ``MetadataImport Enum returns empty FieldDef list for type without fields`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumFields fixture fixture.EmptyType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []
        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum uses large result for more than sixteen FieldDef tokens`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumFields fixture fixture.ManyFieldsType fixture.State

        length |> shouldEqual 17
        storage |> shouldEqual EnumResultStorage.LongResult
        tokens |> shouldEqual (fieldDefTokens fixture.ManyFieldsType)

    [<Test>]
    let ``MetadataImport Enum returns generic TypeDef field tokens`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumFields fixture fixture.GenericType fixture.State

        length |> shouldEqual 2
        storage |> shouldEqual EnumResultStorage.ShortResult
        tokens |> shouldEqual (fieldDefTokens fixture.GenericType)

    /// Resolve a nested type by name, for use as the *expected* answer. Deliberately via
    /// `TryGetNestedTypeDef`, which is a different index from the one under test
    /// (`NestedTypeDefsByEnclosing`): reading the expectation out of the index being tested would
    /// pass for any self-consistent wrong answer.
    let private requiredNestedType
        (fixture : MetadataImportFixture)
        (enclosing : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (name : string)
        : int32
        =
        fixture.Assembly.TryGetNestedTypeDef enclosing.TypeDefHandle "" name
        |> Option.defaultWith (fun () -> failwith $"nested type %s{name} not found in %s{enclosing.Name}")
        |> fun ty -> typeDefToken ty.TypeDefHandle

    [<Test>]
    let ``MetadataImport Enum returns nested TypeDef tokens in declaration order`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumNestedTypes fixture fixture.SeveralNestedType fixture.State

        length |> shouldEqual 3
        storage |> shouldEqual EnumResultStorage.ShortResult

        // Order is guest-observable — `RuntimeType.PopulateNestedClasses` passes it straight
        // through to `Type.GetNestedTypes()` — so pin the sequence, not just the set.
        tokens
        |> shouldEqual
            [
                requiredNestedType fixture fixture.SeveralNestedType "NestedPublicFirst"
                requiredNestedType fixture fixture.SeveralNestedType "NestedPrivateSecond"
                requiredNestedType fixture fixture.SeveralNestedType "NestedThirdWithOwnNested"
            ]

    [<Test>]
    let ``MetadataImport Enum returns only immediately nested TypeDefs`` () : unit =
        let fixture = makeFixture ()

        let thirdType =
            fixture.Assembly.TryGetNestedTypeDef fixture.SeveralNestedType.TypeDefHandle "" "NestedThirdWithOwnNested"
            |> Option.defaultWith (fun () -> failwith "nested type NestedThirdWithOwnNested not found")

        // `DeeplyNested` belongs to this list and, per the previous test, not to its grandparent's.
        // A transitive walk would put it in both.
        let length, tokens, _, _ = invokeEnumNestedTypes fixture thirdType fixture.State

        length |> shouldEqual 1
        tokens |> shouldEqual [ requiredNestedType fixture thirdType "DeeplyNested" ]

    [<Test>]
    let ``MetadataImport Enum returns the single nested TypeDef of a simple outer type`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumNestedTypes fixture fixture.OuterType fixture.State

        length |> shouldEqual 1
        storage |> shouldEqual EnumResultStorage.ShortResult
        tokens |> shouldEqual [ typeDefToken fixture.InnerType.TypeDefHandle ]

    [<Test>]
    let ``MetadataImport Enum returns empty nested TypeDef list for a type with none`` () : unit =
        let fixture = makeFixture ()

        // The index stores no entry at all for such a type, so this pins that "absent" is reported
        // as an empty enumeration rather than as an error.
        let length, tokens, storage, _ =
            invokeEnumNestedTypes fixture fixture.EmptyType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []
        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum rejects a nil TypeDef parent for nested-type enumeration`` () : unit =
        let fixture = makeFixture ()

        // `RuntimeType.PopulateNestedClasses` screens nil tokens out before calling, and CoreCLR
        // asserts on one. Answering "no nested types" would look identical to a real empty result.
        let exn =
            Assert.Throws (fun () -> invokeEnum fixture 0x02000000 0x02000000 fixture.State |> ignore)

        exn.ToString () |> shouldContainText "nil TypeDef parent token"

    [<Test>]
    let ``MetadataImport Enum returns a type's PropertyDef tokens in declaration order`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, storage, _ =
            invokeEnumProperties fixture fixture.PropertyShapesType fixture.State

        // Eight declared properties; nothing is filtered by visibility, staticness, being an
        // indexer, being write-only, or carrying `SpecialName`, and order is guest-observable
        // because `PopulateProperties` appends in the order it receives.
        length |> shouldEqual 8
        storage |> shouldEqual EnumResultStorage.ShortResult
        tokens |> shouldEqual (hostPropertyTokens fixture.Image "PropertyShapes")

    [<Test>]
    let ``MetadataImport Enum returns only a type's own PropertyDef tokens`` () : unit =
        let fixture = makeFixture ()

        let _, derivedTokens, _, _ =
            invokeEnumProperties fixture fixture.PropertyShapesType fixture.State

        let baseType = requiredTopLevelType fixture.Assembly "" "PropertyBase"
        let _, baseTokens, _, _ = invokeEnumProperties fixture baseType fixture.State

        // `PopulateProperties` walks the base chain itself, calling `Enum` once per type, so an
        // implementation that helpfully included inherited properties would report each base
        // property twice to the guest. Asserted directly as well as via the host oracle, because
        // this is the specific way the arm goes wrong.
        baseTokens |> shouldEqual (hostPropertyTokens fixture.Image "PropertyBase")
        baseTokens.Length |> shouldEqual 1

        derivedTokens
        |> List.filter (fun token -> List.contains token baseTokens)
        |> shouldEqual []

    [<Test>]
    let ``MetadataImport Enum returns no PropertyDef tokens for a type with only fields`` () : unit =
        let fixture = makeFixture ()

        // `MetadataFields` has three fields and no properties, so this separately rules out an arm
        // that enumerated the wrong table: an empty type could not tell the two apart.
        let length, tokens, storage, _ =
            invokeEnumProperties fixture fixture.TargetType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []
        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum returns no PropertyDef tokens for an empty type`` () : unit =
        let fixture = makeFixture ()

        // A type with no PropertyMap row at all, as opposed to one whose run is empty.
        let length, tokens, _, _ =
            invokeEnumProperties fixture fixture.EmptyType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []

    [<Test>]
    let ``MetadataImport Enum rejects a non-TypeDef parent for property enumeration`` () : unit =
        let fixture = makeFixture ()

        let exn =
            Assert.Throws (fun () ->
                invokeEnum fixture 0x17000000 (fieldDefToken fixture.InstanceField.Handle) fixture.State
                |> ignore
            )

        exn.ToString ()
        |> shouldContainText "expected TypeDef parent token for property enumeration"

    [<Test>]
    let ``MetadataImport Enum rejects a TypeDef parent absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Unguarded, an out-of-range TypeDef handle reaches the metadata reader and surfaces as
        // `BadImageFormatException: Read out of bounds` — a PawPrint gap disguised as a corrupt
        // image.
        let exn =
            Assert.Throws (fun () -> invokeEnum fixture 0x17000000 0x02FFFFFF fixture.State |> ignore)

        exn.ToString () |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetFieldDefProps writes metadata field attributes`` () : unit =
        let fixture = makeFixture ()

        let returnValue, instanceAttributes, state =
            invokeGetFieldDefProps fixture fixture.InstanceField fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

        instanceAttributes
        |> shouldEqual (int32 System.Reflection.FieldAttributes.Public)

        let returnValue, staticAttributes, state =
            invokeGetFieldDefProps fixture fixture.StaticField state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

        staticAttributes
        |> shouldEqual (
            int32 (
                System.Reflection.FieldAttributes.Public
                ||| System.Reflection.FieldAttributes.Static
            )
        )

        let returnValue, literalAttributes, _ =
            invokeGetFieldDefProps fixture fixture.LiteralField state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

        literalAttributes
        |> shouldEqual (
            int32 (
                System.Reflection.FieldAttributes.Public
                ||| System.Reflection.FieldAttributes.Static
                ||| System.Reflection.FieldAttributes.Literal
                ||| System.Reflection.FieldAttributes.HasDefault
            )
        )

    let private invokeGetParentToken
        (fixture : MetadataImportFixture)
        (mdToken : int32)
        (state : IlMachineState)
        : EvalStackValue * int32 * IlMachineState
        =
        let state, metadataImportType, getParentTokenMethod =
            metadataImportMethod fixture state "GetParentToken" 3

        let parentOut, state = allocateInt32Out fixture 0 state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getParentTokenMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 mdToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed parentOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, readInt32Out fixture.BaseClassTypes state parentOut, state

    let private methodDefToken (handle : MethodDefinitionHandle) : int32 =
        let handle : EntityHandle = MethodDefinitionHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private methodHandleByName
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (name : string)
        : MethodDefinitionHandle
        =
        typeInfo.Methods
        |> List.tryFind (fun method -> method.Name = name)
        |> Option.map (fun method -> (MethodInfo.requireMetadata "test" method).Handle)
        |> Option.defaultWith (fun () -> failwith $"method %s{name} not found on %s{typeInfo.Name}")

    let private firstGenericParameterOfType
        (assembly : DumpedAssembly)
        (typeHandle : TypeDefinitionHandle)
        : GenericParameterHandle
        =
        let genericParams = assembly.TypeDefs.[typeHandle].Generics

        if genericParams.IsEmpty then
            failwith "expected at least one generic parameter on type"

        (fst genericParams.[0]).Handle.Get

    let private firstGenericParameterOfMethod
        (assembly : DumpedAssembly)
        (methodHandle : MethodDefinitionHandle)
        : GenericParameterHandle
        =
        let genericParams = assembly.Methods.[methodHandle].Generics

        if genericParams.IsEmpty then
            failwith "expected at least one generic parameter on method"

        (fst genericParams.[0]).Handle.Get

    let private firstParameterOfMethod
        (assembly : DumpedAssembly)
        (methodHandle : MethodDefinitionHandle)
        : ParameterHandle
        =
        let mr = assembly.PeReader.GetMetadataReader ()
        let methodDef = mr.GetMethodDefinition methodHandle
        let parameters = methodDef.GetParameters ()
        let mutable enumerator = parameters.GetEnumerator ()

        if enumerator.MoveNext () then
            enumerator.Current
        else
            failwith "expected at least one parameter on method"

    let private firstEventOfType
        (assembly : DumpedAssembly)
        (typeHandle : TypeDefinitionHandle)
        : EventDefinitionHandle
        =
        let mr = assembly.PeReader.GetMetadataReader ()
        let typeDef = mr.GetTypeDefinition typeHandle
        let events = typeDef.GetEvents ()
        let mutable enumerator = events.GetEnumerator ()

        if enumerator.MoveNext () then
            enumerator.Current
        else
            failwith "expected at least one event on type"

    let private firstPropertyOfType
        (assembly : DumpedAssembly)
        (typeHandle : TypeDefinitionHandle)
        : PropertyDefinitionHandle
        =
        let mr = assembly.PeReader.GetMetadataReader ()
        let typeDef = mr.GetTypeDefinition typeHandle
        let properties = typeDef.GetProperties ()
        let mutable enumerator = properties.GetEnumerator ()

        if enumerator.MoveNext () then
            enumerator.Current
        else
            failwith "expected at least one property on type"

    let private genericParamToken (handle : GenericParameterHandle) : int32 =
        let handle : EntityHandle = GenericParameterHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private parameterToken (handle : ParameterHandle) : int32 =
        let handle : EntityHandle = ParameterHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private eventToken (handle : EventDefinitionHandle) : int32 =
        let handle : EntityHandle = EventDefinitionHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private propertyToken (handle : PropertyDefinitionHandle) : int32 =
        let handle : EntityHandle = PropertyDefinitionHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    [<Test>]
    let ``MetadataImport GetParentToken returns nil for top-level TypeDef`` () : unit =
        let fixture = makeFixture ()

        let returnValue, parent, _ =
            invokeGetParentToken fixture (typeDefToken fixture.TargetType.TypeDefHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        // mdTypeDefNil = TypeDef table | row 0 = 0x02000000
        parent |> shouldEqual 0x02000000

    [<Test>]
    let ``MetadataImport GetParentToken returns enclosing TypeDef for nested type`` () : unit =
        let fixture = makeFixture ()

        let returnValue, parent, _ =
            invokeGetParentToken fixture (typeDefToken fixture.InnerType.TypeDefHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.OuterType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns declaring TypeDef for MethodDef`` () : unit =
        let fixture = makeFixture ()

        let methodHandle =
            match fixture.TargetType.Methods with
            | method :: _ -> (MethodInfo.requireMetadata "test" method).Handle
            | [] -> failwith "expected at least one method on MetadataFields (implicit .ctor)"

        let returnValue, parent, _ =
            invokeGetParentToken fixture (methodDefToken methodHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.TargetType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns declaring TypeDef for FieldDef`` () : unit =
        let fixture = makeFixture ()

        let returnValue, parent, _ =
            invokeGetParentToken fixture (fieldDefToken fixture.InstanceField.Handle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.TargetType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns decorated entity for CustomAttribute`` () : unit =
        let fixture = makeFixture ()

        let attrToken, _ =
            singleCustomAttributeForType fixture.Assembly fixture.ParameterlessAttrType

        let returnValue, parent, _ = invokeGetParentToken fixture attrToken fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.ParameterlessAttrType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns owning TypeDef for type GenericParam`` () : unit =
        let fixture = makeFixture ()

        let genericParamHandle =
            firstGenericParameterOfType fixture.Assembly fixture.GenericType.TypeDefHandle

        let returnValue, parent, _ =
            invokeGetParentToken fixture (genericParamToken genericParamHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.GenericType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns owning MethodDef for method GenericParam`` () : unit =
        let fixture = makeFixture ()

        let methodHandle = methodHandleByName fixture.MembersType "GenericMethod"

        let genericParamHandle = firstGenericParameterOfMethod fixture.Assembly methodHandle

        let returnValue, parent, _ =
            invokeGetParentToken fixture (genericParamToken genericParamHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (methodDefToken methodHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns owning MethodDef for ParamDef`` () : unit =
        let fixture = makeFixture ()

        let methodHandle = methodHandleByName fixture.MembersType "InstanceMethod"
        let paramHandle = firstParameterOfMethod fixture.Assembly methodHandle

        let returnValue, parent, _ =
            invokeGetParentToken fixture (parameterToken paramHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (methodDefToken methodHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns owning TypeDef for Event`` () : unit =
        let fixture = makeFixture ()

        let eventHandle =
            firstEventOfType fixture.Assembly fixture.MembersType.TypeDefHandle

        let returnValue, parent, _ =
            invokeGetParentToken fixture (eventToken eventHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.MembersType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetParentToken returns owning TypeDef for Property`` () : unit =
        let fixture = makeFixture ()

        let propertyHandle =
            firstPropertyOfType fixture.Assembly fixture.MembersType.TypeDefHandle

        let returnValue, parent, _ =
            invokeGetParentToken fixture (propertyToken propertyHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        parent |> shouldEqual (typeDefToken fixture.MembersType.TypeDefHandle)

    [<Test>]
    let ``MetadataImport GetCustomAttributeProps returns ctor token and signature blob`` () : unit =
        let fixture = makeFixture ()

        let attrToken, expected =
            singleCustomAttributeForType fixture.Assembly fixture.ParameterlessAttrType

        let returnValue, ctorToken, (length, bytes, _), _ =
            invokeGetCustomAttributeProps fixture attrToken fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        ctorToken |> shouldEqual (MetadataToken.toInt expected.Constructor)
        length |> shouldEqual expected.Value.Length

        bytes
        |> shouldEqual (Array.init expected.Value.Length (fun i -> expected.Value.[i]))

    [<Test>]
    let ``MetadataImport GetCustomAttributeProps returns blob for attribute with arguments`` () : unit =
        let fixture = makeFixture ()

        let attrToken, expected =
            singleCustomAttributeForType fixture.Assembly fixture.ArgumentAttrType

        let returnValue, ctorToken, (length, bytes, _), _ =
            invokeGetCustomAttributeProps fixture attrToken fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        ctorToken |> shouldEqual (MetadataToken.toInt expected.Constructor)
        length |> shouldEqual expected.Value.Length

        bytes
        |> shouldEqual (Array.init expected.Value.Length (fun i -> expected.Value.[i]))
        // Sanity check: the [Obsolete("deprecated")] blob must contain the literal "deprecated".
        let blobAsString = System.Text.Encoding.UTF8.GetString bytes
        blobAsString.Contains "deprecated" |> shouldEqual true

    let private memberRefToken (handle : MemberReferenceHandle) : int32 =
        let handle : EntityHandle = MemberReferenceHandle.op_Implicit handle
        MetadataTokens.GetToken handle

    let private invokeGetMemberRefProps
        (fixture : MetadataImportFixture)
        (memberTokenRef : int32)
        (state : IlMachineState)
        : EvalStackValue * (int32 * byte array * ManagedPointerSource) * IlMachineState
        =
        let state, metadataImportType, getMemberRefPropsMethod =
            metadataImportMethod fixture state "GetMemberRefProps" 3

        let signatureOut, state = allocateConstArrayOut fixture state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getMemberRefPropsMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 memberTokenRef)
                    CliType.RuntimePointer (CliRuntimePointer.Managed signatureOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, readConstArrayOut fixture state signatureOut, state

    /// The MemberRef row referring to <paramref name="memberName"/>; there must be exactly one.
    let private singleMemberRefNamed
        (assembly : DumpedAssembly)
        (memberName : string)
        : MemberReferenceHandle * MemberReference<MetadataToken>
        =
        assembly.Members
        |> Seq.filter (fun kvp -> kvp.Value.PrettyName = memberName)
        |> Seq.map (fun kvp -> kvp.Key, kvp.Value)
        |> Seq.toList
        |> function
            | [ result ] -> result
            | [] -> failwith $"no MemberRef named %s{memberName}"
            | many -> failwith $"expected exactly one MemberRef named %s{memberName}, got %d{many.Length}"

    /// ECMA-335 II.23.2 compressed unsigned integer; returns the value and the offset just past it.
    let private readCompressedUInt (bytes : byte array) (offset : int) : uint32 * int =
        let b0 = bytes.[offset]

        if b0 &&& 0x80uy = 0uy then
            uint32 b0, offset + 1
        elif b0 &&& 0xC0uy = 0x80uy then
            ((uint32 b0 &&& 0x3Fu) <<< 8) ||| uint32 bytes.[offset + 1], offset + 2
        else
            ((uint32 b0 &&& 0x1Fu) <<< 24)
            ||| (uint32 bytes.[offset + 1] <<< 16)
            ||| (uint32 bytes.[offset + 2] <<< 8)
            ||| uint32 bytes.[offset + 3],
            offset + 4

    [<Test>]
    let ``MetadataImport GetMemberRefProps returns the signature of a corelib attribute ctor`` () : unit =
        let fixture = makeFixture ()

        let _, expected =
            singleCustomAttributeForType fixture.Assembly fixture.ParameterlessAttrType

        // [System.Obsolete] is declared in corelib, so the test assembly refers to its ctor
        // through a MemberRef rather than a MethodDef. This is exactly the split that makes
        // CoreLib's MetadataImport.GetMethodSignature dispatch here instead of to
        // GetSigOfMethodDef (which the sibling MetadataImportGetSigOfMethodDef.cs covers).
        let ctorToken = MetadataToken.toInt expected.Constructor

        match MetadataToken.ofInt ctorToken with
        | MetadataToken.MemberReference _ -> ()
        | other -> failwith $"expected [Obsolete] ctor to be a MemberRef, got %O{other}"

        let returnValue, (length, bytes, _), _ =
            invokeGetMemberRefProps fixture ctorToken fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        // HASTHIS | DEFAULT (0x20), zero parameters, ELEMENT_TYPE_VOID (0x01) return.
        bytes |> shouldEqual [| 0x20uy ; 0x00uy ; 0x01uy |]
        length |> shouldEqual bytes.Length

    [<Test>]
    let ``MetadataImport GetMemberRefProps returns the signature of a ctor with parameters`` () : unit =
        let fixture = makeFixture ()

        let _, expected =
            singleCustomAttributeForType fixture.Assembly fixture.ArgumentAttrType

        let ctorToken = MetadataToken.toInt expected.Constructor

        let returnValue, (length, bytes, _), _ =
            invokeGetMemberRefProps fixture ctorToken fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        // HASTHIS | DEFAULT (0x20), one parameter, ELEMENT_TYPE_VOID (0x01) return,
        // ELEMENT_TYPE_STRING (0x0e) parameter.
        bytes |> shouldEqual [| 0x20uy ; 0x01uy ; 0x01uy ; 0x0Euy |]
        length |> shouldEqual bytes.Length

    [<Test>]
    let ``MetadataImport GetMemberRefProps returns a FIELD signature for a field MemberRef`` () : unit =
        let fixture = makeFixture ()

        // `string.Empty` — a static field on a corelib type, so its MemberRef carries a FIELD
        // signature. CoreCLR's callers rely on the leading calling-convention byte to tell
        // field references apart from method references (RuntimeModule.ResolveMethod rejects
        // MdSigCallingConvention.Field), so the distinction has to survive this call.
        let handle, memberRef = singleMemberRefNamed fixture.Assembly "Empty"

        match memberRef.Signature with
        | MemberSignature.Field _ -> ()
        | MemberSignature.Method _ -> failwith "expected String.Empty MemberRef to have a field signature"

        let returnValue, (length, bytes, _), _ =
            invokeGetMemberRefProps fixture (memberRefToken handle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        // FIELD (0x06), ELEMENT_TYPE_STRING (0x0e).
        bytes |> shouldEqual [| 0x06uy ; 0x0Euy |]
        length |> shouldEqual bytes.Length

    [<Test>]
    let ``MetadataImport GetMemberRefProps blob decodes to the eagerly-parsed signature`` () : unit =
        let fixture = makeFixture ()

        let members =
            fixture.Assembly.Members
            |> Seq.map (fun kvp -> kvp.Key, kvp.Value)
            |> Seq.toList

        members |> List.isEmpty |> shouldEqual false

        let mutable state = fixture.State

        for handle, memberRef in members do
            let returnValue, (length, bytes, _), nextState =
                invokeGetMemberRefProps fixture (memberRefToken handle) state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            length |> shouldEqual bytes.Length
            bytes.Length > 0 |> shouldEqual true

            // The blob we hand back must agree with the signature PawPrint decoded independently
            // (via MemberReference.make) when the assembly was read.
            let header = SignatureHeader bytes.[0]

            match memberRef.Signature with
            | MemberSignature.Field _ -> header.Kind |> shouldEqual SignatureKind.Field
            | MemberSignature.Method methodSig ->
                header.Kind |> shouldEqual SignatureKind.Method
                bytes.[0] |> shouldEqual methodSig.Header.Get.RawValue

                let offset =
                    if header.IsGeneric then
                        let genericParameterCount, offset = readCompressedUInt bytes 1
                        int genericParameterCount |> shouldEqual methodSig.GenericParameterCount
                        offset
                    else
                        1

                let parameterCount, _ = readCompressedUInt bytes offset
                int parameterCount |> shouldEqual methodSig.ParameterTypes.Length

    [<Test>]
    let ``MetadataImport GetMemberRefProps rejects a non-MemberRef token`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetMemberRefProps fixture (typeDefToken fixture.TargetType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message |> shouldContainText "expected MemberRef token"

    let private fieldNamed
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (name : string)
        : FieldInfo<GenericParamFromMetadata, TypeDefn>
        =
        typeInfo.Fields
        |> List.tryFind (fun field -> field.Name = name)
        |> Option.defaultWith (fun () -> failwith $"field %s{name} not found on %s{typeInfo.Name}")

    let private invokeGetSigOfFieldDef
        (fixture : MetadataImportFixture)
        (fieldToken : int32)
        (state : IlMachineState)
        : EvalStackValue * (int32 * byte array * ManagedPointerSource) * IlMachineState
        =
        let state, metadataImportType, getSigOfFieldDefMethod =
            metadataImportMethod fixture state "GetSigOfFieldDef" 3

        let signatureOut, state = allocateConstArrayOut fixture state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getSigOfFieldDefMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 fieldToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed signatureOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, readConstArrayOut fixture state signatureOut, state

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef returns the ECMA FIELD signature blob`` () : unit =
        let fixture = makeFixture ()

        // ECMA-335 II.23.2.4: a FIELD signature is the FIELD calling-convention byte (0x06)
        // followed by a Type (II.23.2.12). These expectations are derived from the standard
        // rather than read back out of the image, so they pin the blob's width as well as its
        // content: ELEMENT_TYPE_I4 = 0x08, _STRING = 0x0e, _SZARRAY = 0x1d, _VAR = 0x13 followed
        // by the compressed generic-parameter index.
        let cases =
            [
                fixture.SignatureShapesType, "Int32Field", [| 0x06uy ; 0x08uy |]
                fixture.SignatureShapesType, "StringField", [| 0x06uy ; 0x0Euy |]
                fixture.SignatureShapesType, "Int32ArrayField", [| 0x06uy ; 0x1Duy ; 0x08uy |]
                fixture.GenericType, "GenericField", [| 0x06uy ; 0x13uy ; 0x00uy |]
            ]

        let mutable state = fixture.State

        for typeInfo, fieldName, expected in cases do
            let field = fieldNamed typeInfo fieldName

            let returnValue, (length, bytes, _), nextState =
                invokeGetSigOfFieldDef fixture (fieldDefToken field.Handle) state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            bytes |> shouldEqual expected
            length |> shouldEqual expected.Length

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef returns the signature of a literal field`` () : unit =
        let fixture = makeFixture ()

        // The literal shape is the one that matters in practice: a literal has no FieldDesc, so
        // CoreCLR reflects over it with `MdFieldInfo` (RuntimeType.CoreCLR.cs, PopulateLiteralFields),
        // and `MdFieldInfo.FieldType` is the only managed caller of GetSigOfFieldDef.
        let _, (length, bytes, _), _ =
            invokeGetSigOfFieldDef fixture (fieldDefToken fixture.LiteralField.Handle) fixture.State

        // FIELD (0x06), ELEMENT_TYPE_I4 (0x08). A literal's signature describes its type only; the
        // constant 7 lives in the Constant table, not here.
        bytes |> shouldEqual [| 0x06uy ; 0x08uy |]
        length |> shouldEqual bytes.Length

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef agrees with the host runtime for every field`` () : unit =
        let fixture = makeFixture ()

        // Outside oracle: hand the same image to the host CLR and ask its own metadata engine the
        // same question. `Module.ResolveSignature` does not go through the managed
        // `MetadataImport.GetSigOfFieldDef`; for a FieldDef it calls `GetSignatureFromToken`, and
        // `MDInternalRO::GetSigFromToken` (md/runtime/mdinternalro.cpp) dispatches mdtFieldDef to
        // the same `MDInternalRO::GetSigOfFieldDef` and copies the blob byte for byte. This is the
        // only assertion that covers `VolatileField`, whose modreq carries an image-dependent
        // coded token that cannot be written down ahead of time.
        let hostModule = (System.Reflection.Assembly.Load fixture.Image).ManifestModule

        let fields = fixture.Assembly.Fields |> Seq.map (fun kvp -> kvp.Key) |> Seq.toList

        fields |> List.isEmpty |> shouldEqual false

        let mutable state = fixture.State

        for fieldHandle in fields do
            let token = fieldDefToken fieldHandle

            let returnValue, (length, bytes, _), nextState =
                invokeGetSigOfFieldDef fixture token state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            bytes |> shouldEqual (hostModule.ResolveSignature token)
            length |> shouldEqual bytes.Length

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef points at the field's own signature blob`` () : unit =
        let fixture = makeFixture ()
        let field = fieldNamed fixture.SignatureShapesType "Int32Field"

        let _, (length, _, pointer), state =
            invokeGetSigOfFieldDef fixture (fieldDefToken field.Handle) fixture.State

        // The pointer's shape is part of the contract, not just a route to the bytes. CoreCLR hands
        // back a PCCOR_SIGNATURE straight into the mapped metadata, and PawPrint models that with a
        // PeByteRange root whose Source names *this* FieldDef; `NativeSignature.resolveSignatureBlobHandle`
        // reads that provenance back when the blob later arrives as a `Signature`'s `_sig`. The
        // `ReinterpretAs byte` projection is equally required: `BinaryArithmetic` refuses
        // arithmetic on a bare PeByteRange root, so without it a guest's `ConstArray[i]` — which is
        // `((byte*)m_constArray)[index]` — would fail while every content assertion above still passed.
        let byteType = fixture.ByteHandle

        let expected =
            ManagedPointerSource.Byref
                {
                    Root =
                        ByrefRoot.PeByteRange
                            {
                                AssemblyFullName = fixture.Assembly.Name.FullName
                                Source =
                                    PeByteRangePointerSource.FieldSignatureBlob (
                                        ComparableFieldDefinitionHandle.Make field.Handle
                                    )
                                RelativeVirtualAddress = 0
                                // `int` is `06 08`, so the range covers exactly two bytes. Spelled out
                                // rather than taken from `length`, so that a handler which derived both the
                                // struct's length and the range's size from the same wrong place would
                                // still fail here.
                                Size = 2
                            }
                    Projections = [ ByrefProjection.ReinterpretAs byteType ]
                }

        length |> shouldEqual 2
        pointer |> shouldEqual expected

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef rejects a non-FieldDef token`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetSigOfFieldDef fixture (typeDefToken fixture.TargetType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message |> shouldContainText "expected FieldDef token"

    [<Test>]
    let ``MetadataImport GetSigOfFieldDef rejects a FieldDef absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Row 0xFFFFFF of the Field table; the fixture assembly has nothing like that many fields.
        let ex =
            Assert.Throws (fun () -> invokeGetSigOfFieldDef fixture 0x04FFFFFF fixture.State |> ignore)

        ex.Message |> shouldContainText "was not present in"

    let private invokeGetFieldMarshal
        (fixture : MetadataImportFixture)
        (mdToken : int32)
        (state : IlMachineState)
        : EvalStackValue * (int32 * byte array * ManagedPointerSource) * IlMachineState
        =
        let state, metadataImportType, getFieldMarshalMethod =
            metadataImportMethod fixture state "GetFieldMarshal" 3

        let fieldMarshalOut, state = allocateConstArrayOut fixture state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getFieldMarshalMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 mdToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed fieldMarshalOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, readConstArrayOut fixture state fieldMarshalOut, state

    /// One Param row of a `MarshalShapes` method, by its Sequence column (0 being the return value).
    let private marshalShapeParameter
        (fixture : MetadataImportFixture)
        (methodName : string)
        (sequenceNumber : int)
        : ParameterHandle
        =
        let mr = fixture.Assembly.PeReader.GetMetadataReader ()
        let methodHandle = methodHandleByName fixture.MarshalShapesType methodName

        (mr.GetMethodDefinition methodHandle).GetParameters ()
        |> Seq.filter (fun handle -> (mr.GetParameter handle).SequenceNumber = sequenceNumber)
        |> Seq.toList
        |> function
            | [ handle ] -> handle
            | [] -> failwith $"MarshalShapes.%s{methodName} has no Param row with sequence %d{sequenceNumber}"
            | handles ->
                failwith
                    $"MarshalShapes.%s{methodName} has %d{handles.Length} Param rows with sequence %d{sequenceNumber}"

    [<Test>]
    let ``MetadataImport GetFieldMarshal returns the MarshalSpec blob of each field`` () : unit =
        let fixture = makeFixture ()

        // Expectations derived from ECMA-335 II.23.4 rather than read back out of the image, so they
        // pin the blob's width as well as its content. The leading byte is a NATIVE_TYPE_* code,
        // which is *not* the ELEMENT_TYPE_* table: NATIVE_TYPE_I4 is 0x07 (corhdr.h), where
        // ELEMENT_TYPE_I4 is 0x08, and the two disagree exactly there.
        let cases =
            [
                // NATIVE_TYPE_BOOLEAN. The whole spec, with no trailing data at all.
                "Simple", [| 0x02uy |]
                // NATIVE_TYPE_FIXEDARRAY, count 4, then NATIVE_TYPE_I4.
                "ByValArray", [| 0x1Euy ; 0x04uy ; 0x07uy |]
                // The same, with a count of 200 — the one case whose II.23.2 compressed integer
                // needs two bytes, so a decoder that read one byte per integer would stop here.
                "BigByValArray", [| 0x1Euy ; 0x80uy ; 0xC8uy ; 0x07uy |]
                // NATIVE_TYPE_ARRAY, NATIVE_TYPE_U1, then the "sizeis" param index 2. No additive
                // and no flags byte follow, because the attribute set no SizeConst.
                "LpArray", [| 0x2Auy ; 0x04uy ; 0x02uy |]
                // NATIVE_TYPE_CUSTOMMARSHALER: an empty typelib GUID string, an empty native type
                // name, then the length-prefixed UTF-8 marshaller type name and cookie.
                "Custom",
                Array.concat
                    [
                        [| 0x2Cuy ; 0x00uy ; 0x00uy ; 0x0Fuy |]
                        System.Text.Encoding.UTF8.GetBytes "Some.Marshaller"
                        [| 0x02uy |]
                        System.Text.Encoding.UTF8.GetBytes "ck"
                    ]
                // NATIVE_TYPE_FIXEDSYSSTRING, size 8.
                "ByValTStr", [| 0x17uy ; 0x08uy |]
            ]

        let mutable state = fixture.State

        for fieldName, expected in cases do
            let field = fieldNamed fixture.MarshalShapesType fieldName

            let returnValue, (length, bytes, _), nextState =
                invokeGetFieldMarshal fixture (fieldDefToken field.Handle) state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            bytes |> shouldEqual expected
            length |> shouldEqual expected.Length

    [<Test>]
    let ``MetadataImport GetFieldMarshal reports no row as an empty ConstArray`` () : unit =
        let fixture = makeFixture ()
        let field = fieldNamed fixture.MarshalShapesType "Plain"

        let returnValue, (length, bytes, pointer), _ =
            invokeGetFieldMarshal fixture (fieldDefToken field.Handle) fixture.State

        // "No FieldMarshal row" is a *successful* call, not an error HRESULT: the FCall turns
        // `CLDB_E_RECORD_NOTFOUND` into S_OK with a null, zero-length ConstArray
        // (managedmdimport.cpp:356-362), and `GetMarshalAsCustomAttribute` distinguishes the two
        // answers by `nativeType.Length == 0` alone. A handler that reported failure here would
        // make every unattributed field throw BadImageFormatException.
        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        length |> shouldEqual 0
        bytes |> shouldEqual [||]
        pointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetFieldMarshal returns the MarshalSpec blob of a parameter`` () : unit =
        let fixture = makeFixture ()

        // The other half of the HasFieldMarshal coded index (ECMA-335 II.24.2.6), and the half a
        // real guest reaches today: `RuntimeParameterInfo`'s pseudo-attribute path is served.
        let plain = marshalShapeParameter fixture "Params" 1
        let marshalled = marshalShapeParameter fixture "Params" 2

        let returnValue, (plainLength, _, plainPointer), state =
            invokeGetFieldMarshal fixture (parameterToken plain) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        plainLength |> shouldEqual 0
        plainPointer |> shouldEqual ManagedPointerSource.Null

        let returnValue, (length, bytes, _), state =
            invokeGetFieldMarshal fixture (parameterToken marshalled) state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        // NATIVE_TYPE_LPWSTR.
        bytes |> shouldEqual [| 0x15uy |]
        length |> shouldEqual 1

        // `ParameterShapes.ReturnRow` carries `[return: MarshalAs(UnmanagedType.Bool)]`, so its
        // sequence-0 Param row is a FieldMarshal parent too — the shape that separates "walks the
        // Param run" from "indexes the parameter list".
        let mr = fixture.Assembly.PeReader.GetMetadataReader ()

        let returnRow =
            (mr.GetMethodDefinition (methodHandleByName fixture.ParameterShapesType "ReturnRow")).GetParameters ()
            |> Seq.filter (fun handle -> (mr.GetParameter handle).SequenceNumber = 0)
            |> Seq.exactlyOne

        let returnValue, (length, bytes, _), _ =
            invokeGetFieldMarshal fixture (parameterToken returnRow) state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        bytes |> shouldEqual [| 0x02uy |]
        length |> shouldEqual 1

    [<Test>]
    let ``MetadataImport GetFieldMarshal reports no row for a nil ParamDef token`` () : unit =
        let fixture = makeFixture ()

        // `mdParamDefNil`: the ParamDef table code with row 0. `RuntimeParameterInfo` manufactures
        // exactly this whenever the parameter has no Param row (RuntimeParameterInfo.cs:175, 190,
        // 208) — the usual case for an unattributed return value — and
        // `PseudoCustomAttribute.GetCustomAttributes` asks about it unconditionally, so this is a
        // token real guests pass rather than a malformed one. CoreCLR's binary search simply
        // matches no row.
        let returnValue, (length, bytes, pointer), _ =
            invokeGetFieldMarshal fixture 0x08000000 fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        length |> shouldEqual 0
        bytes |> shouldEqual [||]
        pointer |> shouldEqual ManagedPointerSource.Null

    /// The fields of a `MarshalAsAttribute` that CoreCLR's `MetadataImport_GetMarshalAs` QCall fills
    /// from a MarshalSpec on every platform, without its strings: `MarshalType` and `MarshalCookie`
    /// are compared against the host, with the lengths the QCall reports for them, through the
    /// `GetMarshalAs` handler further down. `SafeArraySubType` and `IidParameterIndex` are omitted
    /// because the QCall fills them only under FEATURE_COMINTEROP, so they differ between host
    /// platforms.
    type private DecodedMarshalAs =
        {
            Value : System.Runtime.InteropServices.UnmanagedType
            ArraySubType : System.Runtime.InteropServices.UnmanagedType
            SizeConst : int
            SizeParamIndex : int16
        }

    /// Decode a MarshalSpec (ECMA-335 II.23.4) the way CoreCLR's `ParseNativeTypeInfo`
    /// (mlinfo.cpp:135) does, so that the bytes the handler returns can be compared against the
    /// host CLR's own decoding of the same row. Every trailing item is optional: the parser stops
    /// as soon as the blob runs out, which is how `LpArray` gets a size-param index but no additive.
    let private decodeMarshalSpec (blob : byte array) : DecodedMarshalAs =
        let mutable offset = 0

        // ECMA-335 II.23.2 compressed unsigned integer.
        let uncompress () : int =
            let first = int blob.[offset]

            if first &&& 0x80 = 0 then
                offset <- offset + 1
                first
            elif first &&& 0xC0 = 0x80 then
                let value = ((first &&& 0x3F) <<< 8) ||| int blob.[offset + 1]
                offset <- offset + 2
                value
            else
                let value =
                    ((first &&& 0x1F) <<< 24)
                    ||| (int blob.[offset + 1] <<< 16)
                    ||| (int blob.[offset + 2] <<< 8)
                    ||| int blob.[offset + 3]

                offset <- offset + 4
                value

        let more () : bool = offset < blob.Length

        let nativeType = int blob.[0]
        offset <- 1

        let mutable arraySubType = 0
        let mutable sizeConst = 0
        let mutable sizeParamIndex = 0

        match nativeType with
        // NATIVE_TYPE_FIXEDARRAY: count, then element type.
        | 0x1E ->
            if more () then
                sizeConst <- uncompress ()

                if more () then
                    arraySubType <- uncompress ()
        // NATIVE_TYPE_FIXEDSYSSTRING: size only.
        | 0x17 ->
            if more () then
                sizeConst <- uncompress ()
        // NATIVE_TYPE_ARRAY: element type, "sizeis" param index, additive, flags. The flags byte
        // can clear the *multiplier* but never the param index, which is what the host reports as
        // `SizeParamIndex`.
        | 0x2A ->
            if more () then
                arraySubType <- uncompress ()

                if more () then
                    sizeParamIndex <- uncompress ()

                    if more () then
                        sizeConst <- uncompress ()

                        if more () then
                            uncompress () |> ignore
        // Everything else this fixture produces — NATIVE_TYPE_BOOLEAN, NATIVE_TYPE_LPWSTR — carries
        // nothing further, and NATIVE_TYPE_CUSTOMMARSHALER's trailing strings are the two fields
        // this type deliberately omits.
        | _ -> ()

        {
            Value = enum<System.Runtime.InteropServices.UnmanagedType> nativeType
            ArraySubType = enum<System.Runtime.InteropServices.UnmanagedType> arraySubType
            SizeConst = sizeConst
            SizeParamIndex = int16 sizeParamIndex
        }

    let private decodeHostMarshalAs (attribute : System.Runtime.InteropServices.MarshalAsAttribute) : DecodedMarshalAs =
        {
            Value = attribute.Value
            ArraySubType = attribute.ArraySubType
            SizeConst = attribute.SizeConst
            SizeParamIndex = attribute.SizeParamIndex
        }

    /// The host CLR's own `MarshalAsAttribute` for every field and for every parameter with a
    /// Param row in the fixture image, keyed by metadata token: an outside oracle, since the host
    /// parses the same image with its own native MarshalSpec parser.
    let private hostMarshalAs
        (fixture : MetadataImportFixture)
        : (int32 * System.Runtime.InteropServices.MarshalAsAttribute option) list *
          (int32 * System.Runtime.InteropServices.MarshalAsAttribute option) list
        =
        // Outside oracle: hand the same image to the host CLR and let its own native MarshalSpec
        // parser answer. This covers the whole image rather than the `MarshalShapes` type alone, so
        // every field and parameter without a FieldMarshal row is a check that the handler does not
        // invent one.
        let hostAssembly = System.Reflection.Assembly.Load fixture.Image

        let flags =
            System.Reflection.BindingFlags.DeclaredOnly
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Instance
            ||| System.Reflection.BindingFlags.Static

        // Token, and the host's own answer for that token. Built from the host's reflection surface
        // rather than from the image's tables, so the expectation does not come from the same
        // `MetadataReader` the handler reads.
        let hostFields =
            hostAssembly.GetTypes ()
            |> Seq.collect (fun ty -> ty.GetFields flags)
            |> Seq.map (fun field ->
                field.MetadataToken,
                System.Reflection.CustomAttributeExtensions.GetCustomAttribute<
                    System.Runtime.InteropServices.MarshalAsAttribute
                 >
                    field
                |> Option.ofObj
            )
            |> Seq.toList

        let hostParameters =
            hostAssembly.GetTypes ()
            |> Seq.collect (fun ty ->
                Seq.append
                    (ty.GetMethods flags |> Seq.cast<System.Reflection.MethodBase>)
                    (ty.GetConstructors flags |> Seq.cast<System.Reflection.MethodBase>)
            )
            |> Seq.collect (fun method ->
                // The return value is a Param row like any other (Sequence 0), and it is the only
                // route to `ParameterShapes.ReturnRow`'s marshalled row, which `GetParameters` does
                // not report.
                match method with
                | :? System.Reflection.MethodInfo as method ->
                    Seq.append (method.GetParameters ()) (Seq.singleton method.ReturnParameter)
                | _ -> method.GetParameters () :> seq<_>
            )
            // A parameter with no Param row reports the nil ParamDef token, which the dedicated test
            // above covers; including it here would compare a token that names no row against a host
            // answer for the same non-row, which is true but says nothing about a token that does.
            |> Seq.filter (fun parameter -> parameter.MetadataToken <> 0x08000000)
            |> Seq.map (fun parameter ->
                parameter.MetadataToken,
                System.Reflection.CustomAttributeExtensions.GetCustomAttribute<
                    System.Runtime.InteropServices.MarshalAsAttribute
                 >
                    parameter
                |> Option.ofObj
            )
            |> Seq.toList

        hostFields, hostParameters

    [<Test>]
    let ``MetadataImport GetFieldMarshal agrees with the host runtime for every field and parameter`` () : unit =
        let fixture = makeFixture ()

        let hostFields, hostParameters = hostMarshalAs fixture
        let mr = fixture.Assembly.PeReader.GetMetadataReader ()

        // Both lists must contain marshalled and unmarshalled members, or the comparison below is
        // vacuous on one side.
        hostFields |> List.filter (snd >> Option.isSome) |> List.length |> shouldEqual 6
        hostFields |> List.exists (snd >> Option.isNone) |> shouldEqual true

        hostParameters
        |> List.filter (snd >> Option.isSome)
        |> List.length
        |> shouldEqual 2

        hostParameters |> List.exists (snd >> Option.isNone) |> shouldEqual true

        let mutable state = fixture.State

        for token, hostAttribute in List.append hostFields hostParameters do
            let returnValue, (length, bytes, _), nextState =
                invokeGetFieldMarshal fixture token state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            length |> shouldEqual bytes.Length

            match hostAttribute with
            | None ->
                // The host reports no pseudo-attribute exactly when the blob is empty.
                bytes |> shouldEqual [||]
            | Some attribute ->
                bytes |> shouldNotEqual [||]
                decodeMarshalSpec bytes |> shouldEqual (decodeHostMarshalAs attribute)

        // The blob's *bytes* are checked once more against the image, so that a handler which
        // returned a correctly-decodable but truncated blob would still fail: the host decoder stops
        // early on a short blob for several of these shapes.
        for field in fixture.MarshalShapesType.Fields do
            let descriptor = (mr.GetFieldDefinition field.Handle).GetMarshallingDescriptor ()

            let expected =
                if descriptor.IsNil then
                    [||]
                else
                    mr.GetBlobBytes descriptor

            let _, (_, bytes, _), nextState =
                invokeGetFieldMarshal fixture (fieldDefToken field.Handle) state

            state <- nextState
            bytes |> shouldEqual expected

    [<Test>]
    let ``MetadataImport GetFieldMarshal points into the Blob heap at the blob's contents`` () : unit =
        let fixture = makeFixture ()
        let mr = fixture.Assembly.PeReader.GetMetadataReader ()
        let field = fieldNamed fixture.MarshalShapesType "Custom"
        let descriptor = (mr.GetFieldDefinition field.Handle).GetMarshallingDescriptor ()

        let _, (length, _, pointer), state =
            invokeGetFieldMarshal fixture (fieldDefToken field.Handle) fixture.State

        let byteType = fixture.ByteHandle

        // The root is the whole heap rather than the one blob, which is what lets a read continue
        // past the blob's end as it does over CoreCLR's mapped metadata; the blob itself is found by
        // the byte cursor. `Custom`'s blob is under 128 bytes, so its length prefix is one byte.
        let expected =
            ManagedPointerSource.Byref
                {
                    Root =
                        ByrefRoot.PeByteRange
                            {
                                AssemblyFullName = fixture.Assembly.Name.FullName
                                Source = PeByteRangePointerSource.BlobHeap
                                RelativeVirtualAddress = 0
                                Size = mr.GetHeapSize HeapIndex.Blob
                            }
                    Projections =
                        [
                            ByrefProjection.ReinterpretAs byteType
                            ByrefProjection.ByteOffset (MetadataTokens.GetHeapOffset descriptor + 1)
                        ]
                }

        pointer |> shouldEqual expected
        length |> shouldEqual (mr.GetBlobReader descriptor).Length

    let private allocateSlotOut
        (fixture : MetadataImportFixture)
        (elementType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (zero : CliType)
        (state : IlMachineState)
        : ManagedPointerSource * IlMachineState
        =
        let handle =
            AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes elementType

        let arrayAddr, state =
            IlMachineState.allocateArray (ConcreteTypeHandle.OneDimArrayZero handle) (fun () -> zero) 1 state

        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arrayAddr, 0)
                Projections = []
            },
        state

    /// Everything `GetMarshalAs` wrote, read back: the six integers, the three lengths, and each of
    /// the three `byte*` out-params decoded as the managed wrapper decodes it, as UTF-8 over exactly
    /// the bytes its length out-param reports (`None` for a null pointer).
    type private MarshalAsOut =
        {
            UnmanagedType : int32
            SafeArraySubType : int32
            SafeArrayUserDefinedSubType : string option
            SafeArrayUserDefinedSubTypeLength : int32
            ArraySubType : int32
            SizeParamIndex : int32
            SizeConst : int32
            MarshalType : string option
            MarshalTypeLength : int32
            MarshalCookie : string option
            MarshalCookieLength : int32
            IidParamIndex : int32
        }

    /// Call the handler with its twelve out-params seeded away from every value it writes, so an
    /// out-param it failed to write cannot pass for one it wrote. Returns those out-params' slots in
    /// the QCall's order.
    let private invokeGetMarshalAsRaw
        (fixture : MetadataImportFixture)
        (nativeTypePointer : ManagedPointerSource)
        (nativeTypeLength : int32)
        (state : IlMachineState)
        : EvalStackValue * ManagedPointerSource list * IlMachineState
        =
        let state, metadataImportType, getMarshalAsMethod =
            metadataImportQCallMethod fixture state "MetadataImport_GetMarshalAs"

        let int32Out (state : IlMachineState) : ManagedPointerSource * IlMachineState =
            allocateInt32Out fixture 0x5A5A5A5A state

        let pointerOut (state : IlMachineState) : ManagedPointerSource * IlMachineState =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.IntPtr
                (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0x5A5A5A5AL)))
                state

        let unmanagedTypeOut, state = int32Out state
        let safeArraySubTypeOut, state = int32Out state
        let safeArrayUserDefinedSubTypeOut, state = pointerOut state
        let safeArrayUserDefinedSubTypeLengthOut, state = int32Out state
        let arraySubTypeOut, state = int32Out state
        let sizeParamIndexOut, state = int32Out state
        let sizeConstOut, state = int32Out state
        let marshalTypeOut, state = pointerOut state
        let marshalTypeLengthOut, state = int32Out state
        let marshalCookieOut, state = pointerOut state
        let marshalCookieLengthOut, state = int32Out state
        let iidParamIndexOut, state = int32Out state

        let outs =
            [
                unmanagedTypeOut
                safeArraySubTypeOut
                safeArrayUserDefinedSubTypeOut
                safeArrayUserDefinedSubTypeLengthOut
                arraySubTypeOut
                sizeParamIndexOut
                sizeConstOut
                marshalTypeOut
                marshalTypeLengthOut
                marshalCookieOut
                marshalCookieLengthOut
                iidParamIndexOut
            ]

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getMarshalAsMethod
                ([
                    CliType.RuntimePointer (CliRuntimePointer.Managed nativeTypePointer)
                    CliType.Numeric (CliNumericType.Int32 nativeTypeLength)
                 ]
                 @ (outs |> List.map (CliRuntimePointer.Managed >> CliType.RuntimePointer)))
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state
        returnValue, outs, state

    let private invokeGetMarshalAs
        (fixture : MetadataImportFixture)
        (nativeTypePointer : ManagedPointerSource)
        (nativeTypeLength : int32)
        (state : IlMachineState)
        : EvalStackValue * MarshalAsOut * IlMachineState
        =
        let returnValue, outs, state =
            invokeGetMarshalAsRaw fixture nativeTypePointer nativeTypeLength state

        let out (index : int) : ManagedPointerSource = List.item index outs

        let readInt32 (index : int) : int32 =
            readInt32Out fixture.BaseClassTypes state (out index)

        // The managed wrapper's `new ReadOnlySpan<byte>(pointer, length)`, then UTF-8.
        let readString (pointerIndex : int) (lengthIndex : int) : string option =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed (out pointerIndex))
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null) -> None
            | CliType.RuntimePointer (CliRuntimePointer.Managed target) ->
                NativeCall.readCountedBytes
                    "invokeGetMarshalAs"
                    fixture.BaseClassTypes
                    state
                    target
                    (readInt32 lengthIndex)
                |> System.Text.Encoding.UTF8.GetString
                |> Some
            | other -> failwith $"expected a managed pointer in a byte* out-param, got %O{other}"

        let out =
            {
                UnmanagedType = readInt32 0
                SafeArraySubType = readInt32 1
                SafeArrayUserDefinedSubType = readString 2 3
                SafeArrayUserDefinedSubTypeLength = readInt32 3
                ArraySubType = readInt32 4
                SizeParamIndex = readInt32 5
                SizeConst = readInt32 6
                MarshalType = readString 7 8
                MarshalTypeLength = readInt32 8
                MarshalCookie = readString 9 10
                MarshalCookieLength = readInt32 10
                IidParamIndex = readInt32 11
            }

        returnValue, out, state

    [<Test>]
    let ``MetadataImport GetMarshalAs agrees with the host runtime for every field and parameter`` () : unit =
        let fixture = makeFixture ()
        let hostFields, hostParameters = hostMarshalAs fixture

        let marshalled =
            List.append hostFields hostParameters
            |> List.choose (fun (token, attribute) -> attribute |> Option.map (fun a -> token, a))

        // Six fields and two parameters, including the one shape with strings.
        marshalled.Length |> shouldEqual 8

        marshalled
        |> List.exists (fun (_, a) -> a.Value = System.Runtime.InteropServices.UnmanagedType.CustomMarshaler)
        |> shouldEqual true

        let mutable state = fixture.State

        for token, host in marshalled do
            let _, (length, _, pointer), nextState = invokeGetFieldMarshal fixture token state

            let returnValue, ours, nextState =
                invokeGetMarshalAs fixture pointer length nextState

            state <- nextState

            // BOOL TRUE.
            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 1))

            let byteLength (s : string) : int32 =
                match s with
                | null -> 0
                | s -> System.Text.Encoding.UTF8.GetByteCount s

            // The strings included, decoded by length as the host's managed wrapper decodes them.
            ours
            |> shouldEqual
                {
                    UnmanagedType = int32 host.Value
                    SafeArraySubType = int32 host.SafeArraySubType
                    SafeArrayUserDefinedSubType = None
                    SafeArrayUserDefinedSubTypeLength = 0
                    ArraySubType = int32 host.ArraySubType
                    SizeParamIndex = int32 host.SizeParamIndex
                    SizeConst = host.SizeConst
                    MarshalType = Option.ofObj host.MarshalType
                    MarshalTypeLength = byteLength host.MarshalType
                    MarshalCookie = Option.ofObj host.MarshalCookie
                    MarshalCookieLength = byteLength host.MarshalCookie
                    IidParamIndex = host.IidParameterIndex
                }

    [<Test>]
    let ``MetadataImport GetMarshalAs returns false without writing on a blob CoreCLR rejects`` () : unit =
        let fixture = makeFixture ()

        // NATIVE_TYPE_FIXEDARRAY with no size: `ParseNativeTypeInfo` returns FALSE, and the QCall
        // returns before writing any out-param.
        let blob, state =
            NativeCall.allocateBlobByteArray fixture.BaseClassTypes [| 0x1Euy |] fixture.State

        let returnValue, outs, state = invokeGetMarshalAsRaw fixture blob 1 state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

        for out in outs do
            match
                IlMachineState.readManagedByref fixture.BaseClassTypes state (ManagedPointerSource.requireAddressed out)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.Numeric (CliNumericType.Int32 0x5A5A5A5A)
            | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0x5A5A5A5AL)) -> ()
            | other -> failwith $"GetMarshalAs wrote %O{other} to an out-param despite returning false"

    [<Test>]
    let ``MetadataImport GetMarshalAs bounds a CustomMarshaler's strings by their length prefixes`` () : unit =
        let fixture = makeFixture ()
        let field = fieldNamed fixture.MarshalShapesType "Custom"

        let _, (length, _, pointer), state =
            invokeGetFieldMarshal fixture (fieldDefToken field.Handle) fixture.State

        let _, ours, _ = invokeGetMarshalAs fixture pointer length state

        // Independently of the host: the blob ends with the marshaler's type name and then the
        // cookie, each behind its own length prefix. Nothing in the blob terminates either string,
        // so only the lengths bound them: the type name stops before the cookie's prefix, and the
        // cookie stops at the end of the blob rather than running on into the `#Blob` heap.
        ours.MarshalType |> shouldEqual (Some "Some.Marshaller")
        ours.MarshalTypeLength |> shouldEqual "Some.Marshaller".Length
        ours.MarshalCookie |> shouldEqual (Some "ck")
        ours.MarshalCookieLength |> shouldEqual 2

    [<Test>]
    let ``MetadataImport GetFieldMarshal rejects a token that is not a HasFieldMarshal parent`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetFieldMarshal fixture (typeDefToken fixture.TargetType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message |> shouldContainText "expected FieldDef or ParamDef token"

    [<Test>]
    let ``MetadataImport GetFieldMarshal rejects a nil FieldDef token`` () : unit =
        let fixture = makeFixture ()

        // `mdFieldDefNil`. Unlike its ParamDef counterpart this is not a shape the runtime produces:
        // every `RuntimeFieldInfo` carries a real token, so a nil one means PawPrint minted it.
        let ex =
            Assert.Throws (fun () -> invokeGetFieldMarshal fixture 0x04000000 fixture.State |> ignore)

        ex.Message |> shouldContainText "nil FieldDef token"

    [<Test>]
    let ``MetadataImport GetFieldMarshal rejects a FieldDef absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Row 0xFFFFFF of the Field table; the fixture assembly has nothing like that many fields.
        // A deliberate divergence: CoreCLR never reads the parent row here, so its binary search
        // would just report "no FieldMarshal row" and hand back an empty ConstArray. No managed
        // caller can mint such a token, so answering "no attribute" would hide a PawPrint bug.
        let ex =
            Assert.Throws (fun () -> invokeGetFieldMarshal fixture 0x04FFFFFF fixture.State |> ignore)

        ex.Message |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetFieldMarshal rejects a ParamDef absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // The ParamDef half of the rejection above, which goes through a different bounds check.
        let ex =
            Assert.Throws (fun () -> invokeGetFieldMarshal fixture 0x08FFFFFF fixture.State |> ignore)

        ex.Message |> shouldContainText "was not present in"

    /// The four out-params of `GetDefaultValue`, read back: the 64-bit buffer, the `char*`, the
    /// length, and the ELEMENT_TYPE code.
    type private DefaultValueOut =
        {
            Value : int64
            StringPointer : ManagedPointerSource
            Length : int32
            CorElementType : int32
        }

    /// `MetadataImport.GetDefaultValue` over the loaded assembly named by `assemblyFullName`, which
    /// `state` must hold.
    let private invokeGetDefaultValueIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (fieldToken : int32)
        (state : IlMachineState)
        : EvalStackValue * DefaultValueOut * IlMachineState
        =
        let state, metadataImportType, getDefaultValueMethod =
            metadataImportMethod fixture state "GetDefaultValue" 6

        let valueOut, state =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.Int64
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)))
                state

        let stringValueOut, state =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.IntPtr
                (CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null))
                state

        let lengthOut, state = allocateInt32Out fixture 0 state
        let corElementTypeOut, state = allocateInt32Out fixture 0 state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getDefaultValueMethod
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 fieldToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed valueOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed stringValueOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed lengthOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed corElementTypeOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        let value =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed valueOut)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim v)) -> v
            | other -> failwith $"expected Int64 value out, got %O{other}"

        let stringPointer =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed stringValueOut)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ptr) -> ptr
            | other -> failwith $"expected managed pointer string out, got %O{other}"

        let out =
            {
                Value = value
                StringPointer = stringPointer
                Length = readInt32Out fixture.BaseClassTypes state lengthOut
                CorElementType = readInt32Out fixture.BaseClassTypes state corElementTypeOut
            }

        returnValue, out, state

    let private invokeGetDefaultValue
        (fixture : MetadataImportFixture)
        (fieldToken : int32)
        (state : IlMachineState)
        : EvalStackValue * DefaultValueOut * IlMachineState
        =
        invokeGetDefaultValueIn fixture fixture.Assembly.Name.FullName fieldToken state

    /// The UTF-16 code unit `byteOffset` bytes past the `char*` `pointer`, read through the
    /// interpreter's own dereference of a byte cursor.
    let private readCharThrough
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        (pointer : ManagedPointerSource)
        (byteOffset : int)
        : char
        =
        let advanced =
            ManagedPointerSource.addByteOffsetToByteView
                ByteOffsetNormalisationContext.nonArrayRootsOnly
                byteOffset
                pointer

        match
            IlMachineState.readManagedByref
                fixture.BaseClassTypes
                state
                (ManagedPointerSource.requireAddressed advanced)
            |> CliType.unwrapPrimitiveLikeDeep
        with
        | CliType.Char (hi, lo) -> char ((int hi <<< 8) ||| int lo)
        | other -> failwith $"expected a Char through %O{advanced}, got %O{other}"

    let private constantField
        (fixture : MetadataImportFixture)
        (name : string)
        : FieldInfo<GenericParamFromMetadata, TypeDefn>
        =
        fixture.ConstantShapesType.Fields
        |> List.tryFind (fun field -> field.Name = name)
        |> Option.defaultWith (fun () -> failwith $"constant field %s{name} not found")

    [<Test>]
    let ``MetadataImport GetDefaultValue packs each constant into the low bytes of the buffer`` () : unit =
        let fixture = makeFixture ()

        // ECMA-335 II.23.1.16 element types, and the value as CoreCLR's `m_ullValue` carries it:
        // the blob's bytes little-endian in the low bytes, with the high bytes zero. `MdConstant`
        // reinterprets only the low member-width bytes (`*(sbyte*)&buffer` and friends), so the
        // *upper* bytes are unobservable to a guest and zero is PawPrint's determinism choice
        // rather than a fidelity claim — CoreCLR leaves them as stack garbage.
        let cases =
            [
                "BoolConst", 0x02, 1L, 1
                "CharConst", 0x03, int64 'q', 2
                // -1 as I1 is the single byte 0xFF: zero-extended here, and the managed side
                // recovers the sign by reinterpreting the low byte.
                "SByteConst", 0x04, 0xFFL, 1
                "ByteConst", 0x05, 200L, 1
                "Int16Const", 0x06, 0xFED4L, 2
                "UInt16Const", 0x07, 40000L, 2
                "Int32Const", 0x08, 42L, 4
                "UInt32Const", 0x09, 3000000000L, 4
                "Int64Const", 0x0A, -1234567890123L, 8
                // All eight bytes set: the one case where zero-extension has nothing left to do.
                "UInt64Const", 0x0B, -1L, 8
                // Floating point is a bit pattern, not a conversion.
                "SingleConst", 0x0C, int64 (System.BitConverter.SingleToInt32Bits 0.25f), 4
                "DoubleConst", 0x0D, System.BitConverter.DoubleToInt64Bits 0.5, 8
            ]

        let mutable state = fixture.State

        for name, expectedElementType, expectedValue, expectedLength in cases do
            let field = constantField fixture name

            let returnValue, out, nextState =
                invokeGetDefaultValue fixture (fieldDefToken field.Handle) state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            out.CorElementType |> shouldEqual expectedElementType
            out.Value |> shouldEqual expectedValue
            out.Length |> shouldEqual expectedLength
            out.StringPointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetDefaultValue points at the constant blob for a string`` () : unit =
        let fixture = makeFixture ()
        let field = constantField fixture "StringConst"

        let _, out, state =
            invokeGetDefaultValue fixture (fieldDefToken field.Handle) fixture.State

        out.CorElementType |> shouldEqual 0x0E
        // Length is in *characters* here and in bytes for every other code: the FCall divides by
        // sizeof(WCHAR) only on this branch. "hello" is 5 chars in a 10-byte blob.
        out.Length |> shouldEqual 5
        out.Value |> shouldEqual 0L

        // The pointer must carry a `ReinterpretAs` projection, not just name the range:
        // `String.Ctor(char*, int, int)` offsets it before reading, and pointer arithmetic on a
        // bare PE-byte-range root is refused outright — the guest case fails without one. The
        // projection's *type* is not what makes the guest work (the copy is byte-wise, so `byte`
        // would also do); `char` is pinned here because it is the type the API declares, and
        // pinning it is what stops it drifting silently.
        match out.StringPointer with
        | ManagedPointerSource.Byref {
                                         Root = ByrefRoot.PeByteRange range
                                         Projections = [ ByrefProjection.ReinterpretAs charType
                                                         ByrefProjection.ByteOffset cursor ]
                                     } ->
            let mr = fixture.Assembly.PeReader.GetMetadataReader ()

            range.AssemblyFullName |> shouldEqual fixture.Assembly.Name.FullName
            range.Size |> shouldEqual (mr.GetHeapSize HeapIndex.Blob)

            // The whole `#Blob` heap, as CoreCLR's pointer is into its blob heap; the blob is found
            // by the cursor. "hello"'s blob is under 128 bytes, so its length prefix is one byte.
            let constantHandle = (mr.GetFieldDefinition field.Handle).GetDefaultValue ()

            constantHandle.IsNil |> shouldEqual false

            range.Source |> shouldEqual PeByteRangePointerSource.BlobHeap

            cursor
            |> shouldEqual (MetadataTokens.GetHeapOffset (mr.GetConstant constantHandle).Value + 1)

            // Look up Char in the *post*-invocation state: the handler is what concretizes it.
            let expectedCharType =
                AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes fixture.BaseClassTypes.Char

            charType |> shouldEqual expectedCharType
        | other -> failwith $"expected a char pointer over the constant blob, got %O{other}"

    [<Test>]
    let ``MetadataImport GetDefaultValue reports an empty string as a null pointer`` () : unit =
        // `_FillMDDefaultValue` nulls the pointer when the blob is zero-length
        // (mdinternalro.cpp:3214); the managed wrapper's `stringVal ?? string.Empty` is what turns
        // that back into "". Handing back a zero-length range instead would make the wrapper build
        // a string from a pointer addressing nothing.
        let fixture = makeFixture ()
        let field = constantField fixture "EmptyStringConst"

        let _, out, _ =
            invokeGetDefaultValue fixture (fieldDefToken field.Handle) fixture.State

        out.CorElementType |> shouldEqual 0x0E
        out.Length |> shouldEqual 0
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    /// Every string-typed Constant row of the fixture image and of CoreLib, each with the assembly
    /// that holds it and its HasConstant parent's token.
    let private stringConstantsUnderTest (fixture : MetadataImportFixture) : (DumpedAssembly * int32 * Constant) list =
        [ fixture.Assembly ; fixture.BaseClassTypes.Corelib ]
        |> List.collect (fun assembly ->
            let mr = assembly.PeReader.GetMetadataReader ()

            [
                for rid in 1 .. mr.GetTableRowCount TableIndex.Constant do
                    let constant = mr.GetConstant (MetadataTokens.ConstantHandle rid)

                    if constant.TypeCode = ConstantTypeCode.String then
                        yield assembly, MetadataTokens.GetToken constant.Parent, constant
            ]
        )

    /// Where a blob's contents start in its image's `#Blob` heap: past its ECMA-335 II.24.2.4
    /// length prefix, taken to be the shortest II.23.2 compressed form of the blob's length.
    let private blobContentOffset (mr : MetadataReader) (blob : BlobHandle) : int =
        let length = (mr.GetBlobReader blob).Length

        let prefixWidth =
            if length < 0x80 then 1
            elif length < 0x4000 then 2
            else 4

        MetadataTokens.GetHeapOffset blob + prefixWidth

    [<Test>]
    let ``MetadataImport GetDefaultValue points every string constant into the Blob heap at its contents`` () : unit =
        // CoreCLR's pointer is into its blob heap, which only grows, so it names the same bytes
        // however the Constant table is later re-sorted or rewritten. A `#Blob` heap offset is the
        // one coordinate of PawPrint's images with that property.
        let fixture = makeFixture ()
        let constants = stringConstantsUnderTest fixture

        let mutable state = fixture.State
        let mutable oddContents = 0
        let mutable evenContents = 0
        let mutable emptyBlobs = 0

        for assembly, token, constant in constants do
            let mr = assembly.PeReader.GetMetadataReader ()
            let blob = mr.GetBlobBytes constant.Value

            let returnValue, out, nextState =
                invokeGetDefaultValueIn fixture assembly.Name.FullName token state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            out.CorElementType |> shouldEqual 0x0E
            out.Length |> shouldEqual (blob.Length / 2)

            if blob.Length = 0 then
                emptyBlobs <- emptyBlobs + 1
                out.StringPointer |> shouldEqual ManagedPointerSource.Null
            else
                let contentOffset = blobContentOffset mr constant.Value

                if contentOffset % 2 = 0 then
                    evenContents <- evenContents + 1
                else
                    oddContents <- oddContents + 1

                let charType =
                    AllConcreteTypes.getRequiredNonGenericHandle
                        state.TypeSystem.ConcreteTypes
                        fixture.BaseClassTypes.Char

                out.StringPointer
                |> shouldEqual (
                    ManagedPointerSource.Byref
                        {
                            Root =
                                ByrefRoot.PeByteRange
                                    {
                                        AssemblyFullName = assembly.Name.FullName
                                        Source = PeByteRangePointerSource.BlobHeap
                                        RelativeVirtualAddress = 0
                                        Size = mr.GetHeapSize HeapIndex.Blob
                                    }
                            Projections =
                                [
                                    ByrefProjection.ReinterpretAs charType
                                    ByrefProjection.ByteOffset contentOffset
                                ]
                        }
                )

                // Code unit by code unit rather than through `Encoding.Unicode`, which would replace
                // a lone surrogate.
                let expected =
                    Array.init out.Length (fun i -> char (int blob.[2 * i] ||| (int blob.[2 * i + 1] <<< 8)))

                Array.init out.Length (fun i -> readCharThrough fixture state out.StringPointer (2 * i))
                |> shouldEqual expected

        // A blob's contents start wherever the heap puts them, so both parities must be read; and
        // an empty blob is the one string constant whose pointer is null.
        oddContents |> shouldBeGreaterThan 0
        evenContents |> shouldBeGreaterThan 0
        emptyBlobs |> shouldBeGreaterThan 0

    [<Test>]
    let ``MetadataImport GetDefaultValue's string pointer reads on past the blob into the Blob heap`` () : unit =
        // Over CoreCLR's mapped metadata, a read that runs off the end of a string constant's blob
        // sees whatever the heap holds next, and only the end of the heap bounds it.
        let fixture = makeFixture ()

        let constants =
            stringConstantsUnderTest fixture
            |> List.filter (fun (assembly, _, constant) ->
                ((assembly.PeReader.GetMetadataReader ()).GetBlobReader constant.Value).Length
                <> 0
            )

        let mutable state = fixture.State
        let mutable readsPastTheEnd = 0

        for assembly, token, constant in constants do
            let mr = assembly.PeReader.GetMetadataReader ()
            let blobLength = (mr.GetBlobReader constant.Value).Length
            let contentOffset = blobContentOffset mr constant.Value
            let heapSize = mr.GetHeapSize HeapIndex.Blob

            let _, out, nextState =
                invokeGetDefaultValueIn fixture assembly.Name.FullName token state

            state <- nextState

            let heapBytesAt (cursor : int) : char =
                let bytes =
                    assembly.PeReader
                        .GetMetadata()
                        .GetContent (mr.GetHeapMetadataOffset HeapIndex.Blob + contentOffset + cursor, 2)

                char (int bytes.[0] ||| (int bytes.[1] <<< 8))

            if contentOffset + blobLength + 2 <= heapSize then
                readsPastTheEnd <- readsPastTheEnd + 1

                readCharThrough fixture state out.StringPointer blobLength
                |> shouldEqual (heapBytesAt blobLength)

            // The heap's last two bytes are in reach, and a read straddling its end is refused
            // rather than invented.
            let lastChar = heapSize - contentOffset - 2

            readCharThrough fixture state out.StringPointer lastChar
            |> shouldEqual (heapBytesAt lastChar)

            Assert.Throws (fun () -> readCharThrough fixture state out.StringPointer (lastChar + 1) |> ignore)
            |> ignore

        readsPastTheEnd |> shouldBeGreaterThan 0

    [<Test>]
    let ``MetadataImport GetDefaultValue's string pointer into a dynamic module keeps its characters when the image is replaced``
        ()
        : unit
        =
        // CoreCLR's pointer is into its blob heap, which only grows: measured on .NET 10.0.14 and 11.0.0-rc.3
        // (`setconstant-decide/probe2`, scenario `pointer`), it still reads the old value after the owner's constant
        // changes and an earlier owner gains one. A dynamic module's image is replaced on each such call, and the
        // Constant table is re-sorted, so only a heap offset names the same bytes in the new image.
        let fixture = makeFixture ()
        let _, loggerFactory = LoggerFactory.makeTest ()

        let parts : DynamicAssemblyName =
            {
                SimpleName = "ConstantPointer"
                Version = System.Version (0, 0, 0, 0)
                Culture = ""
                PublicKey = ImmutableArray<byte>.Empty
                Flags = enum<System.Reflection.AssemblyFlags> 0
                HashAlgorithm = System.Reflection.AssemblyHashAlgorithm.Sha1
            }

        let scope = DynamicAssemblyImage.scope parts System.Guid.Empty

        let t, scope =
            match
                EmitScopeDefinitions.defineTopLevelTypeDef "T" System.Reflection.TypeAttributes.Public None [] scope
            with
            | TypeDefDefinition.Defined (rid, scope) -> rid, scope
            | TypeDefDefinition.Duplicate _ -> failwith "T is defined once"

        let m, scope =
            EmitScopeDefinitions.defineMethod
                t
                "M"
                (ImmutableArray.Create<byte> [| 0x00uy ; 0x02uy ; 0x01uy ; 0x0Euy ; 0x0Euy |])
                (System.Reflection.MethodAttributes.Public
                 ||| System.Reflection.MethodAttributes.Static)
                scope

        let param (sequence : int) (name : string) (scope : EmitScope) : HasConstant * EmitScope =
            match EmitScopeDefinitions.defineParam m sequence name 0 scope with
            | ParamDefinition.Defined (rid, scope) -> HasConstant.Param rid, scope
            | ParamDefinition.StrandsLaterMethods _ -> failwith "parameters in order strand nothing"

        let a, scope = param 1 "a" scope
        let b, scope = param 2 "b" scope

        let defined (owner : HasConstant) (value : string) (scope : EmitScope) : EmitScope =
            match EmitScopeDefinitions.defineConstant owner (ConstantValue.String value) scope with
            | ConstantDefinition.Defined scope -> scope
            | ConstantDefinition.DetachesAccessors -> failwith "a parameter has no accessors"

        let first = defined b "first-value" scope

        let state, assembly =
            match fixture.State.WithDynamicAssembly loggerFactory first with
            | Ok registered -> registered
            | Error existing -> failwith $"unexpected collision with %s{existing.DefinitionFullName}"

        let _, out, state =
            invokeGetDefaultValueIn fixture assembly.Name.FullName b.Token state

        out.CorElementType |> shouldEqual 0x0E
        out.Length |> shouldEqual "first-value".Length

        // `a` gains a constant, whose row sorts before `b`'s, and `b`'s changes.
        let second = first |> defined a "zz" |> defined b "second-value-longer"

        let state, replaced =
            state.WithEmitScope loggerFactory assembly.Name.FullName second

        let mr = replaced.PeReader.GetMetadataReader ()

        MetadataTokens.GetRowNumber (
            ConstantHandle.op_Implicit (
                (mr.GetParameter (MetadataTokens.ParameterHandle (b.Token &&& 0xFFFFFF))).GetDefaultValue ()
            )
            : EntityHandle
        )
        |> shouldEqual 2

        Array.init out.Length (fun i -> readCharThrough fixture state out.StringPointer (2 * i))
        |> System.String
        |> shouldEqual "first-value"

    [<Test>]
    let ``MetadataImport GetDefaultValue reports a null constant as ELEMENT_TYPE_CLASS`` () : unit =
        // A null reference constant is its own element type, distinct from "no Constant row at
        // all", and ECMA-335 II.22.9 fixes its blob at four zero bytes.
        let fixture = makeFixture ()
        let field = constantField fixture "NullStringConst"

        let _, out, _ =
            invokeGetDefaultValue fixture (fieldDefToken field.Handle) fixture.State

        out.CorElementType |> shouldEqual 0x12
        out.Length |> shouldEqual 4
        out.Value |> shouldEqual 0L
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetDefaultValue reports ELEMENT_TYPE_VOID for a field with no constant`` () : unit =
        // `MdConstant` turns VOID into DBNull.Value. CoreCLR leaves the buffer and length as stack
        // garbage on this path; PawPrint writes zeros, because a replay must not depend on the
        // host's stack.
        let fixture = makeFixture ()
        let field = constantField fixture "NotAConstant"

        let returnValue, out, _ =
            invokeGetDefaultValue fixture (fieldDefToken field.Handle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        out.CorElementType |> shouldEqual 0x01
        out.Value |> shouldEqual 0L
        out.Length |> shouldEqual 0
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    /// Rebuild the value the managed `MdConstant.GetValue` would produce from one set of
    /// `GetDefaultValue` out-params, so a test can compare against a host-CLR answer. This checks
    /// the packing and the element type together, in the way a guest would see them.
    let private decodeDefaultValueOut
        (fixture : MetadataImportFixture)
        (state : IlMachineState)
        (describe : string)
        (out : DefaultValueOut)
        : obj
        =
        match out.CorElementType with
        | 0x02 -> box (out.Value <> 0L)
        | 0x03 -> box (char (uint16 out.Value))
        | 0x04 -> box (sbyte (byte out.Value))
        | 0x05 -> box (byte out.Value)
        | 0x06 -> box (int16 (uint16 out.Value))
        | 0x07 -> box (uint16 out.Value)
        | 0x08 -> box (int32 (uint32 out.Value))
        | 0x09 -> box (uint32 out.Value)
        | 0x0A -> box out.Value
        | 0x0B -> box (uint64 out.Value)
        | 0x0C -> box (System.BitConverter.Int32BitsToSingle (int32 (uint32 out.Value)))
        | 0x0D -> box (System.BitConverter.Int64BitsToDouble out.Value)
        | 0x0E ->
            match out.StringPointer with
            | ManagedPointerSource.Null -> box ""
            | ManagedPointerSource.Byref {
                                             Root = ByrefRoot.PeByteRange _
                                         } as pointer ->
                System.String (Array.init out.Length (fun i -> readCharThrough fixture state pointer (i * 2)))
                |> box
            | other -> failwith $"unexpected string pointer %O{other}"
        | 0x12 -> null
        | other -> failwith $"unexpected element type 0x%x{other} for %s{describe}"

    [<Test>]
    let ``MetadataImport GetDefaultValue agrees with the host runtime for every literal`` () : unit =
        // Outside oracle: the same image in the host CLR, asked the same question through its own
        // metadata engine.
        let fixture = makeFixture ()

        let hostType =
            (System.Reflection.Assembly.Load fixture.Image).GetType "ConstantShapes"

        let literals =
            fixture.ConstantShapesType.Fields
            |> List.filter (fun field -> field.Attributes.HasFlag System.Reflection.FieldAttributes.Literal)

        literals.Length |> shouldEqual 15

        let mutable state = fixture.State

        for field in literals do
            let _, out, nextState =
                invokeGetDefaultValue fixture (fieldDefToken field.Handle) state

            state <- nextState

            decodeDefaultValueOut fixture state field.Name out
            |> shouldEqual (hostType.GetField(field.Name).GetRawConstantValue ())

    [<Test>]
    let ``MetadataImport GetDefaultValue rejects a token of an unsupported kind`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetDefaultValue fixture (typeDefToken fixture.TargetType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message
        |> shouldContainText "expected FieldDef, ParamDef or PropertyDef token"

    /// The bytes behind the `byte*` that `GetName` wrote, up to and including the NUL terminator,
    /// read straight out of the backing array rather than through `NativeCall.readNullTerminatedUtf8`.
    /// Decoding with the same assumption the handler encoded with would not distinguish UTF-8 from
    /// any other encoding, which is the single most likely way to get this wrong.
    ///
    /// A missing terminator surfaces as the array read running off the end, which `ManagedHeap`
    /// refuses; there is deliberately no scan limit here to soften that into a nicer message.
    let private readNameBufferIncludingTerminator (state : IlMachineState) (ptr : ManagedPointerSource) : byte array =
        match ptr with
        | ManagedPointerSource.Byref {
                                         Root = ByrefRoot.ArrayElement (arrayAddr, 0)
                                         Projections = []
                                     } ->
            let rec loop (index : int) (acc : byte list) : byte list =
                match
                    IlMachineState.getArrayValue arrayAddr index state
                    |> CliType.unwrapPrimitiveLikeDeep
                with
                | CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)) -> List.rev (0uy :: acc)
                | CliType.Numeric (CliNumericType.UInt8 b) ->
                    loop (index + 1) (UInt8Source.value "constant blob byte" b :: acc)
                | other -> failwith $"expected a byte in the name buffer at index %d{index}, got %O{other}"

            loop 0 [] |> Array.ofList
        | other -> failwith $"expected a byref to the first element of a byte array, got %O{other}"

    /// `MetadataImport.GetName` over the loaded assembly named by `assemblyFullName`, which `state` must hold.
    let private invokeGetNameIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (mdToken : int32)
        (state : IlMachineState)
        : EvalStackValue * byte array * IlMachineState
        =
        let state, metadataImportType, getNameMethod =
            metadataImportMethod fixture state "GetName" 3

        let nameOut, state =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.IntPtr
                (CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null))
                state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getNameMethod
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 mdToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed nameOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        let namePtr =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed nameOut)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ptr) -> ptr
            | other -> failwith $"expected a managed pointer written to the name out param, got %O{other}"

        returnValue, readNameBufferIncludingTerminator state namePtr, state

    let private invokeGetName
        (fixture : MetadataImportFixture)
        (mdToken : int32)
        (state : IlMachineState)
        : EvalStackValue * byte array * IlMachineState
        =
        invokeGetNameIn fixture fixture.Assembly.Name.FullName mdToken state

    [<Test>]
    let ``MetadataImport GetName returns each field's name as null-terminated UTF-8`` () : unit =
        let fixture = makeFixture ()

        // Expectations are derived from PawPrint's own parse of the name, so this test pins the
        // encoding and the terminator but *not* the name itself; the host-runtime test below is
        // what stops both sides from being wrong together.
        let fields = fixture.FieldNamesType.Fields

        fields
        |> List.map (fun field -> field.Name)
        |> shouldEqual [ "PlainNamedField" ; "LiteralNamedField" ; "Größe" ]

        let mutable state = fixture.State

        let actual =
            fields
            |> List.map (fun field ->
                let returnValue, bytes, nextState =
                    invokeGetName fixture (fieldDefToken field.Handle) state

                state <- nextState
                returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
                field.Name, bytes
            )

        let expected =
            fields
            |> List.map (fun field ->
                field.Name, Array.append (System.Text.Encoding.UTF8.GetBytes field.Name) [| 0uy |]
            )

        actual |> shouldEqual expected

    [<Test>]
    let ``MetadataImport GetName encodes a non-ASCII name as UTF-8, not one byte per character`` () : unit =
        let fixture = makeFixture ()
        let field = fieldNamed fixture.FieldNamesType "Größe"

        let _, bytes, _ = invokeGetName fixture (fieldDefToken field.Handle) fixture.State

        // Five characters, seven UTF-8 bytes: `ö` and `ß` are two bytes each. An ASCII or Latin-1
        // encode would produce six bytes and a UTF-16 one eleven, so the length alone separates
        // all three, and the byte sequence pins which UTF-8 it is.
        field.Name.Length |> shouldEqual 5

        bytes
        |> shouldEqual [| 0x47uy ; 0x72uy ; 0xC3uy ; 0xB6uy ; 0xC3uy ; 0x9Fuy ; 0x65uy ; 0x00uy |]

    [<Test>]
    let ``MetadataImport GetName agrees with the host runtime for every field`` () : unit =
        let fixture = makeFixture ()

        // Outside oracle: the same image, the host CLR's own metadata engine. `Module.ResolveField`
        // reaches literal fields too — it catches `MissingFieldException` and falls back to
        // `ResolveLiteralField`, which is the `MdFieldInfo` path this handler exists to serve.
        let hostModule = (System.Reflection.Assembly.Load fixture.Image).ManifestModule

        let fields = fixture.Assembly.Fields |> Seq.map (fun kvp -> kvp.Key) |> Seq.toList

        fields |> List.isEmpty |> shouldEqual false

        let mutable state = fixture.State

        for fieldHandle in fields do
            let token = fieldDefToken fieldHandle

            let returnValue, bytes, nextState = invokeGetName fixture token state
            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

            let expected =
                Array.append (System.Text.Encoding.UTF8.GetBytes (hostModule.ResolveField token).Name) [| 0uy |]

            bytes |> shouldEqual expected

    [<Test>]
    let ``MetadataImport GetName agrees with the host runtime for every property`` () : unit =
        let fixture = makeFixture ()

        // Same outside oracle as the field case, but `Module` has no `ResolveProperty`, so the
        // property rows are reached through the reflected type instead. `Item` is here because the
        // indexer's metadata name is not its C# spelling, which a name reconstructed from anything
        // other than the `#Strings` entry would get wrong.
        let hostType =
            (System.Reflection.Assembly.Load fixture.Image).GetType ("PropertyShapes", true)

        let hostProperties =
            hostType.GetProperties (
                System.Reflection.BindingFlags.DeclaredOnly
                ||| System.Reflection.BindingFlags.Public
                ||| System.Reflection.BindingFlags.NonPublic
                ||| System.Reflection.BindingFlags.Instance
                ||| System.Reflection.BindingFlags.Static
            )

        hostProperties
        |> Array.map (fun property -> property.Name)
        |> List.ofArray
        |> shouldEqual
            [
                "Alpha"
                "Beta"
                "Hidden"
                "Stat"
                "Item"
                "Größe"
                "Special"
                "WriteOnly"
            ]

        let mutable state = fixture.State

        for property in hostProperties do
            let returnValue, bytes, nextState =
                invokeGetName fixture property.MetadataToken state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

            bytes
            |> shouldEqual (Array.append (System.Text.Encoding.UTF8.GetBytes property.Name) [| 0uy |])

    [<Test>]
    let ``MetadataImport GetName rejects a token of an unsupported kind`` () : unit =
        let fixture = makeFixture ()

        // CoreCLR would answer a TypeDef token here (with the type's name), but no managed caller
        // ever passes one: `RuntimeType.Name` goes through `Cache.GetName()`/`ConstructName`. A
        // TypeDef arriving means a PawPrint gap, so it must be loud rather than answered.
        let ex =
            Assert.Throws (fun () ->
                invokeGetName fixture (typeDefToken fixture.FieldNamesType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message
        |> shouldContainText "expected FieldDef, PropertyDef, ParamDef or Event token"

    [<Test>]
    let ``MetadataImport GetName rejects a FieldDef token that is absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () -> invokeGetName fixture 0x04FFFFFF fixture.State |> ignore)

        ex.Message |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetName rejects a PropertyDef token that is absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Unguarded, this reaches `MetadataReader.GetPropertyDefinition` and surfaces as
        // `BadImageFormatException: Read out of bounds` — which reads as "your assembly is corrupt"
        // when the truth is that PawPrint was handed a token it should never have seen.
        let ex =
            Assert.Throws (fun () -> invokeGetName fixture 0x17FFFFFF fixture.State |> ignore)

        ex.Message |> shouldContainText "was not present in"

    /// `GetPropertyProps` is the one `MetadataImport` call with three out parameters, so the helper
    /// hands back all three: the null-terminated name bytes, the raw `Property.Flags` column, and
    /// the `ConstArray` triple (length, bytes, and the `m_constArray` pointer itself).
    let private invokeGetPropertyProps
        (fixture : MetadataImportFixture)
        (propertyToken : int32)
        (state : IlMachineState)
        : EvalStackValue * byte array * int32 * (int32 * byte array * ManagedPointerSource) * IlMachineState
        =
        let state, metadataImportType, getPropertyPropsMethod =
            metadataImportMethod fixture state "GetPropertyProps" 5

        let nameOut, state =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.IntPtr
                (CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null))
                state

        let attributesOut, state = allocateInt32Out fixture 0 state
        let signatureOut, state = allocateConstArrayOut fixture state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getPropertyPropsMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 propertyToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed nameOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed attributesOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed signatureOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        let namePtr =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed nameOut)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ptr) -> ptr
            | other -> failwith $"expected a managed pointer written to the name out param, got %O{other}"

        returnValue,
        readNameBufferIncludingTerminator state namePtr,
        readInt32Out fixture.BaseClassTypes state attributesOut,
        readConstArrayOut fixture state signatureOut,
        state

    /// The number of rows in the image's Property table, so a test can name the first row that is
    /// genuinely absent. This computes an *input*, not an expectation, so reading it from the same
    /// metadata library the handler uses is not circular.
    let private propertyTableRowCount (fixture : MetadataImportFixture) : int =
        System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
            fixture.Assembly.PeReader.GetMetadataReader (),
            System.Reflection.Metadata.Ecma335.TableIndex.Property
        )

    [<Test>]
    let ``MetadataImport GetPropertyProps returns the name, flags and signature of each property shape`` () : unit =
        let fixture = makeFixture ()

        // ECMA-335 II.23.2.5: a PropertySig is `PROPERTY (0x08) [| HASTHIS (0x20)]`, then a
        // compressed ParamCount, then the Type, then one Type per index parameter. These
        // expectations come from the standard rather than being read back out of the image, so they
        // pin the blob's width as well as its content: ELEMENT_TYPE_I4 = 0x08, _STRING = 0x0e,
        // _VAR = 0x13 followed by the compressed generic-parameter index.
        let cases =
            [
                // Instance, no index parameters: HASTHIS set, ParamCount 0.
                "PropertyShapes", "Alpha", 0x0000, [| 0x28uy ; 0x00uy ; 0x08uy |]
                "PropertyShapes", "Beta", 0x0000, [| 0x28uy ; 0x00uy ; 0x0Euy |]
                "PropertyShapes", "Hidden", 0x0000, [| 0x28uy ; 0x00uy ; 0x08uy |]
                // Static: HASTHIS *clear*. This is the byte a handler that hardcoded 0x28 gets wrong.
                "PropertyShapes", "Stat", 0x0000, [| 0x08uy ; 0x00uy ; 0x08uy |]
                // The indexer: ParamCount 1, so the blob carries the index type after the property
                // type. Its metadata name is `Item`, not its C# spelling.
                "PropertyShapes", "Item", 0x0000, [| 0x28uy ; 0x01uy ; 0x08uy ; 0x08uy |]
                "PropertyShapes", "Größe", 0x0000, [| 0x28uy ; 0x00uy ; 0x08uy |]
                // The only property in the image whose Property.Flags column is not zero.
                "PropertyShapes", "Special", 0x0200, [| 0x28uy ; 0x00uy ; 0x08uy |]
                // ELEMENT_TYPE_VAR, generic parameter 0.
                "GenericPropertyHolder`1", "GenericProperty", 0x0000, [| 0x28uy ; 0x00uy ; 0x13uy ; 0x00uy |]
            ]

        let mutable state = fixture.State

        for typeName, propertyName, expectedFlags, expectedSignature in cases do
            let hostProperty = hostPropertyNamed fixture.Image typeName propertyName

            let returnValue, nameBytes, flags, (length, signatureBytes, _), nextState =
                invokeGetPropertyProps fixture hostProperty.MetadataToken state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

            nameBytes
            |> shouldEqual (Array.append (System.Text.Encoding.UTF8.GetBytes propertyName) [| 0uy |])

            flags |> shouldEqual expectedFlags
            signatureBytes |> shouldEqual expectedSignature
            length |> shouldEqual expectedSignature.Length

    [<Test>]
    let ``MetadataImport GetPropertyProps agrees with the host runtime for every property`` () : unit =
        let fixture = makeFixture ()

        // Outside oracle: the same image handed to the host CLR, whose answers come from CoreCLR's
        // own C++ metadata engine rather than from PawPrint's parse. This is what covers `Special`
        // without writing 0x0200 down a second time, and it ranges over every property row in the
        // image rather than the shapes listed above.
        //
        // The raw signature blob has no such oracle: `Module.ResolveSignature` refuses a property
        // token outright (`ArgumentException: Token 0x17...... is not valid in the scope of module`),
        // because the managed screen in `RuntimeModule.ResolveSignature` admits only
        // MemberRef/MethodDef/TypeSpec/StandAloneSig/FieldDef. See the next test for the parts of
        // the signature the host *can* answer.
        let hostProperties = hostPropertiesOfImage fixture.Image

        hostProperties.Length |> shouldEqual (propertyTableRowCount fixture)

        let mutable state = fixture.State

        for hostProperty in hostProperties do
            let returnValue, nameBytes, flags, _, nextState =
                invokeGetPropertyProps fixture hostProperty.MetadataToken state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

            nameBytes
            |> shouldEqual (Array.append (System.Text.Encoding.UTF8.GetBytes hostProperty.Name) [| 0uy |])

            flags |> shouldEqual (int32 hostProperty.Attributes)

    [<Test>]
    let ``MetadataImport GetPropertyProps signature agrees with the host runtime where it can`` () : unit =
        let fixture = makeFixture ()

        // The host cannot hand back the blob, but it can independently answer the two fields the
        // blob leads with, from the MethodSemantics rows rather than from the Property row's Type
        // blob. That covers every property in the image, including any added later that nobody
        // wrote a byte-for-byte expectation for.
        let hostProperties = hostPropertiesOfImage fixture.Image

        let mutable state = fixture.State

        for hostProperty in hostProperties do
            let _, _, _, (length, signatureBytes, _), nextState =
                invokeGetPropertyProps fixture hostProperty.MetadataToken state

            state <- nextState

            // `PropertyInfo` has no `IsStatic` of its own; staticness is the accessors'. A property
            // always has at least one accessor.
            let accessor =
                match hostProperty.GetMethod, hostProperty.SetMethod with
                | null, null -> failwith $"property %s{hostProperty.Name} has no accessor"
                | null, setter -> setter
                | getter, _ -> getter

            length |> shouldEqual signatureBytes.Length
            // ECMA-335 II.23.2.5: the low nibble is the PROPERTY calling convention (0x08) and
            // 0x20 is HASTHIS.
            signatureBytes.[0] &&& 0x0Fuy |> shouldEqual 0x08uy
            signatureBytes.[0] &&& 0x20uy <> 0uy |> shouldEqual (not accessor.IsStatic)

            // ParamCount is a *compressed* unsigned integer, so it occupies one byte only below
            // 0x80. Nothing in this fixture comes close, and an indexer with 128 parameters is not
            // a shape C# can express.
            hostProperty.GetIndexParameters().Length < 0x80 |> shouldEqual true

            signatureBytes.[1]
            |> shouldEqual (byte (hostProperty.GetIndexParameters().Length))

    [<Test>]
    let ``MetadataImport GetPropertyProps points at the property's own signature blob`` () : unit =
        let fixture = makeFixture ()
        let hostProperty = hostPropertyNamed fixture.Image "PropertyShapes" "Alpha"

        let _, _, _, (length, _, pointer), state =
            invokeGetPropertyProps fixture hostProperty.MetadataToken fixture.State

        // The pointer's shape is part of the contract, not merely a route to the bytes, and this is
        // the assertion that separates the two ways of building a `ConstArray`. CoreCLR hands back a
        // PCCOR_SIGNATURE straight into the mapped metadata; PawPrint models that with a PeByteRange
        // root naming *this* PropertyDef. Copying the blob into a managed `byte[]` instead — as the
        // `GetMemberRefProps` sibling does — would satisfy every content assertion above and still
        // be wrong: `NativeSignature.corSigPeByteRange` accepts only null or a PeByteRange, so the
        // blob would be unresolvable by the one thing that ever consumes it
        // (`RuntimePropertyInfo.Signature`, via the handle-less `Signature` constructor).
        //
        // The `ReinterpretAs byte` projection is equally required: `BinaryArithmetic` refuses
        // arithmetic on a bare PeByteRange root, so without it a guest's `ConstArray[i]` — which is
        // `((byte*)m_constArray)[index]` — would fail while every content assertion still passed.
        let byteType = fixture.ByteHandle

        let propertyHandle =
            System.Reflection.Metadata.Ecma335.MetadataTokens.PropertyDefinitionHandle hostProperty.MetadataToken

        let expected =
            ManagedPointerSource.Byref
                {
                    Root =
                        ByrefRoot.PeByteRange
                            {
                                AssemblyFullName = fixture.Assembly.Name.FullName
                                Source =
                                    PeByteRangePointerSource.PropertySignatureBlob (
                                        ComparablePropertyDefinitionHandle.Make propertyHandle
                                    )
                                RelativeVirtualAddress = 0
                                // `int Alpha { get; set; }` is `28 00 08`. Spelled out rather than taken
                                // from `length`, so that a handler which derived both the struct's length
                                // and the range's size from the same wrong place would still fail here.
                                Size = 3
                            }
                    Projections = [ ByrefProjection.ReinterpretAs byteType ]
                }

        length |> shouldEqual 3
        pointer |> shouldEqual expected

    [<Test>]
    let ``MetadataImport GetPropertyProps rejects a non-PropertyDef token`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetPropertyProps fixture (typeDefToken fixture.PropertyShapesType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.Message |> shouldContainText "expected PropertyDef token"

    [<Test>]
    let ``MetadataImport GetPropertyProps rejects a PropertyDef absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Two absent rows, because they catch different mistakes. Row 0xFFFFFF is far outside the
        // table and dies under almost any guard at all; the first row *past the end* is the one an
        // off-by-one guard (`> rowCount + 1`) would wave through, and it would then surface as
        // `BadImageFormatException: Read out of bounds` from inside the metadata reader — a PawPrint
        // gap wearing a corrupt image's clothes, which is exactly what the guard exists to prevent.
        let firstAbsentRow = propertyTableRowCount fixture + 1

        for token in [ 0x17FFFFFF ; 0x17000000 ||| firstAbsentRow ] do
            let ex =
                Assert.Throws (fun () -> invokeGetPropertyProps fixture token fixture.State |> ignore)

            ex.Message |> shouldContainText "was not present in"

    /// ECMA-335 II.22.28's `Semantics` column, as `MethodSemanticsAttributes` spells it.
    let private semanticsSetter : int32 = 0x0001
    let private semanticsGetter : int32 = 0x0002
    let private semanticsAddOn : int32 = 0x0008
    let private semanticsRemoveOn : int32 = 0x0010

    let private eventTableRowCount (fixture : MetadataImportFixture) : int =
        System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
            fixture.Assembly.PeReader.GetMetadataReader (),
            System.Reflection.Metadata.Ecma335.TableIndex.Event
        )

    /// `invokeEnumAssociates` over the loaded assembly named by `assemblyFullName`, which `state` must
    /// hold.
    let private invokeEnumAssociatesIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (parent : int32)
        (state : IlMachineState)
        : int32 * (int32 * int32) list * EnumResultStorage * IlMachineState
        =
        let length, values, storage, state =
            invokeEnumIn fixture assemblyFullName 0x06000000 parent state

        if values.Length % 2 <> 0 then
            failwith $"associates result should be method/semantics pairs, but had odd length %d{values.Length}"

        let pairs =
            values |> List.chunkBySize 2 |> List.map (fun pair -> pair.[0], pair.[1])

        length, pairs, storage, state

    /// `MetadataTokenType.MethodDef` with a Property or Event parent, as
    /// <c>Associates.AssignAssociates</c> passes it. Alone among the token types this QCall answers,
    /// the INT32 buffer here is not a token list: it is `ASSOCIATE_RECORD` *pairs*, and the managed
    /// caller reads `[i * 2]` and `[i * 2 + 1]`. Re-paired here so the tests can assert what the
    /// caller sees rather than a flat list whose stride they would have to keep in their heads.
    let private invokeEnumAssociates
        (fixture : MetadataImportFixture)
        (parent : int32)
        (state : IlMachineState)
        : int32 * (int32 * int32) list * EnumResultStorage * IlMachineState
        =
        invokeEnumAssociatesIn fixture fixture.Assembly.Name.FullName parent state

    /// The (accessor method token, MethodSemantics value) pairs the *host* CLR reports for a
    /// property, as a set. `PropertyInfo.GetGetMethod`/`GetSetMethod` come from CoreCLR's own
    /// metadata engine, so this is an oracle from outside PawPrint's parse; what it cannot tell us
    /// is the order the rows appear in, which is asserted separately.
    ///
    /// `nonPublic: true` matters: `Hidden` is private, and its accessors would otherwise vanish from
    /// the expectation while PawPrint (correctly) still reported them.
    let private hostPropertyAssociates (property : System.Reflection.PropertyInfo) : (int32 * int32) list =
        let getter = property.GetGetMethod true
        let setter = property.GetSetMethod true

        [
            if not (isNull getter) then
                getter.MetadataToken, semanticsGetter
            if not (isNull setter) then
                setter.MetadataToken, semanticsSetter
        ]
        |> List.sort

    [<Test>]
    let ``MetadataImport Enum reports every property's accessors as method and semantics pairs`` () : unit =
        let fixture = makeFixture ()

        // Ranges over every property row in the image rather than over the handful of shapes anyone
        // thought to write down, so a property added to the fixture is covered without anyone
        // remembering to extend a list.
        let mutable state = fixture.State
        let mutable seen = 0

        for hostProperty in hostPropertiesOfImage fixture.Image do
            let _, pairs, _, nextState =
                invokeEnumAssociates fixture hostProperty.MetadataToken state

            state <- nextState
            seen <- seen + 1

            List.sort pairs |> shouldEqual (hostPropertyAssociates hostProperty)

        // Guards against the whole loop being vacuous if the fixture's properties ever stopped
        // being discoverable through the host.
        seen |> shouldBeGreaterThan 8

    [<Test>]
    let ``MetadataImport Enum reports a property's accessors in MethodSemantics row order`` () : unit =
        let fixture = makeFixture ()

        // CoreCLR reads a contiguous run of MethodSemantics rows in *row* order and reports each
        // row's Semantics column verbatim; it does not sort, classify or normalise. So the sequence
        // below is a fact about the fixture's metadata, not about what an accessor "should" be.
        //
        // Roslyn emits the getter row before the setter row — checked over the pinned corelib, where
        // all 485 two-row property runs are getter-first and none is setter-first — which is exactly
        // why `WriteOnly` is here: it is the only run in the image that leads with a Setter, so
        // without it a handler that hardcoded row 0 to Getter would pass.
        let cases =
            [
                "Alpha", [ semanticsGetter ; semanticsSetter ]
                "Beta", [ semanticsGetter ]
                "Hidden", [ semanticsGetter ; semanticsSetter ]
                "Stat", [ semanticsGetter ; semanticsSetter ]
                "Item", [ semanticsGetter ]
                "Größe", [ semanticsGetter ; semanticsSetter ]
                "Special", [ semanticsGetter ; semanticsSetter ]
                "WriteOnly", [ semanticsSetter ]
            ]

        let mutable state = fixture.State

        for propertyName, expectedSemantics in cases do
            let hostProperty = hostPropertyNamed fixture.Image "PropertyShapes" propertyName

            let length, pairs, storage, nextState =
                invokeEnumAssociates fixture hostProperty.MetadataToken state

            state <- nextState

            pairs |> List.map snd |> shouldEqual expectedSemantics

            // `resultLength = associatesCount * 2` (managedmdimport.cpp:574): the reported length
            // counts INT32s, not records, and the managed caller divides by two to get the record
            // count. Reporting the record count would silently halve every accessor list.
            //
            // Always the short buffer, and deliberately so: the large-result escape hatch needs more
            // than 16 INT32s, i.e. more than *eight* accessors on one member, which no C# construct
            // emits. That combination is therefore unpinned for this arm. It is the same shared
            // plumbing `MetadataImport Enum uses large result for more than sixteen FieldDef tokens`
            // already covers, fed a plain int32 list with no length logic of its own.
            length |> shouldEqual (2 * expectedSemantics.Length)
            storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum reports an event's accessors as method and semantics pairs`` () : unit =
        let fixture = makeFixture ()

        // The Event side of the same CoreCLR branch: `Association` is a HasSemantics coded index
        // whose tag distinguishes Event (0) from Property (1). A handler that assumed every parent
        // was a Property would encode this token to some *property's* coded index and answer that
        // property's rows. Guests reach the same arm through `RuntimeEventInfo`'s constructor, once
        // `Enum` has given them the event's token (`TypeEvents.cs`).
        let hostEvent =
            (System.Reflection.Assembly.Load fixture.Image)
                .GetType("TypesWithMembers", true)
                .GetEvent (
                    "MyEvent",
                    System.Reflection.BindingFlags.DeclaredOnly
                    ||| System.Reflection.BindingFlags.Public
                    ||| System.Reflection.BindingFlags.NonPublic
                    ||| System.Reflection.BindingFlags.Instance
                    ||| System.Reflection.BindingFlags.Static
                )

        let _, pairs, storage, _ =
            invokeEnumAssociates fixture hostEvent.MetadataToken fixture.State

        // A field-like C# event emits exactly an adder and a remover, in that order, and no raiser
        // (only the `raise` accessor of a VB-style custom event produces a Fire row).
        pairs
        |> shouldEqual
            [
                (hostEvent.GetAddMethod true).MetadataToken, semanticsAddOn
                (hostEvent.GetRemoveMethod true).MetadataToken, semanticsRemoveOn
            ]

        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum rejects a MethodDef enumeration with a non-associate parent`` () : unit =
        let fixture = makeFixture ()

        // CoreCLR falls through to the generic `EnumInit`/`EnumNext` path for an mdtMethodDef
        // enumeration whose parent is neither a Property nor an Event, which would mean "the methods
        // of this TypeDef". Nothing in the BCL asks for that — `Associates.AssignAssociates` is the
        // only caller that passes mdtMethodDef at all — so PawPrint says it is unimplemented rather
        // than guessing.
        let ex =
            Assert.Throws (fun () ->
                invokeEnumAssociates fixture (typeDefToken fixture.PropertyShapesType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.ToString ()
        |> shouldContainText "expected Property or Event parent token for associate enumeration"

    [<Test>]
    let ``MetadataImport Enum rejects an associate parent absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Three absent rows per table, one per way the guard can be got wrong. Row 0xFFFFFF dies
        // under almost any guard at all; the first row *past the end* is the one an off-by-one guard
        // would wave through; and row 0 — the nil PropertyDef/EventDef token — is the one a guard
        // written as `row > rowCount` alone would wave through, since `MetadataToken.ofInt` builds a
        // nil handle for it perfectly happily rather than rejecting it the way it rejects a nil
        // ModuleDefinition. Without the row-0 case the lower half of the guard is dead as far as the
        // suite can tell: deleting it leaves every test in this file passing.
        //
        // CoreCLR would answer an empty run for all six rather than failing: `getAssociatesForToken`
        // cannot tell "no such row" from "a real row with no accessors". PawPrint diverges
        // deliberately — every token that legitimately reaches this handler came from
        // `PopulateProperties` or `PopulateEvents`, so an out-of-range one is a PawPrint bug, and
        // answering it with an empty list would hand the guest a silently accessor-less property
        // instead of a loud failure.
        let absentProperty = 0x17000000 ||| (propertyTableRowCount fixture + 1)
        let absentEvent = 0x14000000 ||| (eventTableRowCount fixture + 1)

        for token in
            [
                0x17FFFFFF
                absentProperty
                0x17000000
                0x14FFFFFF
                absentEvent
                0x14000000
            ] do
            let ex =
                Assert.Throws (fun () -> invokeEnumAssociates fixture token fixture.State |> ignore)

            ex.ToString () |> shouldContainText "was not present in"

    /// `MetadataTokenType.Event`, as `MetadataImport.EnumEvents` passes it.
    let private metadataTokenTypeEvent : int32 = 0x14000000

    /// ECMA-335 II.22.28's `Semantics` values an event's accessors carry, besides the two above.
    let private semanticsOther : int32 = 0x0004
    let private semanticsFire : int32 = 0x0020

    let private invokeEnumEvents
        (fixture : MetadataImportFixture)
        (targetType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnum fixture metadataTokenTypeEvent (typeDefToken targetType.TypeDefHandle) state

    /// `GetEventProps` over the loaded assembly named by `assemblyFullName`: the `HRESULT`, the name's
    /// bytes with their terminator, and the raw `Event.EventFlags` column.
    let private invokeGetEventPropsIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (eventToken : int32)
        (state : IlMachineState)
        : EvalStackValue * byte array * int32 * IlMachineState
        =
        let state, metadataImportType, getEventPropsMethod =
            metadataImportMethod fixture state "GetEventProps" 4

        let nameOut, state =
            allocateSlotOut
                fixture
                fixture.BaseClassTypes.IntPtr
                (CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null))
                state

        let attributesOut, state = allocateInt32Out fixture -1 state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getEventPropsMethod
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 eventToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed nameOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed attributesOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        let namePtr =
            match
                IlMachineState.readManagedByref
                    fixture.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed nameOut)
                |> CliType.unwrapPrimitiveLikeDeep
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed ptr) -> ptr
            | other -> failwith $"expected a managed pointer written to the name out param, got %O{other}"

        returnValue,
        readNameBufferIncludingTerminator state namePtr,
        readInt32Out fixture.BaseClassTypes state attributesOut,
        state

    let private invokeGetEventProps
        (fixture : MetadataImportFixture)
        (eventToken : int32)
        (state : IlMachineState)
        : EvalStackValue * byte array * int32 * IlMachineState
        =
        invokeGetEventPropsIn fixture fixture.Assembly.Name.FullName eventToken state

    /// A type's own events as the host CLR lists them. `DeclaredOnly` with every visibility and
    /// staticness is the Event run itself, provided no two of the type's events share a name, since
    /// `RuntimeType.PopulateEvents` drops a later event of a name it has seen.
    let private hostDeclaredEvents (hostType : System.Type) : System.Reflection.EventInfo array =
        hostType.GetEvents (
            System.Reflection.BindingFlags.DeclaredOnly
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Instance
            ||| System.Reflection.BindingFlags.Static
        )

    let private hostEventTokens (image : byte array) (typeName : string) : int32 list =
        (System.Reflection.Assembly.Load image).GetType (typeName, true)
        |> hostDeclaredEvents
        |> Array.map (fun e -> e.MetadataToken)
        |> List.ofArray

    let private utf8WithTerminator (name : string) : byte array =
        Array.append (System.Text.Encoding.UTF8.GetBytes name) [| 0uy |]

    /// Checks one event's three answers, read from the loaded assembly named by `assemblyFullName`,
    /// against the host's `EventInfo` for the same row: `GetEventProps`' name and flags, `GetName`'s
    /// name, and the associates' add, remove, raise and other methods, the others in order.
    let private assertEventAgreesWithHost
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (hostEvent : System.Reflection.EventInfo)
        (state : IlMachineState)
        : IlMachineState
        =
        let returnValue, nameBytes, flags, state =
            invokeGetEventPropsIn fixture assemblyFullName hostEvent.MetadataToken state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        nameBytes |> shouldEqual (utf8WithTerminator hostEvent.Name)
        flags |> shouldEqual (int hostEvent.Attributes)

        let returnValue, nameBytes, state =
            invokeGetNameIn fixture assemblyFullName hostEvent.MetadataToken state

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        nameBytes |> shouldEqual (utf8WithTerminator hostEvent.Name)

        let _, pairs, _, state =
            invokeEnumAssociatesIn fixture assemblyFullName hostEvent.MetadataToken state

        pairs
        |> List.filter (fun (_, semantics) ->
            semantics <> semanticsAddOn
            && semantics <> semanticsRemoveOn
            && semantics <> semanticsFire
            && semantics <> semanticsOther
        )
        |> shouldEqual []

        let withSemantics (semantics : int32) : int32 list =
            pairs |> List.filter (fun (_, s) -> s = semantics) |> List.map fst

        let tokenOf (method : System.Reflection.MethodInfo) : int32 list =
            if isNull method then [] else [ method.MetadataToken ]

        withSemantics semanticsAddOn
        |> shouldEqual (tokenOf (hostEvent.GetAddMethod true))

        withSemantics semanticsRemoveOn
        |> shouldEqual (tokenOf (hostEvent.GetRemoveMethod true))

        withSemantics semanticsFire
        |> shouldEqual (tokenOf (hostEvent.GetRaiseMethod true))

        withSemantics semanticsOther
        |> shouldEqual (
            hostEvent.GetOtherMethods true
            |> Array.map (fun m -> m.MetadataToken)
            |> List.ofArray
        )

        state

    /// `image` read by PawPrint and added to the fixture's state, as the fixture adds its own.
    let private withImage (fixture : MetadataImportFixture) (image : byte array) : DumpedAssembly * IlMachineState =
        use stream = new MemoryStream (image)

        let assembly =
            global.WoofWare.PawPrint.AssemblyApi.read fixture.LoggerFactory None stream

        assembly, fixture.State.WithLoadedAssembly assembly

    [<Test>]
    let ``MetadataImport Enum returns a type's Event tokens in declaration order`` () : unit =
        let fixture = makeFixture ()
        let eventShapes = requiredTopLevelType fixture.Assembly "" "EventShapes"

        let length, tokens, storage, _ = invokeEnumEvents fixture eventShapes fixture.State

        // Nothing is filtered by visibility, staticness or custom accessors, and order is
        // guest-observable because `PopulateEvents` appends in the order it receives.
        length |> shouldEqual 5
        storage |> shouldEqual EnumResultStorage.ShortResult
        tokens |> shouldEqual (hostEventTokens fixture.Image "EventShapes")

        (System.Reflection.Assembly.Load fixture.Image).GetType ("EventShapes", true)
        |> hostDeclaredEvents
        |> Array.map (fun e -> e.Name)
        |> List.ofArray
        |> shouldEqual [ "Public" ; "Private" ; "Static" ; "Protected" ; "Custom" ]

    [<Test>]
    let ``MetadataImport Enum returns only a type's own Event tokens`` () : unit =
        let fixture = makeFixture ()
        let derivedType = requiredTopLevelType fixture.Assembly "" "EventDerived"
        let baseType = requiredTopLevelType fixture.Assembly "" "EventBase"

        let _, derivedTokens, _, state = invokeEnumEvents fixture derivedType fixture.State
        let _, baseTokens, _, _ = invokeEnumEvents fixture baseType state

        // `PopulateEvents` walks the base chain itself, so an Enum that included the base's events
        // would report each of them twice.
        baseTokens |> shouldEqual (hostEventTokens fixture.Image "EventBase")
        baseTokens.Length |> shouldEqual 1
        derivedTokens |> shouldEqual (hostEventTokens fixture.Image "EventDerived")
        derivedTokens.Length |> shouldEqual 1

        derivedTokens
        |> List.filter (fun token -> List.contains token baseTokens)
        |> shouldEqual []

    [<Test>]
    let ``MetadataImport Enum returns no Event tokens for a type with only fields`` () : unit =
        let fixture = makeFixture ()

        // `MetadataFields` has fields and no events, so this rules out an arm that enumerated the
        // wrong table, which an empty type could not.
        let length, tokens, storage, _ =
            invokeEnumEvents fixture fixture.TargetType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []
        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum returns no Event tokens for an empty type`` () : unit =
        let fixture = makeFixture ()

        // A type with no EventMap row at all.
        let length, tokens, _, _ = invokeEnumEvents fixture fixture.EmptyType fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []

    [<Test>]
    let ``MetadataImport Enum uses the large result for more than sixteen Event tokens`` () : unit =
        let fixture = makeFixture ()
        let seventeen = requiredTopLevelType fixture.Assembly "" "SeventeenEvents"

        let length, tokens, storage, _ = invokeEnumEvents fixture seventeen fixture.State

        length |> shouldEqual 17
        storage |> shouldEqual EnumResultStorage.LongResult
        tokens |> shouldEqual (hostEventTokens fixture.Image "SeventeenEvents")

    [<Test>]
    let ``MetadataImport Enum returns an interface's Event tokens`` () : unit =
        let fixture = makeFixture ()
        let iface = requiredTopLevelType fixture.Assembly "" "IEventInterface"

        let length, tokens, _, _ = invokeEnumEvents fixture iface fixture.State

        length |> shouldEqual 1
        tokens |> shouldEqual (hostEventTokens fixture.Image "IEventInterface")

    [<Test>]
    let ``MetadataImport GetEventProps, GetName and the associates agree with the host runtime for every event``
        ()
        : unit
        =
        let fixture = makeFixture ()
        let mutable state = fixture.State
        let mutable seen = 0

        for hostType in (System.Reflection.Assembly.Load fixture.Image).GetTypes () do
            for hostEvent in hostDeclaredEvents hostType do
                state <- assertEventAgreesWithHost fixture fixture.Assembly.Name.FullName hostEvent state
                seen <- seen + 1

        // `MyEvent`, the five shapes, the base and derived events, seventeen, and the interface's.
        seen |> shouldEqual 26

    [<Test>]
    let ``MetadataImport Enum rejects a non-TypeDef parent for event enumeration`` () : unit =
        let fixture = makeFixture ()

        let exn =
            Assert.Throws (fun () ->
                invokeEnum fixture metadataTokenTypeEvent (fieldDefToken fixture.InstanceField.Handle) fixture.State
                |> ignore
            )

        exn.ToString ()
        |> shouldContainText "expected TypeDef parent token for event enumeration"

    [<Test>]
    let ``MetadataImport Enum rejects an event enumeration whose TypeDef parent is absent from the assembly``
        ()
        : unit
        =
        let fixture = makeFixture ()

        let typeDefRows =
            MetadataReaderExtensions.GetTableRowCount (
                fixture.Assembly.PeReader.GetMetadataReader (),
                TableIndex.TypeDef
            )

        // Far outside the table, the first row past its end, and row 0, the nil TypeDef: each names
        // no TypeDef, and each must be refused by name rather than reach the reader as
        // `BadImageFormatException: Read out of bounds`.
        for token in [ 0x02FFFFFF ; 0x02000000 ||| (typeDefRows + 1) ; 0x02000000 ] do
            let exn =
                Assert.Throws (fun () -> invokeEnum fixture metadataTokenTypeEvent token fixture.State |> ignore)

            exn.ToString () |> shouldContainText "was not present in"
            exn.ToString () |> shouldContainText $"0x%08x{token}"

    [<Test>]
    let ``MetadataImport GetEventProps rejects a token that is not an Event`` () : unit =
        let fixture = makeFixture ()

        let propertyHandle =
            firstPropertyOfType fixture.Assembly fixture.PropertyShapesType.TypeDefHandle

        let ex =
            Assert.Throws (fun () ->
                invokeGetEventProps fixture (propertyToken propertyHandle) fixture.State
                |> ignore
            )

        ex.Message |> shouldContainText "expected Event token"

    [<Test>]
    let ``MetadataImport GetEventProps and GetName reject an Event token absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Far outside the table, the first row past its end (which an off-by-one guard waves
        // through), and row 0 (which a guard of `row > rowCount` alone waves through). CoreCLR's
        // FCall would answer a failing HRESULT, which the managed wrapper turns into a
        // `BadImageFormatException`; but every token a guest passes was minted by `Enum` from this
        // image, so an absent one is a PawPrint bug, refused by name.
        for token in [ 0x14FFFFFF ; 0x14000000 ||| (eventTableRowCount fixture + 1) ; 0x14000000 ] do
            let ex =
                Assert.Throws (fun () -> invokeGetEventProps fixture token fixture.State |> ignore)

            ex.Message |> shouldContainText "was not present in"
            ex.Message |> shouldContainText $"0x%08x{token}"

            let ex =
                Assert.Throws (fun () -> invokeGetName fixture token fixture.State |> ignore)

            ex.Message |> shouldContainText "was not present in"
            ex.Message |> shouldContainText $"0x%08x{token}"

    [<Test>]
    let ``MetadataImport Enum and GetEventProps read a fabricated image's events, both of one name included``
        ()
        : unit
        =
        let fixture = makeFixture ()

        let assembly, state = withImage fixture (TestFabricatedEventAccessors.fabricate ())

        let fabEvents = requiredTopLevelType assembly "" "FabEvents"
        let name = assembly.Name.FullName

        let length, tokens, storage, state =
            invokeEnumIn fixture name metadataTokenTypeEvent (typeDefToken fabEvents.TypeDefHandle) state

        // Both `Dup` rows, as `EnumInit` gives the whole EventMap run (read from the source, not
        // measured: `PopulateEvents` drops the second by name whatever this returns, so no guest can
        // tell the two answers apart).
        length |> shouldEqual 25
        storage |> shouldEqual EnumResultStorage.LongResult

        tokens |> shouldEqual (List.init 25 (fun i -> List.head tokens + i))

        let mutable state = state

        let props =
            tokens
            |> List.map (fun token ->
                let _, nameBytes, flags, nextState = invokeGetEventPropsIn fixture name token state
                state <- nextState
                System.Text.Encoding.UTF8.GetString (nameBytes, 0, nameBytes.Length - 1), flags
            )

        props
        |> shouldEqual (
            [ "Ev", 0x0600 ; "Dup", 0 ; "Dup", 0 ; "Many", 0 ; "Flagged", 0xFFFF ]
            @ List.init 20 (fun i -> $"F%d{i}", 0)
        )

    [<Test>]
    let ``MetadataImport Enum, GetEventProps and GetName agree with the host runtime for every CoreLib type``
        ()
        : unit
        =
        let fixture = makeFixture ()
        let corelib = fixture.BaseClassTypes.Corelib
        let name = corelib.Name.FullName

        let hostTypes = typeof<obj>.Assembly.GetTypes ()

        // Every TypeDef but `<Module>`, which the host does not return and which is asked below.
        let typeDefRows =
            MetadataReaderExtensions.GetTableRowCount (corelib.PeReader.GetMetadataReader (), TableIndex.TypeDef)

        hostTypes.Length |> shouldEqual (typeDefRows - 1)

        let _, moduleEvents, _, state =
            invokeEnumIn fixture name metadataTokenTypeEvent 0x02000001 fixture.State

        moduleEvents |> shouldEqual []

        let mutable state = state
        let mutable typesWithEvents = 0
        let mutable events = 0
        let enumerated = System.Collections.Generic.Dictionary<int32, int32 list> ()
        enumerated.[0x02000001] <- moduleEvents

        for hostType in hostTypes do
            let hostEvents = hostDeclaredEvents hostType

            let _, tokens, _, nextState =
                invokeEnumIn fixture name metadataTokenTypeEvent hostType.MetadataToken state

            state <- nextState
            enumerated.[hostType.MetadataToken] <- tokens

            tokens
            |> shouldEqual (hostEvents |> Array.map (fun e -> e.MetadataToken) |> List.ofArray)

            if not tokens.IsEmpty then
                typesWithEvents <- typesWithEvents + 1

            for hostEvent in hostEvents do
                state <- assertEventAgreesWithHost fixture name hostEvent state
                events <- events + 1

        // So that the sweep is not vacuous: some types have events, and some more than one.
        typesWithEvents |> shouldBeGreaterThan 5
        events |> shouldBeGreaterThan typesWithEvents

        // Domain's parse of each type's events, which IlDump reads, holds the same rows in the same
        // order as reflection's enumeration.
        enumerated.Count |> shouldEqual typeDefRows

        for KeyValue (handle, typeInfo) in corelib.TypeDefs do
            typeInfo.Events
            |> Seq.map (fun e -> eventToken e.Handle)
            |> List.ofSeq
            |> shouldEqual enumerated.[typeDefToken handle]

    /// One event of a drawn image: its flags, which of add, remove and raise it has, and how many other
    /// methods.
    type private DrawnEvent =
        {
            Flags : uint16
            Add : bool
            Remove : bool
            Raise : bool
            Others : int
        }

    /// The shapes the event property must be seen to reach.
    [<RequireQualifiedAccess>]
    type private DrawnEventCoverage =
        | RaiseMethod
        | OtherMethods
        | NoAccessor
        | FlagOutsideSpecialNames
        | Bit15
        | MoreThanSixteenEvents
        | NoEventsBetweenEvents
        | LastTypeHasEvents
        | AtLeast25SemanticsRows

    let private drawnEventGen : Gen<DrawnEvent> =
        gen {
            let! flags =
                Gen.frequency
                    [
                        2, Gen.constant 0us
                        1, Gen.constant 0x0600us
                        3, Gen.choose (0, 0xFFFF) |> Gen.map uint16
                    ]

            let! add = Gen.elements [ true ; false ]
            let! remove = Gen.elements [ true ; false ]
            let! raise = Gen.elements [ true ; false ]
            let! others = Gen.frequency [ 3, Gen.constant 0 ; 2, Gen.choose (1, 4) ]

            return
                {
                    Flags = flags
                    Add = add
                    Remove = remove
                    Raise = raise
                    Others = others
                }
        }

    /// One to six types, each with no events or up to `maxPerType`, where `maxPerType` is itself drawn so
    /// that some images have a type of more than sixteen events.
    let private drawnImageGen : Gen<DrawnEvent list list> =
        gen {
            let! maxPerType = Gen.elements [ 3 ; 8 ; 24 ]
            let! typeCount = Gen.choose (1, 6)

            let typeGen =
                Gen.frequency
                    [
                        1, Gen.constant []
                        3,
                        Gen.choose (1, maxPerType)
                        |> Gen.bind (fun n -> Gen.listOfLength n drawnEventGen)
                    ]

            return! Gen.listOfLength typeCount typeGen
        }

    /// An image of one interface `T<i>` for each drawn type, each drawn event `E<j>` of type `Action` with
    /// abstract accessors, written by `PersistedAssemblyBuilder`.
    let private writeDrawnImage (types : DrawnEvent list list) : byte array =
        let builder =
            System.Reflection.Emit.PersistedAssemblyBuilder (
                System.Reflection.AssemblyName "DrawnEvents",
                typeof<obj>.Assembly
            )

        let modul = builder.DefineDynamicModule "DrawnEvents"

        types
        |> List.iteri (fun typeIndex events ->
            let t =
                modul.DefineType (
                    $"T%d{typeIndex}",
                    System.Reflection.TypeAttributes.Public
                    ||| System.Reflection.TypeAttributes.Interface
                    ||| System.Reflection.TypeAttributes.Abstract
                )

            let accessor (name : string) : System.Reflection.Emit.MethodBuilder =
                t.DefineMethod (
                    name,
                    System.Reflection.MethodAttributes.Public
                    ||| System.Reflection.MethodAttributes.Abstract
                    ||| System.Reflection.MethodAttributes.Virtual
                    ||| System.Reflection.MethodAttributes.HideBySig
                    ||| System.Reflection.MethodAttributes.NewSlot,
                    typeof<System.Void>,
                    [| typeof<System.Action> |]
                )

            events
            |> List.iteri (fun eventIndex drawn ->
                let e =
                    t.DefineEvent (
                        $"E%d{eventIndex}",
                        enum<System.Reflection.EventAttributes> (int drawn.Flags),
                        typeof<System.Action>
                    )

                if drawn.Add then
                    e.SetAddOnMethod (accessor $"add_E%d{eventIndex}")

                if drawn.Remove then
                    e.SetRemoveOnMethod (accessor $"remove_E%d{eventIndex}")

                if drawn.Raise then
                    e.SetRaiseMethod (accessor $"raise_E%d{eventIndex}")

                for other in 0 .. drawn.Others - 1 do
                    e.AddOtherMethod (accessor $"other%d{other}_E%d{eventIndex}")
            )

            t.CreateType () |> ignore<System.Type>
        )

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    [<Test>]
    let ``MetadataImport's event answers agree with the host runtime over drawn images`` () : unit =
        let fixture = makeFixture ()

        let property (cover : DrawnEventCoverage -> unit) (types : DrawnEvent list list) : unit =
            let image = writeDrawnImage types
            let assembly, state = withImage fixture image
            let name = assembly.Name.FullName

            let semanticsRows =
                MetadataReaderExtensions.GetTableRowCount (
                    assembly.PeReader.GetMetadataReader (),
                    TableIndex.MethodSemantics
                )

            if semanticsRows >= 25 then
                cover DrawnEventCoverage.AtLeast25SemanticsRows

            for drawn in List.concat types do
                if drawn.Raise then
                    cover DrawnEventCoverage.RaiseMethod

                if drawn.Others > 0 then
                    cover DrawnEventCoverage.OtherMethods

                if not drawn.Add && not drawn.Remove && not drawn.Raise && drawn.Others = 0 then
                    cover DrawnEventCoverage.NoAccessor

                if drawn.Flags &&& ~~~0x0600us <> 0us then
                    cover DrawnEventCoverage.FlagOutsideSpecialNames

                if drawn.Flags &&& 0x8000us <> 0us then
                    cover DrawnEventCoverage.Bit15

            if types |> List.exists (fun events -> events.Length > 16) then
                cover DrawnEventCoverage.MoreThanSixteenEvents

            let hasEvents = types |> List.map (fun events -> not events.IsEmpty) |> Array.ofList

            if
                hasEvents
                |> Array.indexed
                |> Array.exists (fun (i, has) ->
                    not has
                    && Array.exists id hasEvents.[.. i - 1]
                    && Array.exists id hasEvents.[i + 1 ..]
                )
            then
                cover DrawnEventCoverage.NoEventsBetweenEvents

            if Array.last hasEvents then
                cover DrawnEventCoverage.LastTypeHasEvents

            let context =
                System.Runtime.Loader.AssemblyLoadContext ("DrawnEvents", isCollectible = true)

            try
                let hostAssembly = context.LoadFromStream (new MemoryStream (image))
                let mutable state = state

                types
                |> List.iteri (fun typeIndex drawnEvents ->
                    let hostType = hostAssembly.GetType ($"T%d{typeIndex}", true)
                    let hostEvents = hostDeclaredEvents hostType

                    hostEvents
                    |> Array.map (fun e -> e.Name, int e.Attributes)
                    |> List.ofArray
                    |> shouldEqual (drawnEvents |> List.mapi (fun i drawn -> $"E%d{i}", int drawn.Flags))

                    let _, tokens, _, nextState =
                        invokeEnumIn fixture name metadataTokenTypeEvent hostType.MetadataToken state

                    state <- nextState

                    tokens
                    |> shouldEqual (hostEvents |> Array.map (fun e -> e.MetadataToken) |> List.ofArray)

                    for hostEvent in hostEvents do
                        state <- assertEventAgreesWithHost fixture name hostEvent state
                )
            finally
                context.Unload ()

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 500) (Arb.fromGen drawnImageGen) property

        for label in
            [
                DrawnEventCoverage.RaiseMethod
                DrawnEventCoverage.OtherMethods
                DrawnEventCoverage.NoAccessor
                DrawnEventCoverage.FlagOutsideSpecialNames
                DrawnEventCoverage.Bit15
                DrawnEventCoverage.MoreThanSixteenEvents
                DrawnEventCoverage.NoEventsBetweenEvents
                DrawnEventCoverage.LastTypeHasEvents
                DrawnEventCoverage.AtLeast25SemanticsRows
            ] do
            coverage.Count label |> shouldBeGreaterThan 15

    /// The shapes `MetadataImport.GetClassLayout` tells apart. Each type has a distinct Pack and
    /// Size; C# writes a ClassLayout row only for a type naming `Pack` or `Size`, or for an empty
    /// struct (Size 1), whatever its `LayoutKind`.
    let private classLayoutSource =
        """
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)]
public struct SequentialStruct { public int A; public long B; }

[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct SequentialPacked { public byte A; public int B; }

[StructLayout(LayoutKind.Sequential, Size = 24, CharSet = CharSet.Unicode)]
public struct SequentialSized { public int A; }

[StructLayout(LayoutKind.Explicit, Pack = 1, Size = 13)]
public struct ExplicitStruct { [FieldOffset(0)] public int A; [FieldOffset(5)] public long B; }

[StructLayout(LayoutKind.Explicit)]
public struct ExplicitUnsized { [FieldOffset(0)] public int A; }

[StructLayout(LayoutKind.Auto, Pack = 8, Size = 32)]
public struct AutoStruct { public int A; public string B; }

public struct EmptyStruct { }

public class PlainClass { public int P; }

[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 40)]
public class SequentialClass { public int A; }

[StructLayout(LayoutKind.Explicit, Size = 48)]
public class ExplicitClass { [FieldOffset(8)] public object O; [FieldOffset(0)] public int I; }

[StructLayout(LayoutKind.Sequential, Pack = 16, Size = 56)]
public struct Generic<T> { public T Value; }

public class Outer
{
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 7)]
    public struct Nested { public byte A; }
}

public interface IThing { }

public enum Colour { Red, Green }

public delegate void Callback();

public unsafe class FunctionPointers { public delegate*<void> F; }
"""

    /// What `MetadataImport.GetClassLayout` wrote: its HRESULT and its two out-parameters.
    type private ClassLayoutAnswer =
        {
            ReturnValue : EvalStackValue
            PackSize : int32
            ClassSize : int32
        }

    /// What each out-parameter holds before the call, so that a handler which leaves one unwritten
    /// is seen to: CoreCLR writes both, 0 when the type has no ClassLayout row.
    let private classLayoutSentinel : int32 = 0x5EED5EED

    let private invokeGetClassLayoutIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (typeToken : int32)
        (state : IlMachineState)
        : ClassLayoutAnswer * IlMachineState
        =
        let state, metadataImportType, method =
            metadataImportMethod fixture state "GetClassLayout" 4

        let packOut, state = allocateInt32Out fixture classLayoutSentinel state
        let sizeOut, state = allocateInt32Out fixture classLayoutSentinel state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                method
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 typeToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed packOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed sizeOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        {
            ReturnValue = returnValue
            PackSize = readInt32Out fixture.BaseClassTypes state packOut
            ClassSize = readInt32Out fixture.BaseClassTypes state sizeOut
        },
        state

    let private expectedClassLayoutAnswer (packSize : int32) (classSize : int32) : ClassLayoutAnswer =
        {
            ReturnValue = EvalStackValue.Int32 (Int32Source.Verbatim 0)
            PackSize = packSize
            ClassSize = classSize
        }

    /// For every type of `hostAssembly` whose `StructLayoutAttribute` host reflection builds (its
    /// only reader of this InternalCall), checks PawPrint's `GetClassLayout` against that
    /// attribute's `Pack` and `Size`. Returns how many types were compared, and how many of those
    /// had a non-zero Pack or Size.
    let private assertClassLayoutsAgreeWithHost
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (hostTypes : System.Type seq)
        (state : IlMachineState)
        : int * int * IlMachineState
        =
        let mutable state = state
        let mutable compared = 0
        let mutable nonZero = 0

        for hostType in hostTypes do
            match hostType.StructLayoutAttribute with
            | null -> ()
            | layout ->
                let answer, nextState =
                    invokeGetClassLayoutIn fixture assemblyFullName hostType.MetadataToken state

                state <- nextState

                if answer <> expectedClassLayoutAnswer layout.Pack layout.Size then
                    failwith
                        $"GetClassLayout(%s{hostType.FullName}): expected Pack %d{layout.Pack} and Size %d{layout.Size}, got %O{answer}"

                compared <- compared + 1

                if layout.Pack <> 0 || layout.Size <> 0 then
                    nonZero <- nonZero + 1

        compared, nonZero, state

    [<Test>]
    let ``MetadataImport GetClassLayout reports each type's ClassLayout row, or zeros without one`` () : unit =
        let fixture = makeFixture ()

        let image =
            Roslyn.compileAssembly
                "ClassLayoutTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ classLayoutSource ]

        let assembly, state = withImage fixture image
        let name = assembly.Name.FullName

        let ask (namespaceName : string) (typeName : string) : ClassLayoutAnswer =
            let typeInfo = requiredTopLevelType assembly namespaceName typeName

            invokeGetClassLayoutIn fixture name (typeDefToken typeInfo.TypeDefHandle) state
            |> fst

        ask "" "SequentialStruct" |> shouldEqual (expectedClassLayoutAnswer 0 0)
        ask "" "SequentialPacked" |> shouldEqual (expectedClassLayoutAnswer 2 0)
        ask "" "SequentialSized" |> shouldEqual (expectedClassLayoutAnswer 0 24)
        ask "" "ExplicitStruct" |> shouldEqual (expectedClassLayoutAnswer 1 13)
        ask "" "ExplicitUnsized" |> shouldEqual (expectedClassLayoutAnswer 0 0)
        ask "" "AutoStruct" |> shouldEqual (expectedClassLayoutAnswer 8 32)
        ask "" "EmptyStruct" |> shouldEqual (expectedClassLayoutAnswer 0 1)
        ask "" "PlainClass" |> shouldEqual (expectedClassLayoutAnswer 0 0)
        ask "" "SequentialClass" |> shouldEqual (expectedClassLayoutAnswer 4 40)
        ask "" "ExplicitClass" |> shouldEqual (expectedClassLayoutAnswer 0 48)
        ask "" "Generic`1" |> shouldEqual (expectedClassLayoutAnswer 16 56)

        // `<Module>`, which reflection never asks about, has no row.
        invokeGetClassLayoutIn fixture name 0x02000001 state
        |> fst
        |> shouldEqual (expectedClassLayoutAnswer 0 0)

    [<Test>]
    let ``MetadataImport GetClassLayout agrees with the host runtime for every type of an image`` () : unit =
        let fixture = makeFixture ()

        let image =
            Roslyn.compileAssembly
                "ClassLayoutTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ classLayoutSource ]

        let assembly, state = withImage fixture image

        let context =
            System.Runtime.Loader.AssemblyLoadContext ("ClassLayouts", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (image))

            let compared, nonZero, _ =
                assertClassLayoutsAgreeWithHost fixture assembly.Name.FullName (hostAssembly.GetTypes ()) state

            // Every type but `IThing`, whose attribute CoreLib never builds.
            compared |> shouldEqual (hostAssembly.GetTypes().Length - 1)
            // SequentialPacked, SequentialSized, ExplicitStruct, AutoStruct, EmptyStruct,
            // SequentialClass, ExplicitClass, Generic`1 and Outer+Nested.
            nonZero |> shouldEqual 9
        finally
            context.Unload ()

    [<Test>]
    let ``MetadataImport GetClassLayout agrees with the host runtime for every CoreLib type`` () : unit =
        let fixture = makeFixture ()
        let corelib = fixture.BaseClassTypes.Corelib
        let hostTypes = typeof<obj>.Assembly.GetTypes ()

        let typeDefRows =
            MetadataReaderExtensions.GetTableRowCount (corelib.PeReader.GetMetadataReader (), TableIndex.TypeDef)

        // Every TypeDef but `<Module>`.
        hostTypes.Length |> shouldEqual (typeDefRows - 1)

        let compared, nonZero, _ =
            assertClassLayoutsAgreeWithHost fixture corelib.Name.FullName hostTypes fixture.State

        // The sweep reaches most types, and both answers occur often.
        compared |> shouldBeGreaterThan 2000
        nonZero |> shouldBeGreaterThan 50
        compared - nonZero |> shouldBeGreaterThan 1000

    [<Test>]
    let ``MetadataImport GetClassLayout reports no row for the nil TypeDef token of a function pointer type``
        ()
        : unit
        =
        let fixture = makeFixture ()

        let image =
            Roslyn.compileAssembly
                "ClassLayoutTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ classLayoutSource ]

        let assembly, state = withImage fixture image

        let context =
            System.Runtime.Loader.AssemblyLoadContext ("ClassLayoutsFunctionPointer", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (image))

            let functionPointer =
                (hostAssembly.GetType ("FunctionPointers", true)).GetField("F").FieldType

            // A function pointer type gets past `GetStructLayoutCustomAttribute`'s early returns, and
            // its `MetadataToken` is the nil TypeDef token.
            functionPointer.IsFunctionPointer |> shouldEqual true
            functionPointer.MetadataToken |> shouldEqual 0x02000000

            let layout = functionPointer.StructLayoutAttribute
            let expected = expectedClassLayoutAnswer layout.Pack layout.Size
            expected |> shouldEqual (expectedClassLayoutAnswer 0 0)

            // Whichever module it is asked in, the nil token has no ClassLayout row.
            invokeGetClassLayoutIn fixture assembly.Name.FullName 0x02000000 state
            |> fst
            |> shouldEqual expected

            invokeGetClassLayoutIn fixture fixture.BaseClassTypes.Corelib.Name.FullName 0x02000000 state
            |> fst
            |> shouldEqual expected
        finally
            context.Unload ()

    [<Test>]
    let ``MetadataImport GetClassLayout rejects a type token that is not a TypeDef of the assembly`` () : unit =
        // CoreCLR searches the ClassLayout table for the token's row number alone, so another
        // table's token, or a row past the TypeDef table's end, would be answered from whichever
        // row (or none) the number matches. The only managed caller passes a `RuntimeType`'s own
        // `MetadataToken`, so either is a token PawPrint should never have minted. (The nil
        // TypeDef token is one it does mint, for a function pointer type.)
        let fixture = makeFixture ()
        let corelib = fixture.BaseClassTypes.Corelib
        let name = corelib.Name.FullName

        let typeDefRows =
            MetadataReaderExtensions.GetTableRowCount (corelib.PeReader.GetMetadataReader (), TableIndex.TypeDef)

        for token in [ 0x06000001 ; 0x04000001 ; 0x02000000 ||| (typeDefRows + 1) ] do
            let ex =
                Assert.Catch (fun () -> invokeGetClassLayoutIn fixture name token fixture.State |> ignore)

            ex.Message |> shouldContainText "MetadataImport.GetClassLayout"

    /// The layout and kind of a drawn type.
    [<RequireQualifiedAccess>]
    type private DrawnClassLayoutKind =
        | AutoClass
        | SequentialClass
        | ExplicitClass
        | AutoStruct
        | SequentialStruct
        | ExplicitStruct

    /// A drawn type, with its ClassLayout row's PackingSize and ClassSize if it has one.
    type private DrawnClassLayoutType =
        {
            Kind : DrawnClassLayoutKind
            Row : (uint16 * uint32) option
        }

    [<RequireQualifiedAccess>]
    type private DrawnClassLayoutCoverage =
        | NoRow
        | ZeroRow
        | PackOnly
        | SizeOnly
        | PackAndSize
        | PackNotAPowerOfTwo
        | PackAboveAByte
        | SizeAboveAPage
        | ValueType
        | ReferenceType
        | ExplicitLayout
        | AutoLayout

    let private drawnClassLayoutTypeGen : Gen<DrawnClassLayoutType> =
        gen {
            let! kind =
                Gen.elements
                    [
                        DrawnClassLayoutKind.AutoClass
                        DrawnClassLayoutKind.SequentialClass
                        DrawnClassLayoutKind.ExplicitClass
                        DrawnClassLayoutKind.AutoStruct
                        DrawnClassLayoutKind.SequentialStruct
                        DrawnClassLayoutKind.ExplicitStruct
                    ]

            // The host oracle must load each type. CoreCLR refuses a sequential or explicit type
            // whose Pack is neither 0 nor a power of two up to 128 (`BFA_BAD_PACKING_SIZE`,
            // methodtablebuilder.cpp:12880), but reads no Pack for an auto-layout type, which loads
            // with any. Only a value type's instance size is ClassSize, so an auto class takes any
            // ClassSize that `System.Reflection.Metadata` reads (it refuses one above
            // `Int32.MaxValue`, and so does PawPrint's reader).
            let isAuto, isValueType =
                match kind with
                | DrawnClassLayoutKind.AutoClass -> true, false
                | DrawnClassLayoutKind.AutoStruct -> true, true
                | DrawnClassLayoutKind.SequentialClass
                | DrawnClassLayoutKind.ExplicitClass -> false, false
                | DrawnClassLayoutKind.SequentialStruct
                | DrawnClassLayoutKind.ExplicitStruct -> false, true

            let packGen =
                Gen.frequency
                    [
                        yield 1, Gen.constant 0us
                        yield 2, Gen.elements [ 1us ; 2us ; 4us ; 8us ; 16us ; 32us ; 64us ; 128us ]
                        if isAuto then
                            yield 2, Gen.choose (0, int System.UInt16.MaxValue) |> Gen.map uint16
                    ]

            let sizeGen =
                Gen.frequency
                    [
                        yield 1, Gen.constant 0u
                        yield 3, Gen.choose (1, 4096) |> Gen.map uint32
                        if not isValueType then
                            yield 2, Gen.choose (4097, System.Int32.MaxValue) |> Gen.map uint32
                    ]

            let rowGen =
                Gen.frequency
                    [
                        1, Gen.constant None
                        3, Gen.map2 (fun pack size -> Some (pack, size)) packGen sizeGen
                    ]

            let! row = rowGen

            return
                {
                    Kind = kind
                    Row = row
                }
        }

    /// An image declaring `N.T<i>` for each drawn type, each with one `int32` field (at offset 0 in
    /// an explicit type), and the drawn ClassLayout rows. Hand-written, because a C# compiler writes
    /// only a power-of-two Pack.
    let private writeDrawnClassLayoutImage (types : DrawnClassLayoutType list) : byte array =
        let builder = MetadataBuilder ()

        let signature =
            let blob = BlobBuilder ()
            BlobEncoder(blob).Field().Type().Int32 ()
            builder.GetOrAddBlob blob

        builder.AddModule (
            0,
            builder.GetOrAddString "DrawnClassLayouts.dll",
            builder.GetOrAddGuid (System.Guid "5eed5eed-0000-0000-0000-000000000001"),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        builder.AddAssembly (
            builder.GetOrAddString "DrawnClassLayouts",
            System.Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<System.Reflection.AssemblyFlags> 0,
            System.Reflection.AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let systemRuntime : EntityHandle =
            builder.AddAssemblyReference (
                builder.GetOrAddString "System.Runtime",
                System.Version (8, 0, 0, 0),
                StringHandle (),
                builder.GetOrAddBlob [| 0xb0uy ; 0x3fuy ; 0x5fuy ; 0x7fuy ; 0x11uy ; 0xd5uy ; 0x0auy ; 0x3auy |],
                enum<System.Reflection.AssemblyFlags> 0,
                BlobHandle ()
            )
            |> AssemblyReferenceHandle.op_Implicit

        let objectRef : EntityHandle =
            builder.AddTypeReference (systemRuntime, builder.GetOrAddString "System", builder.GetOrAddString "Object")
            |> TypeReferenceHandle.op_Implicit

        let valueTypeRef : EntityHandle =
            builder.AddTypeReference (
                systemRuntime,
                builder.GetOrAddString "System",
                builder.GetOrAddString "ValueType"
            )
            |> TypeReferenceHandle.op_Implicit

        builder.AddTypeDefinition (
            enum<System.Reflection.TypeAttributes> 0,
            StringHandle (),
            builder.GetOrAddString "<Module>",
            EntityHandle (),
            MetadataTokens.FieldDefinitionHandle 1,
            MetadataTokens.MethodDefinitionHandle 1
        )
        |> ignore<TypeDefinitionHandle>

        types
        |> List.iteri (fun typeIndex drawn ->
            let layout, isValueType =
                match drawn.Kind with
                | DrawnClassLayoutKind.AutoClass -> System.Reflection.TypeAttributes.AutoLayout, false
                | DrawnClassLayoutKind.SequentialClass -> System.Reflection.TypeAttributes.SequentialLayout, false
                | DrawnClassLayoutKind.ExplicitClass -> System.Reflection.TypeAttributes.ExplicitLayout, false
                | DrawnClassLayoutKind.AutoStruct -> System.Reflection.TypeAttributes.AutoLayout, true
                | DrawnClassLayoutKind.SequentialStruct -> System.Reflection.TypeAttributes.SequentialLayout, true
                | DrawnClassLayoutKind.ExplicitStruct -> System.Reflection.TypeAttributes.ExplicitLayout, true

            let attributes, baseType =
                if isValueType then
                    System.Reflection.TypeAttributes.Public
                    ||| System.Reflection.TypeAttributes.Sealed
                    ||| layout,
                    valueTypeRef
                else
                    System.Reflection.TypeAttributes.Public ||| layout, objectRef

            let typeDef =
                builder.AddTypeDefinition (
                    attributes,
                    builder.GetOrAddString "N",
                    builder.GetOrAddString $"T%d{typeIndex}",
                    baseType,
                    MetadataTokens.FieldDefinitionHandle (typeIndex + 1),
                    MetadataTokens.MethodDefinitionHandle 1
                )

            let field =
                builder.AddFieldDefinition (
                    System.Reflection.FieldAttributes.Public,
                    builder.GetOrAddString "F",
                    signature
                )

            if layout = System.Reflection.TypeAttributes.ExplicitLayout then
                builder.AddFieldLayout (field, 0)

            match drawn.Row with
            | Some (pack, size) -> builder.AddTypeLayout (typeDef, pack, size)
            | None -> ()
        )

        let peBuilder =
            System.Reflection.PortableExecutable.ManagedPEBuilder (
                System.Reflection.PortableExecutable.PEHeaderBuilder (
                    imageCharacteristics = System.Reflection.PortableExecutable.Characteristics.Dll
                ),
                MetadataRootBuilder builder,
                BlobBuilder ()
            )

        let blob = BlobBuilder ()
        peBuilder.Serialize blob |> ignore<BlobContentId>
        blob.ToArray ()

    [<Test>]
    let ``MetadataImport GetClassLayout agrees with the host runtime over drawn images`` () : unit =
        let fixture = makeFixture ()

        let property (cover : DrawnClassLayoutCoverage -> unit) (types : DrawnClassLayoutType list) : unit =
            for drawn in types do
                match drawn.Row with
                | None -> cover DrawnClassLayoutCoverage.NoRow
                | Some (0us, 0u) -> cover DrawnClassLayoutCoverage.ZeroRow
                | Some (_, 0u) -> cover DrawnClassLayoutCoverage.PackOnly
                | Some (0us, _) -> cover DrawnClassLayoutCoverage.SizeOnly
                | Some _ -> cover DrawnClassLayoutCoverage.PackAndSize

                match drawn.Row with
                | Some (pack, _) when pack <> 0us && (pack &&& (pack - 1us)) <> 0us ->
                    cover DrawnClassLayoutCoverage.PackNotAPowerOfTwo
                | _ -> ()

                match drawn.Row with
                | Some (pack, _) when pack > 255us -> cover DrawnClassLayoutCoverage.PackAboveAByte
                | _ -> ()

                match drawn.Row with
                | Some (_, size) when size > 4096u -> cover DrawnClassLayoutCoverage.SizeAboveAPage
                | _ -> ()

                match drawn.Kind with
                | DrawnClassLayoutKind.AutoStruct
                | DrawnClassLayoutKind.SequentialStruct
                | DrawnClassLayoutKind.ExplicitStruct -> cover DrawnClassLayoutCoverage.ValueType
                | DrawnClassLayoutKind.AutoClass
                | DrawnClassLayoutKind.SequentialClass
                | DrawnClassLayoutKind.ExplicitClass -> cover DrawnClassLayoutCoverage.ReferenceType

                match drawn.Kind with
                | DrawnClassLayoutKind.ExplicitClass
                | DrawnClassLayoutKind.ExplicitStruct -> cover DrawnClassLayoutCoverage.ExplicitLayout
                | DrawnClassLayoutKind.AutoClass
                | DrawnClassLayoutKind.AutoStruct -> cover DrawnClassLayoutCoverage.AutoLayout
                | DrawnClassLayoutKind.SequentialClass
                | DrawnClassLayoutKind.SequentialStruct -> ()

            let image = writeDrawnClassLayoutImage types
            let assembly, state = withImage fixture image

            let context =
                System.Runtime.Loader.AssemblyLoadContext ("DrawnClassLayouts", isCollectible = true)

            try
                let hostAssembly = context.LoadFromStream (new MemoryStream (image))

                let hostTypes =
                    types
                    |> List.mapi (fun typeIndex _ -> hostAssembly.GetType ($"N.T%d{typeIndex}", true))

                // The host reads each drawn row back, so the oracle below is not vacuous.
                List.zip types hostTypes
                |> List.iter (fun (drawn, hostType) ->
                    let layout = hostType.StructLayoutAttribute

                    match drawn.Row with
                    | None -> (layout.Pack, layout.Size) |> shouldEqual (0, 0)
                    | Some (pack, size) -> (layout.Pack, layout.Size) |> shouldEqual (int pack, int size)
                )

                let compared, _, _ =
                    assertClassLayoutsAgreeWithHost fixture assembly.Name.FullName hostTypes state

                compared |> shouldEqual types.Length
            finally
                context.Unload ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 200)
                (Arb.fromGen (
                    Gen.choose (1, 5)
                    |> Gen.bind (fun n -> Gen.listOfLength n drawnClassLayoutTypeGen)
                ))
                property

        for label in
            [
                DrawnClassLayoutCoverage.NoRow
                DrawnClassLayoutCoverage.ZeroRow
                DrawnClassLayoutCoverage.PackOnly
                DrawnClassLayoutCoverage.SizeOnly
                DrawnClassLayoutCoverage.PackAndSize
                DrawnClassLayoutCoverage.PackNotAPowerOfTwo
                DrawnClassLayoutCoverage.PackAboveAByte
                DrawnClassLayoutCoverage.SizeAboveAPage
                DrawnClassLayoutCoverage.ValueType
                DrawnClassLayoutCoverage.ReferenceType
                DrawnClassLayoutCoverage.ExplicitLayout
                DrawnClassLayoutCoverage.AutoLayout
            ] do
            coverage.Count label |> shouldBeGreaterThan 15

    /// `MetadataTokenType.ParamDef`, as `MetadataImport.EnumParams` passes it.
    let private invokeEnumParams
        (fixture : MetadataImportFixture)
        (methodToken : int32)
        (state : IlMachineState)
        : int32 * int32 list * EnumResultStorage * IlMachineState
        =
        invokeEnum fixture 0x08000000 methodToken state

    let private invokeGetParamDefProps
        (fixture : MetadataImportFixture)
        (mdToken : int32)
        (state : IlMachineState)
        : EvalStackValue * int32 * int32 * IlMachineState
        =
        let state, metadataImportType, getParamDefPropsMethod =
            metadataImportMethod fixture state "GetParamDefProps" 4

        let sequenceOut, state = allocateInt32Out fixture -1 state
        let attributesOut, state = allocateInt32Out fixture -1 state

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                getParamDefPropsMethod
                [
                    metadataImportHandle fixture
                    CliType.Numeric (CliNumericType.Int32 mdToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed sequenceOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed attributesOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        returnValue,
        readInt32Out fixture.BaseClassTypes state sequenceOut,
        readInt32Out fixture.BaseClassTypes state attributesOut,
        state

    let private paramTableRowCount (fixture : MetadataImportFixture) : int =
        System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
            fixture.Assembly.PeReader.GetMetadataReader (),
            System.Reflection.Metadata.Ecma335.TableIndex.Param
        )

    /// The Param rows of one method, read straight out of the image with `MetadataReader`. Used to
    /// build the *expected* token list, so the expectation does not come from the handler under test.
    let private parametersOfMethod
        (assembly : DumpedAssembly)
        (methodHandle : MethodDefinitionHandle)
        : ParameterHandle list
        =
        let mr = assembly.PeReader.GetMetadataReader ()

        (mr.GetMethodDefinition methodHandle).GetParameters () |> Seq.toList

    /// Every method the host CLR reports for a type in the fixture's image, constructors included.
    /// `DeclaredOnly` because the Param run is per-MethodDef and inherited methods belong to their
    /// own declaring type's rows.
    let private hostDeclaredMethods (hostType : System.Type) : System.Reflection.MethodBase array =
        let flags =
            System.Reflection.BindingFlags.DeclaredOnly
            ||| System.Reflection.BindingFlags.Public
            ||| System.Reflection.BindingFlags.NonPublic
            ||| System.Reflection.BindingFlags.Instance
            ||| System.Reflection.BindingFlags.Static

        Array.append
            (hostType.GetMethods flags
             |> Array.map (fun m -> m :> System.Reflection.MethodBase))
            (hostType.GetConstructors flags
             |> Array.map (fun c -> c :> System.Reflection.MethodBase))

    /// The ParamDef tokens the *host* CLR reports for one method, as a set. This is an oracle from
    /// outside PawPrint's own parse: `ParameterInfo.MetadataToken` is the raw `mdtParamDef` token,
    /// and `RuntimeParameterInfo` reports `mdParamDefNil` (the bare table tag) for a parameter that
    /// has no Param row at all — those are the ones the enumeration must *not* contain.
    ///
    /// `ReturnParameter` is folded in because it is the sequence-0 row, which is in the Param run
    /// but not in `GetParameters()`. Constructors have no `ReturnParameter`.
    let private hostParameterTokens (method : System.Reflection.MethodBase) : Set<int32> =
        let isNilToken (token : int32) : bool = token &&& 0x00FFFFFF = 0

        let returnRow =
            match method with
            | :? System.Reflection.MethodInfo as methodInfo -> [ methodInfo.ReturnParameter.MetadataToken ]
            | _ -> []

        (method.GetParameters () |> Array.map (fun p -> p.MetadataToken) |> List.ofArray)
        @ returnRow
        |> List.filter (isNilToken >> not)
        |> Set.ofList

    let private parameterShapeMethod (fixture : MetadataImportFixture) (name : string) : MethodDefinitionHandle =
        methodHandleByName fixture.ParameterShapesType name

    [<Test>]
    let ``MetadataImport Enum reports a method's ParamDef tokens in table order`` () : unit =
        let fixture = makeFixture ()

        let methodHandle = parameterShapeMethod fixture "Several"

        let length, tokens, storage, _ =
            invokeEnumParams fixture (methodDefToken methodHandle) fixture.State

        length |> shouldEqual 3

        tokens
        |> shouldEqual (parametersOfMethod fixture.Assembly methodHandle |> List.map parameterToken)

        storage |> shouldEqual EnumResultStorage.ShortResult

    [<Test>]
    let ``MetadataImport Enum reports no ParamDef tokens for a parameterless method`` () : unit =
        let fixture = makeFixture ()

        let length, tokens, _, _ =
            invokeEnumParams fixture (methodDefToken (parameterShapeMethod fixture "None")) fixture.State

        length |> shouldEqual 0
        tokens |> shouldEqual []

    [<Test>]
    let ``MetadataImport Enum includes the sequence-0 return row in a method's ParamDef run`` () : unit =
        let fixture = makeFixture ()

        // `ReturnRow` takes one parameter but owns two Param rows, because `[return: MarshalAs]`
        // gives its return value a row of its own. A handler that answered "one token per signature
        // parameter" — rather than walking the Param run — would report one token here and pass
        // every other test in this file.
        let methodHandle = parameterShapeMethod fixture "ReturnRow"

        let length, tokens, _, state =
            invokeEnumParams fixture (methodDefToken methodHandle) fixture.State

        length |> shouldEqual 2

        tokens
        |> shouldEqual (parametersOfMethod fixture.Assembly methodHandle |> List.map parameterToken)

        // ...and it is the *first* of the two, so the run is in `Sequence` order rather than
        // parameter order with the return value appended.
        let mutable state = state

        let sequences =
            tokens
            |> List.map (fun token ->
                let _, sequence, _, nextState = invokeGetParamDefProps fixture token state
                state <- nextState
                sequence
            )

        sequences |> shouldEqual [ 0 ; 1 ]

    [<Test>]
    let ``MetadataImport Enum uses the large result for a method with more parameters than the inline buffer``
        ()
        : unit
        =
        let fixture = makeFixture ()

        // Seventeen rows against an inline buffer of sixteen: this is the only method in the image
        // whose ParamDef enumeration overflows, so without it the escape hatch is unexercised for
        // this token type.
        let methodHandle = parameterShapeMethod fixture "ManyParameters"

        let length, tokens, storage, _ =
            invokeEnumParams fixture (methodDefToken methodHandle) fixture.State

        length |> shouldEqual 17
        storage |> shouldEqual EnumResultStorage.LongResult

        tokens
        |> shouldEqual (parametersOfMethod fixture.Assembly methodHandle |> List.map parameterToken)

    [<Test>]
    let ``MetadataImport Enum agrees with the host runtime for every method in the image`` () : unit =
        let fixture = makeFixture ()

        // Outside oracle over the whole image rather than the handful of shapes anyone thought to
        // write down, so a method added to the fixture is covered without extending a list.
        //
        // Compared as sets: order is pinned by the table-order tests above, and the host reports the
        // return row through a separate property rather than in sequence position.
        let hostMethods =
            (System.Reflection.Assembly.Load fixture.Image).GetTypes ()
            |> Array.collect hostDeclaredMethods

        hostMethods.Length |> shouldEqual (fixture.Assembly.Methods.Count)

        let mutable state = fixture.State
        let mutable methodsWithRows = 0

        for method in hostMethods do
            let length, tokens, _, nextState =
                invokeEnumParams fixture method.MetadataToken state

            state <- nextState

            let expected = hostParameterTokens method

            Set.ofList tokens |> shouldEqual expected
            length |> shouldEqual expected.Count
            // No duplicates: a set comparison alone would tolerate a repeated token.
            tokens.Length |> shouldEqual expected.Count

            if not expected.IsEmpty then
                methodsWithRows <- methodsWithRows + 1

        // The sweep is worthless if every method turns out to have no parameters at all.
        methodsWithRows |> shouldBeGreaterThan 10

    [<Test>]
    let ``MetadataImport Enum rejects a ParamDef enumeration with a non-MethodDef parent`` () : unit =
        let fixture = makeFixture ()

        // CoreCLR asserts `TypeFromToken(tkParent) == mdtMethodDef` here (mdinternalro.cpp:428) and
        // in a release build would read a MethodDef record at whatever rid the token happens to
        // carry. PawPrint refuses instead.
        let ex =
            Assert.Throws (fun () ->
                invokeEnumParams fixture (typeDefToken fixture.ParameterShapesType.TypeDefHandle) fixture.State
                |> ignore
            )

        ex.ToString ()
        |> shouldContainText "expected MethodDef parent token for parameter enumeration"

    [<Test>]
    let ``MetadataImport Enum rejects a ParamDef enumeration whose parent is absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Row 0xFFFFFF dies under almost any guard; the first row past the end is the one an
        // off-by-one guard would wave through; row 0 is the nil MethodDef token, which
        // `MetadataToken.ofInt` builds a handle for perfectly happily.
        let methodTableRowCount =
            System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
                fixture.Assembly.PeReader.GetMetadataReader (),
                System.Reflection.Metadata.Ecma335.TableIndex.MethodDef
            )

        for token in [ 0x06FFFFFF ; 0x06000000 ||| (methodTableRowCount + 1) ; 0x06000000 ] do
            let ex =
                Assert.Throws (fun () -> invokeEnumParams fixture token fixture.State |> ignore)

            ex.ToString () |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetParamDefProps reports the sequence and flags of each parameter shape`` () : unit =
        let fixture = makeFixture ()

        // `Sequence` is 1-based over the method's parameters; `RuntimeParameterInfo.GetParameters`
        // is what subtracts one. The flags are the raw `Param.Flags` column: `out` sets Out (0x0002)
        // and `in` sets In (0x0001), while a plain `ref` sets neither — so a handler that read the
        // signature's byref-ness rather than the row's flags would get `refArg` wrong.
        let methodHandle = parameterShapeMethod fixture "Modifiers"
        let mutable state = fixture.State

        let actual =
            parametersOfMethod fixture.Assembly methodHandle
            |> List.map (fun paramHandle ->
                let returnValue, sequence, attributes, nextState =
                    invokeGetParamDefProps fixture (parameterToken paramHandle) state

                state <- nextState
                returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
                sequence, attributes
            )

        let inFlag = int System.Reflection.ParameterAttributes.In
        let outFlag = int System.Reflection.ParameterAttributes.Out

        actual |> shouldEqual [ (1, outFlag) ; (2, 0) ; (3, inFlag) ]

    [<Test>]
    let ``MetadataImport GetParamDefProps reports Optional and HasDefault for a defaulted parameter`` () : unit =
        let fixture = makeFixture ()

        // The only shape in the image whose Param row carries flags a signature cannot supply, so
        // without it a handler that always answered 0 would survive everything but `Modifiers`.
        let methodHandle = parameterShapeMethod fixture "Defaulted"
        let mutable state = fixture.State

        let actual =
            parametersOfMethod fixture.Assembly methodHandle
            |> List.map (fun paramHandle ->
                let _, sequence, attributes, nextState =
                    invokeGetParamDefProps fixture (parameterToken paramHandle) state

                state <- nextState
                sequence, attributes
            )

        let optionalWithDefault =
            int (
                System.Reflection.ParameterAttributes.Optional
                ||| System.Reflection.ParameterAttributes.HasDefault
            )

        actual |> shouldEqual [ (1, 0) ; (2, optionalWithDefault) ]

    [<Test>]
    let ``MetadataImport GetParamDefProps agrees with the host runtime for every parameter in the image`` () : unit =
        let fixture = makeFixture ()

        // Outside oracle again, and the one that pins `Sequence` across the whole image:
        // `ParameterInfo.Position` is the value CoreCLR derived by subtracting one from this row's
        // `Sequence`, and `ReturnParameter` is position -1, i.e. sequence 0.
        let hostMethods =
            (System.Reflection.Assembly.Load fixture.Image).GetTypes ()
            |> Array.collect hostDeclaredMethods

        let expectations =
            hostMethods
            |> Array.collect (fun method ->
                let returnRow =
                    match method with
                    | :? System.Reflection.MethodInfo as methodInfo -> [| methodInfo.ReturnParameter |]
                    | _ -> [||]

                Array.append (method.GetParameters ()) returnRow
            )
            |> Array.filter (fun p -> p.MetadataToken &&& 0x00FFFFFF <> 0)

        expectations.Length |> shouldEqual (paramTableRowCount fixture)

        let mutable state = fixture.State

        for parameter in expectations do
            let returnValue, sequence, attributes, nextState =
                invokeGetParamDefProps fixture parameter.MetadataToken state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
            sequence |> shouldEqual (parameter.Position + 1)
            attributes |> shouldEqual (int parameter.Attributes)

    [<Test>]
    let ``MetadataImport GetParamDefProps rejects a token that is not a ParamDef`` () : unit =
        let fixture = makeFixture ()

        let ex =
            Assert.Throws (fun () ->
                invokeGetParamDefProps fixture (methodDefToken (parameterShapeMethod fixture "Several")) fixture.State
                |> ignore
            )

        ex.ToString () |> shouldContainText "expected ParamDef token"

    [<Test>]
    let ``MetadataImport GetParamDefProps rejects a ParamDef token absent from the assembly`` () : unit =
        let fixture = makeFixture ()

        // Unguarded, the first two reach `MetadataReader.GetParameter` and surface as
        // `BadImageFormatException: Read out of bounds`, which reads as "your assembly is corrupt"
        // when the truth is that PawPrint was handed a token it should never have seen. Row 0 is the
        // nil ParamDef token, which a guard written as `row > rowCount` alone would wave through.
        for token in [ 0x08FFFFFF ; 0x08000000 ||| (paramTableRowCount fixture + 1) ; 0x08000000 ] do
            let ex =
                Assert.Throws (fun () -> invokeGetParamDefProps fixture token fixture.State |> ignore)

            ex.ToString () |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetName agrees with the host runtime for every parameter`` () : unit =
        let fixture = makeFixture ()

        let hostMethods =
            (System.Reflection.Assembly.Load fixture.Image).GetTypes ()
            |> Array.collect hostDeclaredMethods

        let named =
            hostMethods
            |> Array.collect (fun method -> method.GetParameters ())
            |> Array.filter (fun p -> p.MetadataToken &&& 0x00FFFFFF <> 0)

        named.Length |> shouldBeGreaterThan 10

        let mutable state = fixture.State

        for parameter in named do
            let returnValue, bytes, nextState =
                invokeGetName fixture parameter.MetadataToken state

            state <- nextState

            returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))

            bytes
            |> shouldEqual (Array.append (System.Text.Encoding.UTF8.GetBytes parameter.Name) [| 0uy |])

    [<Test>]
    let ``MetadataImport GetName encodes a non-ASCII parameter name as UTF-8, not one byte per character`` () : unit =
        let fixture = makeFixture ()

        let paramHandle =
            parametersOfMethod fixture.Assembly (parameterShapeMethod fixture "NonAsciiParam")
            |> List.exactlyOne

        let _, bytes, _ = invokeGetName fixture (parameterToken paramHandle) fixture.State

        // Three characters, four UTF-8 bytes: `ß` is two. An ASCII or Latin-1 encode would produce
        // three bytes and a UTF-16 one seven, so the length alone separates all three.
        bytes |> shouldEqual [| 0x6Duy ; 0x61uy ; 0xC3uy ; 0x9Fuy ; 0x00uy |]

    [<Test>]
    let ``MetadataImport GetName reports the empty string for a Param row with no name`` () : unit =
        let fixture = makeFixture ()

        // The sequence-0 row `[return: MarshalAs]` produces carries a nil Name (ECMA-335 II.22.33
        // makes the column optional). CoreCLR hands back a pointer to offset 0 of `#Strings` for
        // that, so the guest sees `""` rather than a null `MdUtf8String`; this is the one row in the
        // image that distinguishes the two.
        let returnRow =
            parametersOfMethod fixture.Assembly (parameterShapeMethod fixture "ReturnRow")
            |> List.head

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()
        (mr.GetParameter returnRow).Name.IsNil |> shouldEqual true

        let returnValue, bytes, _ =
            invokeGetName fixture (parameterToken returnRow) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        bytes |> shouldEqual [| 0uy |]

    [<Test>]
    let ``MetadataImport GetDefaultValue reads a ParamDef Constant row`` () : unit =
        let fixture = makeFixture ()

        // `Defaulted`'s second parameter is the one with a Constant row.
        let defaultedParameter =
            parametersOfMethod fixture.Assembly (parameterShapeMethod fixture "Defaulted")
            |> List.item 1

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()

        (mr.GetParameter defaultedParameter).GetDefaultValue().IsNil
        |> shouldEqual false

        let returnValue, out, _ =
            invokeGetDefaultValue fixture (parameterToken defaultedParameter) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        out.CorElementType |> shouldEqual 0x08
        out.Value |> shouldEqual 7L
        out.Length |> shouldEqual 4
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetDefaultValue reports VOID for a ParamDef with no Constant row`` () : unit =
        // The distinction this pins: "no Constant row" is not "no default value". The caller
        // (`RuntimeParameterInfo.TryGetDefaultValueInternal`) goes on to scan custom attributes
        // after a VOID, so reporting anything else here would suppress that fallback.
        let fixture = makeFixture ()

        let mandatoryParameter =
            parametersOfMethod fixture.Assembly (parameterShapeMethod fixture "DefaultShapes")
            |> List.head

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()
        let parameter = mr.GetParameter mandatoryParameter

        // Sequence 1 is the first real parameter, `noConstant`; guard against the corpus growing a
        // sequence-0 return row and silently shifting this to a different parameter.
        parameter.SequenceNumber |> shouldEqual 1
        parameter.GetDefaultValue().IsNil |> shouldEqual true

        let returnValue, out, _ =
            invokeGetDefaultValue fixture (parameterToken mandatoryParameter) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        out.CorElementType |> shouldEqual 0x01
        out.Value |> shouldEqual 0L
        out.Length |> shouldEqual 0
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetDefaultValue agrees with the host runtime for every parameter default`` () : unit =
        // Outside oracle, as for the literals: the host CLR's own metadata engine, over the same
        // image. `RawDefaultValue` rather than `DefaultValue` because the raw form is the Constant
        // row as-is — `DefaultValue` would apply `MdConstant`'s enum projection on top.
        let fixture = makeFixture ()

        let hostType =
            (System.Reflection.Assembly.Load fixture.Image).GetType "ParameterShapes"

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()

        // Every Param row in the image that has a Constant, paired with the host's answer for it.
        // Built from the host side so the set under test is not chosen by PawPrint's own parse.
        let expectations =
            hostDeclaredMethods hostType
            |> Array.collect (fun method -> method.GetParameters ())
            |> Array.filter (fun p -> not (MetadataTokens.ParameterHandle (p.MetadataToken &&& 0x00FFFFFF)).IsNil)
            |> Array.filter (fun p ->
                not
                    ((mr.GetParameter (MetadataTokens.ParameterHandle (p.MetadataToken &&& 0x00FFFFFF)))
                        .GetDefaultValue ())
                        .IsNil
            )
            |> Array.toList

        // Ten from `DefaultShapes` plus `Defaulted`'s own, so a filter that silently emptied this
        // list would be caught rather than passing vacuously.
        expectations.Length |> shouldEqual 11

        // Pairwise distinct, so misresolving one row to another's Constant cannot coincide.
        let distinctValues =
            expectations |> List.map (fun p -> p.RawDefaultValue) |> List.distinct

        distinctValues.Length |> shouldEqual expectations.Length

        let mutable state = fixture.State

        for parameter in expectations do
            let _, out, nextState = invokeGetDefaultValue fixture parameter.MetadataToken state

            state <- nextState

            decodeDefaultValueOut fixture state parameter.Name out
            |> shouldEqual parameter.RawDefaultValue

    [<Test>]
    let ``MetadataImport GetDefaultValue points at the constant blob for a string parameter`` () : unit =
        let fixture = makeFixture ()

        // `astral` is a surrogate pair: five UTF-16 code units in ten bytes. A handler reporting
        // the blob's byte count, or counting code points, gets 10 or 4 rather than 5.
        let astralParameter =
            parametersOfMethod fixture.Assembly (parameterShapeMethod fixture "DefaultShapes")
            |> List.last

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()
        (mr.GetParameter astralParameter).SequenceNumber |> shouldEqual 11

        let _, out, state =
            invokeGetDefaultValue fixture (parameterToken astralParameter) fixture.State

        out.CorElementType |> shouldEqual 0x0E
        out.Length |> shouldEqual 5

        match out.StringPointer with
        | ManagedPointerSource.Byref {
                                         Root = ByrefRoot.PeByteRange range
                                         Projections = [ ByrefProjection.ReinterpretAs _
                                                         ByrefProjection.ByteOffset cursor ]
                                     } ->
            range.Size |> shouldEqual (mr.GetHeapSize HeapIndex.Blob)
            range.Source |> shouldEqual PeByteRangePointerSource.BlobHeap

            let constant = mr.GetConstant ((mr.GetParameter astralParameter).GetDefaultValue ())
            cursor |> shouldEqual (MetadataTokens.GetHeapOffset constant.Value + 1)
        | other -> failwith $"expected a char pointer over the constant blob, got %O{other}"

        decodeDefaultValueOut fixture state "astral" out
        |> shouldEqual (box "mäß\U0001F43E")

    [<Test>]
    let ``MetadataImport GetDefaultValue rejects a ParamDef absent from the assembly`` () : unit =
        // Both halves of `parameterDefinition`'s bounds guard. Row 0 is also the *nil* ParamDef
        // token (0x08000000): `MdToken.IsNullToken` is `(token &&& 0x00FFFFFF) = 0`, so there is one
        // input here, not two, and a separate nil arm would be dead by construction.
        //
        // No managed caller can produce either: `TryGetDefaultValueInternal` short-circuits on a nil
        // token before the FCall, and every other token it passes was minted from this image. So
        // this pins PawPrint's refusal contract rather than CoreCLR's behaviour — CoreCLR in
        // isolation reports VOID here, its Constant search simply missing on parent rid 0.
        let fixture = makeFixture ()

        let rowCount = paramTableRowCount fixture

        for token in [ 0x08000000 ; 0x08000000 ||| (rowCount + 1) ] do
            let ex =
                Assert.Throws (fun () -> invokeGetDefaultValue fixture token fixture.State |> ignore)

            ex.Message |> shouldContainText "was not present in"

    [<Test>]
    let ``MetadataImport GetDefaultValue reports VOID for a PropertyDef with no Constant row`` () : unit =
        // The third HasConstant parent. C# emits no Constant row on a property, so this absent-row
        // answer is the only one a Roslyn corpus can produce — and it is what
        // `RuntimePropertyInfo.GetConstantValue` turns into an InvalidOperationException.
        let fixture = makeFixture ()

        let mr = fixture.Assembly.PeReader.GetMetadataReader ()

        let propertyHandle =
            (mr.GetTypeDefinition fixture.PropertyShapesType.TypeDefHandle).GetProperties ()
            |> Seq.head

        (mr.GetPropertyDefinition propertyHandle).GetDefaultValue().IsNil
        |> shouldEqual true

        let returnValue, out, _ =
            invokeGetDefaultValue fixture (propertyToken propertyHandle) fixture.State

        returnValue |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 0))
        out.CorElementType |> shouldEqual 0x01
        out.Value |> shouldEqual 0L
        out.Length |> shouldEqual 0
        out.StringPointer |> shouldEqual ManagedPointerSource.Null

    [<Test>]
    let ``MetadataImport GetDefaultValue rejects a PropertyDef absent from the assembly`` () : unit =
        // Both halves of `propertyDefinition`'s bounds guard; row 0 is also the nil PropertyDef
        // token, so this is one input per half rather than two.
        let fixture = makeFixture ()

        let rowCount =
            System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
                fixture.Assembly.PeReader.GetMetadataReader (),
                System.Reflection.Metadata.Ecma335.TableIndex.Property
            )

        for token in [ 0x17000000 ; 0x17000000 ||| (rowCount + 1) ] do
            let ex =
                Assert.Throws (fun () -> invokeGetDefaultValue fixture token fixture.State |> ignore)

            ex.Message |> shouldContainText "was not present in"

    /// The shapes `MetadataImport.GetFieldOffset` tells apart. `Explicit.D` is at an odd offset and
    /// `C` overlaps `B`; `Explicit.S` is static and has no FieldLayout row although its type is
    /// explicitly laid out. C# writes no row for a field of a sequential struct or of a class.
    let private fieldOffsetSource =
        """
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Explicit)]
public struct Explicit
{
    [FieldOffset(0)] public int A;
    [FieldOffset(4)] public long B;
    [FieldOffset(4)] public int C;
    [FieldOffset(13)] public byte D;
    public static int S;
}

[StructLayout(LayoutKind.Explicit)]
public class ExplicitClass
{
    [FieldOffset(8)] public object O;
    [FieldOffset(0)] public int I;
}

[StructLayout(LayoutKind.Sequential)]
public struct Sequential
{
    public int X;
    public long Y;
}

public class Plain
{
    public int P;
    public static string Q;
}

public class NoFields
{
}
"""

    /// What `MetadataImport.GetFieldOffset` wrote: its HRESULT, the offset out-parameter, and the
    /// `found` out-parameter.
    type private FieldOffsetAnswer =
        {
            ReturnValue : EvalStackValue
            Offset : int32
            Found : bool
        }

    /// What the offset out-parameter holds before the call, so that a handler which writes it
    /// without finding a row is seen to.
    let private fieldOffsetSentinel : int32 = 0x5EED5EED

    let private invokeGetFieldOffsetIn
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (typeToken : int32)
        (fieldToken : int32)
        (state : IlMachineState)
        : FieldOffsetAnswer * IlMachineState
        =
        let state, metadataImportType, method =
            metadataImportMethod fixture state "GetFieldOffset" 5

        let state =
            concretizeCorelibType fixture.LoggerFactory fixture.BaseClassTypes state fixture.BaseClassTypes.Boolean

        let offsetOut, state = allocateInt32Out fixture fieldOffsetSentinel state

        let booleanHandle =
            AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes fixture.BaseClassTypes.Boolean

        // `true` beforehand, so that a handler which never writes `found` is seen not to.
        let foundArray, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero booleanHandle)
                (fun () -> CliType.ofBool true)
                1
                state

        let foundOut =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (foundArray, 0)
                    Projections = []
                }

        let state =
            invokeMetadataImportNative
                fixture
                metadataImportType
                method
                [
                    metadataImportHandleOf assemblyFullName
                    CliType.Numeric (CliNumericType.Int32 typeToken)
                    CliType.Numeric (CliNumericType.Int32 fieldToken)
                    CliType.RuntimePointer (CliRuntimePointer.Managed offsetOut)
                    CliType.RuntimePointer (CliRuntimePointer.Managed foundOut)
                ]
                state

        let returnValue, state = IlMachineState.popEvalStack (ThreadId 0) state

        let found =
            match ManagedHeap.getArrayValue foundArray 0 state.ManagedHeap with
            | CliType.Bool 0uy -> false
            | CliType.Bool 1uy -> true
            | other -> failwith $"expected a Boolean in the found out-parameter, got %O{other}"

        {
            ReturnValue = returnValue
            Offset = readInt32Out fixture.BaseClassTypes state offsetOut
            Found = found
        },
        state

    let private sOk : EvalStackValue = EvalStackValue.Int32 (Int32Source.Verbatim 0)
    let private sFalse : EvalStackValue = EvalStackValue.Int32 (Int32Source.Verbatim 1)

    /// The found answer: the FieldLayout row's offset, under S_OK.
    let private foundAt (offset : int32) : FieldOffsetAnswer =
        {
            ReturnValue = sOk
            Offset = offset
            Found = true
        }

    /// A not-found answer, with the offset unwritten. CoreCLR's HRESULT is whatever the type's last
    /// `GetClassLayoutNext` call returned: S_FALSE if some field of the type has no row, and S_OK if
    /// every field has one or the type has none.
    let private notFound (returnValue : EvalStackValue) : FieldOffsetAnswer =
        {
            ReturnValue = returnValue
            Offset = fieldOffsetSentinel
            Found = false
        }

    let private hostMetadataImportType : System.Type =
        typeof<obj>.Assembly.GetType ("System.Reflection.MetadataImport", true)

    let private hostGetFieldOffsetFCall : System.Reflection.MethodInfo =
        match
            hostMetadataImportType.GetMethod (
                "GetFieldOffset",
                System.Reflection.BindingFlags.NonPublic
                ||| System.Reflection.BindingFlags.Static
            )
        with
        | null -> failwith "the host CoreLib has no static MetadataImport.GetFieldOffset FCall"
        | fcall -> fcall

    /// The host CoreCLR's own answer for `module`: its `MetadataImport.GetFieldOffset` FCall, called
    /// directly with the same starting out-parameters as `invokeGetFieldOffsetIn`. It reads only
    /// metadata, so no type need load.
    let private hostGetFieldOffset
        (hostModule : System.Reflection.Module)
        (typeToken : int32)
        (fieldToken : int32)
        : FieldOffsetAnswer
        =
        let import =
            match
                hostModule
                    .GetType()
                    .GetProperty (
                        "MetadataImport",
                        System.Reflection.BindingFlags.NonPublic
                        ||| System.Reflection.BindingFlags.Instance
                    )
            with
            | null -> failwith "the host RuntimeModule has no MetadataImport property"
            | property -> property.GetValue hostModule

        let scope =
            match
                hostMetadataImportType.GetField (
                    "m_metadataImport2",
                    System.Reflection.BindingFlags.NonPublic
                    ||| System.Reflection.BindingFlags.Instance
                )
            with
            | null -> failwith "the host MetadataImport has no m_metadataImport2 field"
            | field -> field.GetValue import

        let arguments : obj array =
            [|
                scope
                box typeToken
                box fieldToken
                box fieldOffsetSentinel
                box true
            |]

        let hresult =
            hostGetFieldOffsetFCall.Invoke ((null : obj), arguments) |> unbox<int32>

        {
            ReturnValue = EvalStackValue.Int32 (Int32Source.Verbatim hresult)
            Offset = unbox<int32> arguments.[3]
            Found = unbox<bool> arguments.[4]
        }

    /// The `FieldOffsetAttribute` that host reflection synthesises for `field`.
    let private hostFieldOffset (field : System.Reflection.FieldInfo) : int32 option =
        match field.GetCustomAttributes (typeof<System.Runtime.InteropServices.FieldOffsetAttribute>, false) with
        | [||] -> None
        | [| :? System.Runtime.InteropServices.FieldOffsetAttribute as attribute |] -> Some attribute.Value
        | other -> failwith $"host reflection gave %d{other.Length} FieldOffsetAttributes for %O{field}"

    let private allDeclaredFields : System.Reflection.BindingFlags =
        System.Reflection.BindingFlags.Public
        ||| System.Reflection.BindingFlags.NonPublic
        ||| System.Reflection.BindingFlags.Instance
        ||| System.Reflection.BindingFlags.Static
        ||| System.Reflection.BindingFlags.DeclaredOnly

    /// How many of a sweep's questions got each kind of answer.
    type private FieldOffsetAnswerCounts =
        {
            FoundAnswers : int
            NotFoundSOk : int
            NotFoundSFalse : int
        }

        static member Zero : FieldOffsetAnswerCounts =
            {
                FoundAnswers = 0
                NotFoundSOk = 0
                NotFoundSFalse = 0
            }

        member this.Add (answer : FieldOffsetAnswer) : FieldOffsetAnswerCounts =
            match answer.Found, answer.ReturnValue with
            | true, _ ->
                { this with
                    FoundAnswers = this.FoundAnswers + 1
                }
            | false, EvalStackValue.Int32 (Int32Source.Verbatim 0) ->
                { this with
                    NotFoundSOk = this.NotFoundSOk + 1
                }
            | false, EvalStackValue.Int32 (Int32Source.Verbatim 1) ->
                { this with
                    NotFoundSFalse = this.NotFoundSFalse + 1
                }
            | false, other -> failwith $"GetFieldOffset answered not found with HRESULT %O{other}"

    /// PawPrint's `GetFieldOffset` for `typeToken` and `fieldToken`, checked against the host's direct
    /// call of the same FCall on the same image.
    let private assertFieldOffsetAgreesWithHost
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (hostModule : System.Reflection.Module)
        (typeToken : int32)
        (fieldToken : int32)
        (state : IlMachineState)
        : FieldOffsetAnswer * IlMachineState
        =
        let answer, state =
            invokeGetFieldOffsetIn fixture assemblyFullName typeToken fieldToken state

        let expected = hostGetFieldOffset hostModule typeToken fieldToken

        if answer <> expected then
            failwith
                $"GetFieldOffset(0x%08x{typeToken}, 0x%08x{fieldToken}): the host answered %O{expected}, PawPrint %O{answer}"

        answer, state

    /// The host's direct call must agree with host reflection, which is public API: a field asked of
    /// its own type is found exactly when reflection synthesises a `FieldOffsetAttribute`, at that
    /// attribute's offset.
    let private assertHostAnswerAgreesWithReflection
        (field : System.Reflection.FieldInfo)
        (answer : FieldOffsetAnswer)
        : unit
        =
        let fromAnswer = if answer.Found then Some answer.Offset else None

        if fromAnswer <> hostFieldOffset field then
            failwith
                $"the host's GetFieldOffset answered %O{answer} for %O{field}, but reflection reports %O{hostFieldOffset field}"

    /// For every type of `hostAssembly` and every field of every one of its types, checks PawPrint's
    /// `GetFieldOffset` against the host's direct call of the FCall, HRESULT included. A field asked of
    /// its own type is also checked against host reflection.
    let private assertFieldOffsetsAgreeWithHost
        (fixture : MetadataImportFixture)
        (assemblyFullName : string)
        (hostAssembly : System.Reflection.Assembly)
        (state : IlMachineState)
        : FieldOffsetAnswerCounts * IlMachineState
        =
        let hostTypes = hostAssembly.GetTypes ()
        let mutable state = state
        let mutable counts = FieldOffsetAnswerCounts.Zero

        for declaring in hostTypes do
            for field in declaring.GetFields allDeclaredFields do
                for asked in hostTypes do
                    let answer, nextState =
                        assertFieldOffsetAgreesWithHost
                            fixture
                            assemblyFullName
                            hostAssembly.ManifestModule
                            asked.MetadataToken
                            field.MetadataToken
                            state

                    state <- nextState
                    counts <- counts.Add answer

                    if asked.MetadataToken = declaring.MetadataToken then
                        assertHostAnswerAgreesWithReflection field answer
                    elif answer.Found then
                        failwith $"GetFieldOffset found %O{field} in %s{asked.FullName}, which does not declare it"

        counts, state

    [<Test>]
    let ``MetadataImport GetFieldOffset agrees with the host runtime for every type and field`` () : unit =
        let fixture = makeFixture ()

        let image =
            Roslyn.compileAssembly
                "FieldOffsetTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ fieldOffsetSource ]

        let assembly, state = withImage fixture image

        let context =
            System.Runtime.Loader.AssemblyLoadContext ("FieldOffsets", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (image))

            let counts, _ =
                assertFieldOffsetsAgreeWithHost fixture assembly.Name.FullName hostAssembly state

            // `Explicit` A, B, C, D and `ExplicitClass` O, I, each asked of its own type alone.
            counts.FoundAnswers |> shouldEqual 6
            // Both not-found HRESULTs: `ExplicitClass`, whose every field has a row, and `NoFields`
            // answer S_OK; `Explicit`, `Sequential` and `Plain` answer S_FALSE.
            counts.NotFoundSOk |> shouldBeGreaterThan 0
            counts.NotFoundSFalse |> shouldBeGreaterThan 0
        finally
            context.Unload ()

    [<Test>]
    let ``MetadataImport GetFieldOffset reports found, not found, and a field of another type`` () : unit =
        let fixture = makeFixture ()

        let image =
            Roslyn.compileAssembly
                "FieldOffsetTestAssembly"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                []
                [ fieldOffsetSource ]

        let assembly, state = withImage fixture image
        let name = assembly.Name.FullName

        let explicitType = requiredTopLevelType assembly "" "Explicit"
        let explicitClass = requiredTopLevelType assembly "" "ExplicitClass"
        let sequentialType = requiredTopLevelType assembly "" "Sequential"
        let noFields = requiredTopLevelType assembly "" "NoFields"

        let field (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) (fieldName : string) : int32 =
            typeInfo.Fields
            |> List.find (fun field -> field.Name = fieldName)
            |> fun field -> fieldDefToken field.Handle

        let ask (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) (fieldToken : int32) : FieldOffsetAnswer =
            invokeGetFieldOffsetIn fixture name (typeDefToken typeInfo.TypeDefHandle) fieldToken state
            |> fst

        // The HRESULTs are those measured by calling the FCall directly on .NET 10 and 11.
        ask explicitType (field explicitType "D") |> shouldEqual (foundAt 13)
        ask explicitType (field explicitType "B") |> shouldEqual (foundAt 4)

        // Not found: a static field of an explicit-layout type, and a field of a sequential one. Each
        // type has a field without a row, so its walk ends on S_FALSE.
        ask explicitType (field explicitType "S") |> shouldEqual (notFound sFalse)
        ask sequentialType (field sequentialType "X") |> shouldEqual (notFound sFalse)

        // A field with a row, asked of a type that does not declare it.
        ask sequentialType (field explicitType "D") |> shouldEqual (notFound sFalse)

        // The same, asked of a type whose every field has a row, and of a type with no fields: the
        // walk never runs out of rows, so it ends on S_OK.
        ask explicitClass (field explicitType "D") |> shouldEqual (notFound sOk)
        ask noFields (field explicitType "D") |> shouldEqual (notFound sOk)

        // CoreCLR compares the target with each field token of the type, so a target that is not a
        // FieldDef at all is simply not among them.
        ask explicitType (typeDefToken explicitType.TypeDefHandle)
        |> shouldEqual (notFound sFalse)

        ask explicitClass (typeDefToken explicitClass.TypeDefHandle)
        |> shouldEqual (notFound sOk)

    [<Test>]
    let ``MetadataImport GetFieldOffset agrees with the host runtime for every CoreLib field`` () : unit =
        let fixture = makeFixture ()
        let corelib = fixture.BaseClassTypes.Corelib
        let name = corelib.Name.FullName
        let mr = corelib.PeReader.GetMetadataReader ()
        let hostModule = typeof<obj>.Module

        let hostTypes = typeof<obj>.Assembly.GetTypes ()
        let typeDefRows = MetadataReaderExtensions.GetTableRowCount (mr, TableIndex.TypeDef)

        // Every TypeDef but `<Module>`, whose fields are asked below.
        hostTypes.Length |> shouldEqual (typeDefRows - 1)

        let moduleFields =
            (mr.GetTypeDefinition (MetadataTokens.TypeDefinitionHandle 1)).GetFields ()
            |> Seq.map fieldDefToken
            |> List.ofSeq

        let mutable state = fixture.State
        let mutable fields = 0
        let mutable ownCounts = FieldOffsetAnswerCounts.Zero
        let mutable otherCounts = FieldOffsetAnswerCounts.Zero

        for token in moduleFields do
            let answer, nextState =
                assertFieldOffsetAgreesWithHost fixture name hostModule 0x02000001 token state

            state <- nextState
            ownCounts <- ownCounts.Add answer
            fields <- fields + 1

        for declaring in hostTypes do
            for field in declaring.GetFields allDeclaredFields do
                let answer, nextState =
                    assertFieldOffsetAgreesWithHost
                        fixture
                        name
                        hostModule
                        declaring.MetadataToken
                        field.MetadataToken
                        state

                state <- nextState
                assertHostAnswerAgreesWithReflection field answer
                ownCounts <- ownCounts.Add answer
                fields <- fields + 1

                if answer.Found then
                    // The same field asked of a neighbouring TypeDef, which does not declare it.
                    let other =
                        if declaring.MetadataToken = (0x02000000 ||| typeDefRows) then
                            declaring.MetadataToken - 1
                        else
                            declaring.MetadataToken + 1

                    let answer, nextState =
                        assertFieldOffsetAgreesWithHost fixture name hostModule other field.MetadataToken state

                    state <- nextState
                    answer.Found |> shouldEqual false
                    otherCounts <- otherCounts.Add answer

        // The sweep reaches every field, and every kind of answer occurs.
        fields
        |> shouldEqual (MetadataReaderExtensions.GetTableRowCount (mr, TableIndex.Field))

        ownCounts.FoundAnswers |> shouldBeGreaterThan 50
        ownCounts.NotFoundSFalse |> shouldBeGreaterThan 1000
        otherCounts.NotFoundSOk |> shouldBeGreaterThan 0
        otherCounts.NotFoundSFalse |> shouldBeGreaterThan 0

    [<Test>]
    let ``MetadataImport GetFieldOffset rejects a type token that is not a TypeDef of the assembly`` () : unit =
        // CoreCLR's read-only reader takes only the row number of the token, asserting its table in
        // debug builds alone, and a row past the table's end is an error HRESULT that the managed
        // wrapper turns into BadImageFormatException. The only managed caller passes a field's
        // `DeclaringType.MetadataToken`, so either is a token PawPrint should never have minted.
        let fixture = makeFixture ()
        let corelib = fixture.BaseClassTypes.Corelib
        let name = corelib.Name.FullName

        let typeDefRows =
            MetadataReaderExtensions.GetTableRowCount (corelib.PeReader.GetMetadataReader (), TableIndex.TypeDef)

        for token in [ 0x06000001 ; 0x02000000 ; 0x02000000 ||| (typeDefRows + 1) ] do
            let ex =
                Assert.Catch (fun () -> invokeGetFieldOffsetIn fixture name token 0x04000001 fixture.State |> ignore)

            ex.Message |> shouldContainText "MetadataImport.GetFieldOffset"

    /// The layout of a drawn type. Explicit layout is left out: CoreCLR refuses to load such a type
    /// unless every instance field has a non-negative row, and the host oracle must load the type.
    [<RequireQualifiedAccess>]
    type private DrawnLayout =
        | AutoClass
        | SequentialClass
        | SequentialStruct

    /// A drawn type: its layout, and for each of its `int32` fields the offset of its FieldLayout
    /// row, if it has one.
    type private DrawnLayoutType =
        {
            Layout : DrawnLayout
            Rows : int32 option list
        }

    [<RequireQualifiedAccess>]
    type private DrawnFieldOffsetCoverage =
        | NegativeOffset
        | NonNegativeOffset
        | FieldWithoutRow
        | TypeWithoutFields
        | ValueType
        | NotFoundSOk
        | NotFoundSFalse

    let private drawnLayoutTypeGen : Gen<DrawnLayoutType> =
        gen {
            let! layout =
                Gen.elements
                    [
                        DrawnLayout.AutoClass
                        DrawnLayout.SequentialClass
                        DrawnLayout.SequentialStruct
                    ]

            let offsetGen =
                Gen.frequency
                    [
                        2, Gen.choose (0, 64)
                        1, Gen.elements [ -1 ; System.Int32.MinValue ; System.Int32.MaxValue ]
                        2, ArbMap.defaults |> ArbMap.generate<int32>
                    ]

            let rowGen = Gen.frequency [ 1, Gen.constant None ; 2, Gen.map Some offsetGen ]
            let! fieldCount = Gen.choose (0, 4)
            let! rows = Gen.listOfLength fieldCount rowGen

            return
                {
                    Layout = layout
                    Rows = rows
                }
        }

    /// An image declaring `N.T<i>` for each drawn type, with `int32` fields `F<j>`, and a FieldLayout
    /// row for each field whose drawn offset is `Some`. Hand-written, because a C# compiler writes
    /// no row with a negative offset, nor one for a field of a type that is not explicitly laid out.
    let private writeDrawnLayoutImage (types : DrawnLayoutType list) : byte array =
        let builder = MetadataBuilder ()

        let signature =
            let blob = BlobBuilder ()
            BlobEncoder(blob).Field().Type().Int32 ()
            builder.GetOrAddBlob blob

        builder.AddModule (
            0,
            builder.GetOrAddString "DrawnLayouts.dll",
            builder.GetOrAddGuid (System.Guid "5eed5eed-0000-0000-0000-000000000000"),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        builder.AddAssembly (
            builder.GetOrAddString "DrawnLayouts",
            System.Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<System.Reflection.AssemblyFlags> 0,
            System.Reflection.AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let systemRuntime : EntityHandle =
            builder.AddAssemblyReference (
                builder.GetOrAddString "System.Runtime",
                System.Version (8, 0, 0, 0),
                StringHandle (),
                builder.GetOrAddBlob [| 0xb0uy ; 0x3fuy ; 0x5fuy ; 0x7fuy ; 0x11uy ; 0xd5uy ; 0x0auy ; 0x3auy |],
                enum<System.Reflection.AssemblyFlags> 0,
                BlobHandle ()
            )
            |> AssemblyReferenceHandle.op_Implicit

        let objectRef : EntityHandle =
            builder.AddTypeReference (systemRuntime, builder.GetOrAddString "System", builder.GetOrAddString "Object")
            |> TypeReferenceHandle.op_Implicit

        let valueTypeRef : EntityHandle =
            builder.AddTypeReference (
                systemRuntime,
                builder.GetOrAddString "System",
                builder.GetOrAddString "ValueType"
            )
            |> TypeReferenceHandle.op_Implicit

        builder.AddTypeDefinition (
            enum<System.Reflection.TypeAttributes> 0,
            StringHandle (),
            builder.GetOrAddString "<Module>",
            EntityHandle (),
            MetadataTokens.FieldDefinitionHandle 1,
            MetadataTokens.MethodDefinitionHandle 1
        )
        |> ignore<TypeDefinitionHandle>

        let mutable nextField = 1

        types
        |> List.iteri (fun typeIndex drawn ->
            let attributes, baseType =
                match drawn.Layout with
                | DrawnLayout.AutoClass -> System.Reflection.TypeAttributes.Public, objectRef
                | DrawnLayout.SequentialClass ->
                    System.Reflection.TypeAttributes.Public
                    ||| System.Reflection.TypeAttributes.SequentialLayout,
                    objectRef
                | DrawnLayout.SequentialStruct ->
                    System.Reflection.TypeAttributes.Public
                    ||| System.Reflection.TypeAttributes.SequentialLayout
                    ||| System.Reflection.TypeAttributes.Sealed,
                    valueTypeRef

            builder.AddTypeDefinition (
                attributes,
                builder.GetOrAddString "N",
                builder.GetOrAddString $"T%d{typeIndex}",
                baseType,
                MetadataTokens.FieldDefinitionHandle nextField,
                MetadataTokens.MethodDefinitionHandle 1
            )
            |> ignore<TypeDefinitionHandle>

            drawn.Rows
            |> List.iteri (fun fieldIndex row ->
                let field =
                    builder.AddFieldDefinition (
                        System.Reflection.FieldAttributes.Public,
                        builder.GetOrAddString $"F%d{fieldIndex}",
                        signature
                    )

                match row with
                | Some offset -> builder.AddFieldLayout (field, offset)
                | None -> ()

                nextField <- nextField + 1
            )
        )

        let peBuilder =
            System.Reflection.PortableExecutable.ManagedPEBuilder (
                System.Reflection.PortableExecutable.PEHeaderBuilder (
                    imageCharacteristics = System.Reflection.PortableExecutable.Characteristics.Dll
                ),
                MetadataRootBuilder builder,
                BlobBuilder ()
            )

        let blob = BlobBuilder ()
        peBuilder.Serialize blob |> ignore<BlobContentId>
        blob.ToArray ()

    [<Test>]
    let ``MetadataImport GetFieldOffset agrees with the host runtime over drawn images`` () : unit =
        let fixture = makeFixture ()

        let property (cover : DrawnFieldOffsetCoverage -> unit) (types : DrawnLayoutType list) : unit =
            for drawn in types do
                if drawn.Rows.IsEmpty then
                    cover DrawnFieldOffsetCoverage.TypeWithoutFields

                match drawn.Layout with
                | DrawnLayout.SequentialStruct -> cover DrawnFieldOffsetCoverage.ValueType
                | DrawnLayout.AutoClass
                | DrawnLayout.SequentialClass -> ()

                for row in drawn.Rows do
                    match row with
                    | None -> cover DrawnFieldOffsetCoverage.FieldWithoutRow
                    | Some offset when offset < 0 -> cover DrawnFieldOffsetCoverage.NegativeOffset
                    | Some _ -> cover DrawnFieldOffsetCoverage.NonNegativeOffset

            let image = writeDrawnLayoutImage types
            let assembly, state = withImage fixture image

            let context =
                System.Runtime.Loader.AssemblyLoadContext ("DrawnLayouts", isCollectible = true)

            try
                let hostAssembly = context.LoadFromStream (new MemoryStream (image))

                // The host reads each drawn row back, so the oracle below is not vacuous.
                types
                |> List.iteri (fun typeIndex drawn ->
                    (hostAssembly.GetType ($"N.T%d{typeIndex}", true)).GetFields allDeclaredFields
                    |> Array.map hostFieldOffset
                    |> List.ofArray
                    |> shouldEqual drawn.Rows
                )

                let counts, _ =
                    assertFieldOffsetsAgreeWithHost fixture assembly.Name.FullName hostAssembly state

                if counts.NotFoundSOk > 0 then
                    cover DrawnFieldOffsetCoverage.NotFoundSOk

                if counts.NotFoundSFalse > 0 then
                    cover DrawnFieldOffsetCoverage.NotFoundSFalse
            finally
                context.Unload ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 200)
                (Arb.fromGen (Gen.choose (1, 4) |> Gen.bind (fun n -> Gen.listOfLength n drawnLayoutTypeGen)))
                property

        for label in
            [
                DrawnFieldOffsetCoverage.NegativeOffset
                DrawnFieldOffsetCoverage.NonNegativeOffset
                DrawnFieldOffsetCoverage.FieldWithoutRow
                DrawnFieldOffsetCoverage.TypeWithoutFields
                DrawnFieldOffsetCoverage.ValueType
                DrawnFieldOffsetCoverage.NotFoundSOk
                DrawnFieldOffsetCoverage.NotFoundSFalse
            ] do
            coverage.Count label |> shouldBeGreaterThan 15
