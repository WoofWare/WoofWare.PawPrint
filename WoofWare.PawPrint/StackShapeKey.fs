namespace WoofWare.PawPrint

open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335

/// Which method a stack-shape analysis describes. A body read from a PE image is analysed per
/// instantiation and per `MethodDesc` of its row, as CoreCLR compiles it: an argument of type `T`
/// is a float32 in `M<float>` and something else in `M<int>`, and an async variant's signature is
/// not its ordinary variant's, and the analysis must see the difference. A minted dynamic method is
/// its own.
[<RequireQualifiedAccess>]
type StackShapeKey =
    | Metadata of
        assemblyFullName : string *
        methodRow : int *
        variant : MethodVariant *
        typeGenerics : ConcreteTypeHandle list *
        methodGenerics : ConcreteTypeHandle list
    | Dynamic of DynamicMethodHandle

[<RequireQualifiedAccess>]
module StackShapeKey =

    /// The analysis's key for a method, or `None` for a body the interpreter synthesises itself:
    /// the marshal stub keeps conversion results on its stack between re-entries, and the entry
    /// placeholder is not a guest body at all.
    let ofMethod
        (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        : StackShapeKey option
        =
        match method with
        | MethodInfo.Metadata (_, facts, variant) ->
            let row =
                MetadataTokens.GetRowNumber (MethodDefinitionHandle.op_Implicit facts.Handle : EntityHandle)

            Some (
                StackShapeKey.Metadata (
                    method.DeclaringAssemblyFullName,
                    row,
                    variant,
                    List.ofSeq method.DeclaringTypeGenerics,
                    List.ofSeq method.Generics
                )
            )
        | MethodInfo.Synthesised (_, SynthesisedMethod.DynamicMethod handle) -> Some (StackShapeKey.Dynamic handle)
        | MethodInfo.Synthesised (_, SynthesisedMethod.StructMarshalStub)
        | MethodInfo.Synthesised (_, SynthesisedMethod.MulticastDelegateInvokeStub) -> None

    /// The analysis's key for a method whose frame runs IL. Every such method has one: the methods
    /// `ofMethod` gives no key are the runtime's own stubs, whose bodies are not IL.
    let ofIlMethod (method : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>) : StackShapeKey =
        match ofMethod method with
        | Some key -> key
        | None ->
            failwith
                $"BUG: a frame of %O{method} runs IL, but the method has no stack-shape key; only the runtime's own stubs have none, and they run no IL"
