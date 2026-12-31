namespace WoofWare.PawPrint

open System.Collections.Immutable

/// Where a type was named, on a walk from a value type to the types of the fields it holds, and on into
/// their fields: what `ByValueNesting` needs to know to tell whether the walk will end.
[<NoEquality>]
[<NoComparison>]
type ByValuePosition =
    private
        {
            /// The generic definitions whose fields the walk was following when it met this type's name. The
            /// walk came here from each of them without using what its type arguments are, so it comes
            /// here from every instantiation of them.
            _Within : Set<ResolvedTypeIdentity>
            /// The position of each type argument, or empty if they were named outside the walk.
            _Arguments : ImmutableArray<ByValuePosition>
        }

/// Whether a value type holds a value of its own definition, whatever its type arguments are, so that no
/// instantiation of it has a size.
///
/// Watching for a type the walk has already met is not enough. `struct S<T> { S<S<T>> Next; }` names a
/// new instantiation at every step, so a walk that watches only for that never ends. Nor is it enough
/// to watch for a definition: `Holder<Holder<int>>` is legal, though the walk meets `Holder` twice,
/// because the second came from the first's type argument.
[<RequireQualifiedAccess>]
module ByValueNesting =

    /// The position of a type the walk starts from.
    let start : ByValuePosition =
        {
            _Within = Set.empty
            _Arguments = ImmutableArray.Empty
        }

    /// The position of the type of a field, whose signature is `fieldType`, that an instantiation of
    /// `declaring` at `position` holds.
    let field
        (declaring : ConcreteType<'argument>)
        (position : ByValuePosition)
        (fieldType : TypeDefn)
        : ByValuePosition
        =
        // Endless nesting that never repeats an instantiation goes through a generic definition, so no
        // other need be remembered.
        let within =
            if declaring.Generics.IsEmpty then
                position._Within
            else
                Set.add declaring.Identity position._Within

        let rec go (signature : TypeDefn) : ByValuePosition =
            match signature with
            | TypeDefn.Modified modified -> go modified.Unmodified
            | TypeDefn.Pinned element -> go element
            | TypeDefn.GenericTypeParameter index ->
                if position._Arguments.IsEmpty then
                    start
                else
                    position._Arguments.[index]
            | TypeDefn.GenericInstantiation (_, arguments) ->
                {
                    _Within = within
                    _Arguments = arguments |> ImmutableArray.map go
                }
            // A type with no arguments, or one, such as an array, which holds nothing by value.
            | _ ->
                {
                    _Within = within
                    _Arguments = ImmutableArray.Empty
                }

        go fieldType

    /// Whether `ty`, a value type at `position`, is of a definition that holds a value of itself whatever its
    /// type arguments are. The walk ends if it follows no such type, and no type it has met before.
    let isEndless (ty : ConcreteType<'argument>) (position : ByValuePosition) : bool =
        Set.contains ty.Identity position._Within

    /// Why a walk refuses `ty`, a value of which holds another value of the same definition without end.
    let refusal (ty : ConcreteType<'argument>) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic =
                    $"a value of %s{ty.Namespace}.%s{ty.Name} holds another by value, and that one another, without end, so it would have no size; CoreCLR refuses to load such a type with TypeLoadException, which PawPrint does not model"
            }
