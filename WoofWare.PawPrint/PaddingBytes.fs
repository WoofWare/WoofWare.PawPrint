namespace WoofWare.PawPrint

open System

/// The bytes of a value type's storage which are not in any of its fields: a full-size image of the
/// value, in which only the positions no field covers mean anything.
///
/// Such a byte is almost always a number. It can also be only named (see
/// <see cref="UInt8Source" />), when the value was put together from the bytes of a pointer or a
/// reference and one of them fell in padding.
type PaddingBytes =
    private
        {
            /// Zero wherever `Names` has the byte.
            Numbers : byte[]
            /// The bytes which have no number. Never holds a `UInt8Source.Verbatim`, so that equal
            /// images are equal values.
            Names : Map<int, UInt8Source>
        }

[<RequireQualifiedAccess>]
module PaddingBytes =
    let zero (size : int) : PaddingBytes =
        {
            Numbers = Array.zeroCreate<byte> size
            Names = Map.empty
        }

    let ofNumbers (bytes : byte[]) : PaddingBytes =
        {
            Numbers = Array.copy bytes
            Names = Map.empty
        }

    let length (padding : PaddingBytes) : int = padding.Numbers.Length

    /// `padding` with the bytes from `offset` replaced by `bytes`.
    let withBytes (offset : int) (bytes : UInt8Source[]) (padding : PaddingBytes) : PaddingBytes =
        let numbers = Array.copy padding.Numbers

        let names =
            (padding.Names, Array.indexed bytes)
            ||> Array.fold (fun names (i, byte) ->
                match UInt8Source.tryValue byte with
                | ValueSome number ->
                    numbers.[offset + i] <- number
                    Map.remove (offset + i) names
                | ValueNone ->
                    numbers.[offset + i] <- 0uy
                    Map.add (offset + i) byte names
            )

        {
            Numbers = numbers
            Names = names
        }

    let ofNamedBytes (bytes : UInt8Source[]) : PaddingBytes = zero bytes.Length |> withBytes 0 bytes

    /// `padding` with the `count` bytes from `offset` zeroed.
    let withZeros (offset : int) (count : int) (padding : PaddingBytes) : PaddingBytes =
        let numbers = Array.copy padding.Numbers
        Array.Clear (numbers, offset, count)

        {
            Numbers = numbers
            Names =
                if padding.Names.IsEmpty then
                    padding.Names
                else
                    padding.Names |> Map.filter (fun at _ -> at < offset || offset + count <= at)
        }

    /// The byte at `offset`: its number, or its name.
    let item (offset : int) (padding : PaddingBytes) : UInt8Source =
        match padding.Names.TryFind offset with
        | Some name -> name
        | None -> UInt8Source.Verbatim padding.Numbers.[offset]

    /// The lowest byte which has no number.
    let tryFirstNamed (padding : PaddingBytes) : UInt8Source option =
        padding.Names |> Map.tryPick (fun _ name -> Some name)

    /// A fresh array of the `count` bytes from `offset`, which must all have numbers: a caller with
    /// no way to express a name must not be given a number in its place.
    let numbersAt (operation : string) (offset : int) (count : int) (padding : PaddingBytes) : byte[] =
        if not padding.Names.IsEmpty then
            padding.Names
            |> Map.iter (fun at name ->
                if offset <= at && at < offset + count then
                    failwith
                        $"%s{operation}: byte %d{at} is padding holding %O{name}, which has a name but no numeric value"
            )

        Array.sub padding.Numbers offset count
