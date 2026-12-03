namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.Reflection.Metadata
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `UnboundTypeVariableParameter`, on signatures no compiler emits and `Reflection.Emit` cannot
/// fabricate: modified and pinned parameters, and variables past the end of a declaration's list.
/// `TestFabricatedUnboundTypeVariableParameter` checks the rule against the real runtime.
[<TestFixture>]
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

    /// `G<T>.M<U>(parameters)`, named with the declaring type's variables and the method's bound as
    /// given, each list one long.
    let private unbound
        (declaringType : TypeVariableBinding)
        (method : TypeVariableBinding)
        (returns : TypeDefn option)
        (parameters : TypeDefn list)
        : UnboundParameters
        =
        UnboundTypeVariableParameter.parameters declaringType 1 method 1 (signature returns parameters)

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

        unbound TypeVariableBinding.Unbound TypeVariableBinding.Unbound None parameters
        |> shouldEqual (UnboundParameters.At [ 0 ; 1 ; 2 ; 3 ])

        unbound TypeVariableBinding.Unbound TypeVariableBinding.Bound None parameters
        |> shouldEqual (UnboundParameters.At [ 0 ; 2 ])

        unbound TypeVariableBinding.Bound TypeVariableBinding.Unbound None parameters
        |> shouldEqual (UnboundParameters.At [ 1 ; 3 ])

        unbound TypeVariableBinding.Bound TypeVariableBinding.Bound None parameters
        |> shouldEqual (UnboundParameters.At [])

    [<Test>]
    let ``a parameter or result built from an unbound variable is not counted`` () : unit =
        let parameters =
            [
                TypeDefn.OneDimensionalArrayLowerBoundZero typeVar
                TypeDefn.Byref typeVar
                TypeDefn.Pointer methodVar
                TypeDefn.GenericInstantiation (
                    TypeDefn.PrimitiveType PrimitiveType.Object,
                    ImmutableArray.Create typeVar
                )
            ]

        unbound TypeVariableBinding.Unbound TypeVariableBinding.Unbound (Some typeVar) parameters
        |> shouldEqual (UnboundParameters.At [])

    [<Test>]
    let ``a variable past the end of its declaration's list is out of scope, wherever it is`` () : unit =
        let pastTheEnd = TypeDefn.GenericTypeParameter 1
        let methodPastTheEnd = TypeDefn.GenericMethodParameter 1

        for binding in [ TypeVariableBinding.Bound ; TypeVariableBinding.Unbound ] do
            unbound binding binding None [ typeVar ; pastTheEnd ]
            |> shouldEqual UnboundParameters.OutOfScopeVariable

            unbound binding binding None [ TypeDefn.OneDimensionalArrayLowerBoundZero methodPastTheEnd ]
            |> shouldEqual UnboundParameters.OutOfScopeVariable

            unbound binding binding (Some pastTheEnd) [ typeVar ]
            |> shouldEqual UnboundParameters.OutOfScopeVariable

    [<Test>]
    let ``each runtime accepts what its JIT imports an unbound variable as`` () : unit =
        UnboundTypeVariableParameter.acceptedArgument EmulatedRuntime.Net10
        |> shouldEqual UnboundTypeVariableArgument.ObjectReferenceOnly

        UnboundTypeVariableParameter.acceptedArgument EmulatedRuntime.Net11
        |> shouldEqual UnboundTypeVariableArgument.NoArgument
