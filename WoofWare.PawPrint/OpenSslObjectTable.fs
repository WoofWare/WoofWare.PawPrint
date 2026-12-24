namespace WoofWare.PawPrint

/// The live objects of one C type that the emulated OpenSSL shim has allocated for the guest, keyed
/// by the handle the guest holds.
///
/// `'handle` identifies the C type and formats as an object of it, so that the failures below name
/// both.
type OpenSslObjectTable<'handle, 'object when 'handle : comparison> =
    private
        {
            NextHandle : int64
            Objects : Map<'handle, 'object>
        }

[<RequireQualifiedAccess>]
module OpenSslObjectTable =
    let empty () : OpenSslObjectTable<'handle, 'object> =
        {
            // From 1, so that the guest never holds a handle numbered 0, which reads as a null
            // pointer.
            NextHandle = 1L
            Objects = Map.empty
        }

    /// Allocate `object`, under a handle that no other object in this table has had or will have.
    /// `toHandle` must be injective, and the same on every call for one table.
    let add
        (toHandle : int64 -> 'handle)
        (object : 'object)
        (table : OpenSslObjectTable<'handle, 'object>)
        : 'handle * OpenSslObjectTable<'handle, 'object>
        =
        let handle = toHandle table.NextHandle

        let table =
            {
                NextHandle = table.NextHandle + 1L
                Objects = table.Objects |> Map.add handle object
            }

        handle, table

    /// The object behind `handle`. Fails, naming `operation` and the handle, for a handle this
    /// table never allocated or has since freed: on a real run that is a use of freed or invented
    /// memory.
    let get (operation : string) (handle : 'handle) (table : OpenSslObjectTable<'handle, 'object>) : 'object =
        match table.Objects |> Map.tryFind handle with
        | Some object -> object
        | None ->
            failwith
                $"%s{operation}: %O{handle} is not live: the OpenSSL shim never allocated it, or has since freed it. A real run would read freed or invented memory here."

    /// Replace the object behind `handle`, which must be live.
    let set
        (operation : string)
        (handle : 'handle)
        (object : 'object)
        (table : OpenSslObjectTable<'handle, 'object>)
        : OpenSslObjectTable<'handle, 'object>
        =
        // Existence is checked first so that a store to a dead handle fails the same way a read
        // does, rather than resurrecting it.
        get operation handle table |> ignore<'object>

        { table with
            Objects = table.Objects |> Map.add handle object
        }

    /// Free the object behind `handle`. Fails for a handle that is not live: that is a double free.
    let remove
        (operation : string)
        (handle : 'handle)
        (table : OpenSslObjectTable<'handle, 'object>)
        : OpenSslObjectTable<'handle, 'object>
        =
        get operation handle table |> ignore<'object>

        { table with
            Objects = table.Objects |> Map.remove handle
        }

    /// Whether `handle` names an object that has been allocated and not yet freed.
    let isLive (handle : 'handle) (table : OpenSslObjectTable<'handle, 'object>) : bool =
        table.Objects |> Map.containsKey handle

    /// How many objects have been allocated and not yet freed.
    let count (table : OpenSslObjectTable<'handle, 'object>) : int = table.Objects.Count
