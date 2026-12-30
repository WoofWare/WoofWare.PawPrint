namespace WoofWare.PawPrint

/// How deep a walk over the fields a value type holds by value goes before it gives up.
///
/// `struct S<T> { S<S<T>> Next; }` names a new instantiation at every step, so a walk that stops only
/// at a type it has seen never ends. C# refuses to compile such a struct, and CoreCLR refuses to load
/// it, but its metadata can be written.
[<RequireQualifiedAccess>]
module ByValueNesting =

    /// The most value types PawPrint follows from one to the next through their fields, the outermost
    /// included. CoreCLR has no such limit: it lays out much deeper types that do end.
    [<Literal>]
    let Limit = 256

    /// Why the walk refuses `description`, which it reached at more than `Limit` deep.
    let refusal (description : string) : TypeBindingFailure =
        TypeBindingFailure.Unmodelled
            {
                Diagnostic =
                    $"%s{description} is a field of a field, and so on, more than %d{Limit} value types deep; PawPrint follows no further. CoreCLR refuses to load the outermost type, with TypeLoadException, if the nesting never ends"
            }
