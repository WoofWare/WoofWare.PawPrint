namespace WoofWare.PawPrint

open System.Collections.Immutable
open Microsoft.Extensions.Logging

/// The call CoreCLR's VM makes into CoreLib to resolve a type's reflection name
/// (`GetTypeHelper`, vm/typeparse.cpp).
[<RequireQualifiedAccess>]
module internal TypeNameResolverCall =

    /// <summary>
    /// Call CoreLib's <c>TypeNameResolver.GetTypeHelper</c> from the active frame of
    /// <c>thread</c>, throwing for a name that does not resolve and not requiring it to be
    /// assembly-qualified. The <c>RuntimeType</c> it answers is pushed to that frame's evaluation
    /// stack when it returns, and what it throws propagates out of the frame.
    /// </summary>
    /// <param name="operation">What needs the name, for messages.</param>
    /// <param name="loggerFactory">Logging.</param>
    /// <param name="baseClassTypes">The well-known types.</param>
    /// <param name="thread">The thread to call on.</param>
    /// <param name="typeName">The name. The empty one is the guest's <c>TypeLoadException</c>.</param>
    /// <param name="requestingAssembly">
    /// The <c>RuntimeAssembly</c> an unqualified name means a type of.
    /// </param>
    /// <param name="unsafeAccessorMethod">
    /// The accessor whose type parameters the name may spell, or zero for none.
    /// </param>
    /// <param name="state">The state to call from.</param>
    let getTypeHelper
        (operation : string)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (typeName : string)
        (requestingAssembly : ManagedHeapAddress)
        (unsafeAccessorMethod : NativeIntSource)
        (state : IlMachineState)
        : IlMachineState * IlMachineStateExecution.CallCommitment
        =
        let resolverType =
            baseClassTypes.Corelib.TryGetTopLevelTypeDef "System.Reflection" "TypeNameResolver"
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: CoreLib defines no System.Reflection.TypeNameResolver"
            )

        // The overload over a span, which the VM's own entry point forwards to on both .NET 10 and
        // .NET 11 (where that entry point became `[UnmanagedCallersOnly]`).
        let resolverMethod =
            resolverType.Methods
            |> List.filter (fun m ->
                m.Name = "GetTypeHelper"
                && m.IsStatic
                && (
                    match m.Signature.ParameterTypes with
                    | [ TypeDefn.GenericInstantiation _
                        _
                        TypeDefn.PrimitiveType PrimitiveType.Boolean
                        TypeDefn.PrimitiveType PrimitiveType.Boolean
                        TypeDefn.PrimitiveType PrimitiveType.IntPtr ] -> true
                    | _ -> false
                )
            )
            |> function
                | [ m ] -> m
                | ms ->
                    failwith
                        $"%s{operation}: expected exactly one TypeNameResolver.GetTypeHelper(ReadOnlySpan<char>, RuntimeAssembly, bool, bool, IntPtr) in CoreLib, found %d{ms.Length}"

        let state, concretized =
            ExecutionConcretization.concretizeMethodWithAllGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                resolverMethod
                ImmutableArray.Empty
                state

        let resolver, _ = BindingStop.bound concretized

        let nameAddr, state =
            IlMachineState.allocateManagedString loggerFactory baseClassTypes typeName state

        let span, state =
            match IlMachineState.cliTypeZeroOfHandle state baseClassTypes resolver.Signature.ParameterTypes.[0] with
            | CliType.ValueType span, state -> span, state
            | other, _ -> failwith $"BUG: %s{operation}: ReadOnlySpan<char> zeroed to %O{other}"

        let referenceField =
            IlMachineState.requiredOwnInstanceFieldId state span.Declared "_reference"

        let lengthField =
            IlMachineState.requiredOwnInstanceFieldId state span.Declared "_length"

        let firstChar =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.StringCharAt (nameAddr, 0)
                    Projections = []
                }

        let span =
            span
            |> CliValueType.WithFieldSetById
                referenceField
                (EvalStackValue.toCliTypeCoerced
                    (CliValueType.DereferenceFieldById referenceField span)
                    (EvalStackValue.ManagedPointer firstChar))
            |> CliValueType.WithFieldSetById
                lengthField
                (EvalStackValue.toCliTypeCoerced
                    (CliValueType.DereferenceFieldById lengthField span)
                    (EvalStackValue.Int32 (Int32Source.Verbatim typeName.Length)))

        let state =
            state
            |> IlMachineState.pushToEvalStack (CliType.ValueType span) thread
            |> IlMachineState.pushToEvalStack (CliType.ObjectRef (Some requestingAssembly)) thread
            |> IlMachineState.pushToEvalStack (CliType.ofBool true) thread // throwOnError
            |> IlMachineState.pushToEvalStack (CliType.ofBool false) thread // requireAssemblyQualifiedName
            |> IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.NativeInt unsafeAccessorMethod)) thread

        IlMachineStateExecution.callMethodWithCommitment
            loggerFactory
            baseClassTypes
            None
            ConstructionState.NotConstructing
            IlMachineStateExecution.CallDispatch.Direct
            false
            false // the calling frame has no IL to advance through
            IlMachineStateExecution.CallSiteTransition.StaysCooperative
            resolver.Generics
            resolver
            thread
            state.ThreadState.[thread]
            None
            ReturnValueDisposition.PushToCaller
            ExceptionEscape.Propagate
            None
            state
