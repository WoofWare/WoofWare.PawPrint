namespace WoofWare.PawPrint

open System.Reflection

/// COM vtable-gap markers: rows of the MethodDef table that name empty slots in a COM interface's vtable
/// rather than declare a method. CoreCLR skips them (`EnumerateClassMethods`, methodtablebuilder.cpp).
[<RequireQualifiedAccess>]
module internal VtableGap =

    [<Literal>]
    let private Prefix = "_VtblGap"

    /// Whether CoreCLR takes a row with these attributes and this name for a marker.
    let isMarker (attributes : MethodAttributes) (name : string) : bool =
        attributes.HasFlag MethodAttributes.RTSpecialName
        && name.StartsWith (Prefix, System.StringComparison.Ordinal)

    /// Whether the name of a marker is `_VtblGap`, then optional digits, then optionally `_` and at least one
    /// digit. CoreCLR refuses to load a type with a marker called anything else.
    let isWellFormed (name : string) : bool =
        let suffix = name.Substring Prefix.Length
        let afterLeadingDigits = suffix.TrimStart [| '0' .. '9' |]

        if afterLeadingDigits = "" then
            // "_VtblGap" or "_VtblGap<n>": a single empty slot, or the count-less form.
            true
        elif afterLeadingDigits.[0] <> '_' then
            false
        else
            let count = afterLeadingDigits.Substring 1
            count <> "" && count |> Seq.forall System.Char.IsAsciiDigit
