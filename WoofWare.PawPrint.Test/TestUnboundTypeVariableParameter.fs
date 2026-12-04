namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `UnboundTypeVariableParameter`, on signatures no compiler emits and `Reflection.Emit` cannot
/// fabricate: modified and pinned parameters, and variables past the end of a declaration's list.
/// `TestFabricatedUnboundTypeVariableParameter` checks the rule against the real runtime.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestUnboundTypeVariableParameter =

    let private signature (returns : TypeDefn option) (parameters : TypeDefn list) : TypeMethodSignature<TypeDefn> =
        {
            Header =
                SignatureHeader (SignatureKind.Method, SignatureCallingConvention.Default, SignatureAttributes.Instance)
                |> ComparableSignatureHeader.Make
            ParameterTypes = parameters
            GenericParameterCount = 1
            RequiredParameterCount = parameters.Length
            ReturnType =
                match returns with
                | None -> MethodReturnType.Void
                | Some t -> MethodReturnType.Returns t
        }

    let private modified (t : TypeDefn) : TypeDefn =
        TypeDefn.Modified
            {
                Unmodified = t
                Modifier = TypeDefn.PrimitiveType PrimitiveType.Object
                IsRequired = true
            }

    let private typeVar : TypeDefn = TypeDefn.GenericTypeParameter 0
    let private methodVar : TypeDefn = TypeDefn.GenericMethodParameter 0

    /// The unbound parameters of `G<T>.M<U>(parameters)`, named with the declaring type's variables
    /// and the method's bound as given.
    let private unbound
        (declaringType : TypeVariableBinding)
        (method : TypeVariableBinding)
        (parameters : TypeDefn list)
        : int list
        =
        UnboundTypeVariableParameter.parameters declaringType method (signature None parameters)

    /// Whether `G<T>.M<U>` with this result and these parameters loads nothing that can fail.
    let private loadsNothing (returns : TypeDefn option) (parameters : TypeDefn list) : bool =
        UnboundTypeVariableParameter.loadsNothing 1 1 (signature returns parameters)

    [<Test>]
    let ``a parameter that is exactly an unbound variable is counted, through a modifier or a pin`` () : unit =
        let parameters =
            [
                typeVar
                methodVar
                modified typeVar
                TypeDefn.Pinned methodVar
                TypeDefn.PrimitiveType PrimitiveType.Int32
            ]

        unbound TypeVariableBinding.Unbound TypeVariableBinding.Unbound parameters
        |> shouldEqual [ 0 ; 1 ; 2 ; 3 ]

        unbound TypeVariableBinding.Unbound TypeVariableBinding.Bound parameters
        |> shouldEqual [ 0 ; 2 ]

        unbound TypeVariableBinding.Bound TypeVariableBinding.Unbound parameters
        |> shouldEqual [ 1 ; 3 ]

        unbound TypeVariableBinding.Bound TypeVariableBinding.Bound parameters
        |> shouldEqual []

    [<Test>]
    let ``a parameter built from an unbound variable is not counted`` () : unit =
        [
            TypeDefn.OneDimensionalArrayLowerBoundZero typeVar
            TypeDefn.Byref typeVar
            TypeDefn.Pointer methodVar
            TypeDefn.GenericInstantiation (TypeDefn.PrimitiveType PrimitiveType.Object, ImmutableArray.Create typeVar)
        ]
        |> unbound TypeVariableBinding.Unbound TypeVariableBinding.Unbound
        |> shouldEqual []

    [<Test>]
    let ``a signature of primitives and in-scope variables, and legal arrays, pointers and byrefs of them, loads nothing``
        ()
        : unit
        =
        loadsNothing
            (Some (TypeDefn.OneDimensionalArrayLowerBoundZero typeVar))
            [
                typeVar
                TypeDefn.Byref methodVar
                TypeDefn.Pointer (TypeDefn.PrimitiveType PrimitiveType.Int32)
                TypeDefn.Pinned typeVar
                TypeDefn.PrimitiveType PrimitiveType.String
                TypeDefn.Array (methodVar, 32)
                TypeDefn.Pointer TypeDefn.Void
                TypeDefn.PrimitiveType PrimitiveType.TypedReference
            ]
        |> shouldEqual true

        loadsNothing None [] |> shouldEqual true

    [<Test>]
    let ``a signature naming any other type, an illegal shape, or a variable out of scope, may load something that fails``
        ()
        : unit
        =
        let definition =
            TypeDefn.FromDefinition (
                ResolvedTypeIdentity.ofDefinitionInAssembly
                    "Some, Version=0.0.0.0"
                    (MetadataTokens.TypeDefinitionHandle 2),
                SignatureTypeKind.Class
            )

        let others =
            [
                TypeDefn.GenericTypeParameter 1
                TypeDefn.Byref (TypeDefn.GenericMethodParameter 1)
                definition
                TypeDefn.OneDimensionalArrayLowerBoundZero definition
                modified typeVar
                TypeDefn.GenericInstantiation (definition, ImmutableArray.Create typeVar)
                TypeDefn.Array (typeVar, 33)
                TypeDefn.OneDimensionalArrayLowerBoundZero (TypeDefn.Byref typeVar)
                TypeDefn.OneDimensionalArrayLowerBoundZero (TypeDefn.PrimitiveType PrimitiveType.TypedReference)
                TypeDefn.Pointer (TypeDefn.Byref typeVar)
                TypeDefn.Byref (TypeDefn.Byref typeVar)
            ]

        for other in others do
            loadsNothing None [ typeVar ; other ] |> shouldEqual false
            loadsNothing (Some other) [ typeVar ] |> shouldEqual false

        // A pin is skipped on a parameter, but not on a result.
        loadsNothing (Some (TypeDefn.Pinned (TypeDefn.PrimitiveType PrimitiveType.Int32))) [ typeVar ]
        |> shouldEqual false

    [<Test>]
    let ``each runtime accepts what its JIT imports an unbound variable as`` () : unit =
        UnboundTypeVariableParameter.acceptedArgument EmulatedRuntime.Net10
        |> shouldEqual UnboundTypeVariableArgument.ObjectReference

        UnboundTypeVariableParameter.acceptedArgument EmulatedRuntime.Net11
        |> shouldEqual UnboundTypeVariableArgument.UnboundVariableValue
