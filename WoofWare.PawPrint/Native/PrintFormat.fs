namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Text
open WoofWare.PosixKernel

/// The one argument that `SystemNative_SNPrintF_1I` or `SystemNative_SNPrintF_1S` passes on to
/// `vsnprintf` after its format.
[<RequireQualifiedAccess ; NoComparison>]
type PrintArgument =
    /// A C `int`.
    | Integer of value : int
    /// The bytes of a C string, without its terminator.
    | Text of bytes : ImmutableArray<byte>

/// `vsnprintf`, of a format with at most one conversion.
///
/// CoreLib's callers format what a terminfo string asks for, which has the conversions `d`, `o`, `x`, `X`
/// and `s` alone; `i` and `u` are here beside them.
[<RequireQualifiedAccess>]
module PrintFormat =

    /// The largest width or precision answered.
    let private largest : int = 65535

    type private Conversion =
        {
            LeftJustified : bool
            Signed : bool
            Spaced : bool
            Alternative : bool
            ZeroPadded : bool
            Width : int
            Precision : int option
        }

    let private ascii (text : string) : byte array = Encoding.ASCII.GetBytes text

    /// `body` after `prefix`, padded to the width.
    let private padded (conversion : Conversion) (zeros : bool) (prefix : byte array) (body : byte array) : byte array =
        let missing = max 0 (conversion.Width - prefix.Length - body.Length)

        if conversion.LeftJustified then
            Array.concat [ prefix ; body ; Array.create missing (byte ' ') ]
        elif zeros then
            Array.concat [ prefix ; Array.create missing (byte '0') ; body ]
        else
            Array.concat [ Array.create missing (byte ' ') ; prefix ; body ]

    let private ofInteger (conversion : Conversion) (specifier : char) (value : int) : byte array =
        let digits =
            match specifier with
            | 'd'
            | 'i' -> string<int64> (abs (int64 value))
            | 'u' -> string<uint32> (uint32 value)
            | 'o' -> Convert.ToString (int64 (uint32 value), 8)
            | 'x' -> (uint32 value).ToString "x"
            | _ -> (uint32 value).ToString "X"

        // A zero to no digits is no digits.
        let digits =
            if value = 0 && conversion.Precision = Some 0 then
                ""
            else
                digits

        let digits = digits.PadLeft (Option.defaultValue 1 conversion.Precision, '0')

        let digits =
            if conversion.Alternative && specifier = 'o' && not (digits.StartsWith '0') then
                "0" + digits
            else
                digits

        let prefix =
            match specifier with
            | 'd'
            | 'i' ->
                if value < 0 then "-"
                elif conversion.Signed then "+"
                elif conversion.Spaced then " "
                else ""
            | 'x' when conversion.Alternative && value <> 0 -> "0x"
            | 'X' when conversion.Alternative && value <> 0 -> "0X"
            | _ -> ""

        padded conversion (conversion.ZeroPadded && conversion.Precision.IsNone) (ascii prefix) (ascii digits)

    let private ofText
        (flavour : SimulatedUnixFlavour)
        (conversion : Conversion)
        (bytes : ImmutableArray<byte>)
        : byte array
        =
        let body =
            match conversion.Precision with
            | Some precision when precision < bytes.Length -> bytes.AsSpan(0, precision).ToArray ()
            | Some _
            | None -> Seq.toArray bytes

        // C leaves `0` undefined here. Measured: Darwin's C library pads with zeros, and glibc and musl with
        // spaces.
        let zeros =
            conversion.ZeroPadded
            && (
                match flavour with
                | SimulatedUnixFlavour.Darwin -> true
                | SimulatedUnixFlavour.Linux -> false
            )

        padded conversion zeros Array.empty body

    /// All that `format`, without its terminator, and `argument` come to, before it is cut to a buffer; or
    /// why this has no answer for them.
    ///
    /// No answer: a second conversion, which would read an argument that was not passed; a conversion that is
    /// not of `argument`'s type; and a width, a precision or a length modifier outside what this handles.
    let format
        (flavour : SimulatedUnixFlavour)
        (format : ImmutableArray<byte>)
        (argument : PrintArgument)
        : Result<ImmutableArray<byte>, string>
        =
        let at (index : int) : char =
            if index < format.Length then
                char format.[index]
            else
                '\000'

        let rec number (index : int) (value : int) : int * int =
            let c = at index

            if Char.IsAsciiDigit c then
                number (index + 1) (min (largest + 1) (value * 10 + int c - int '0'))
            else
                value, index

        let rec flags (index : int) (conversion : Conversion) : Conversion * int =
            match at index with
            | '-' ->
                flags
                    (index + 1)
                    { conversion with
                        LeftJustified = true
                    }
            | '+' ->
                flags
                    (index + 1)
                    { conversion with
                        Signed = true
                    }
            | ' ' ->
                flags
                    (index + 1)
                    { conversion with
                        Spaced = true
                    }
            | '#' ->
                flags
                    (index + 1)
                    { conversion with
                        Alternative = true
                    }
            | '0' ->
                flags
                    (index + 1)
                    { conversion with
                        ZeroPadded = true
                    }
            | _ -> conversion, index

        let written = ImmutableArray.CreateBuilder<byte> ()

        let rec from (index : int) (converted : bool) : Result<ImmutableArray<byte>, string> =
            if index = format.Length then
                Ok (written.ToImmutable ())
            elif at index <> '%' then
                written.Add format.[index]
                from (index + 1) converted
            elif at (index + 1) = '%' then
                written.Add (byte '%')
                from (index + 2) converted
            elif converted then
                Error "it has a second conversion, and the call passes one argument"
            else

            let conversion, index =
                flags
                    (index + 1)
                    {
                        LeftJustified = false
                        Signed = false
                        Spaced = false
                        Alternative = false
                        ZeroPadded = false
                        Width = 0
                        Precision = None
                    }

            let width, index = number index 0

            let precision, index =
                if at index = '.' then
                    let precision, index = number (index + 1) 0
                    Some precision, index
                else
                    None, index

            let conversion =
                { conversion with
                    Width = width
                    Precision = precision
                }

            if width > largest || Option.defaultValue 0 precision > largest then
                Error $"it has a width or a precision of more than %d{largest}"
            else

            match at index, argument with
            | ('d' | 'i' | 'u' | 'o' | 'x' | 'X') as specifier, PrintArgument.Integer value ->
                written.AddRange (ofInteger conversion specifier value)
                from (index + 1) true
            | 's', PrintArgument.Text bytes ->
                written.AddRange (ofText flavour conversion bytes)
                from (index + 1) true
            | ('d' | 'i' | 'u' | 'o' | 'x' | 'X'), PrintArgument.Text _ ->
                Error "it converts an integer, and the call passes a string"
            | 's', PrintArgument.Integer _ -> Error "it converts a string, and the call passes an integer"
            | _ -> Error $"it has a conversion that is not d, i, u, o, x, X or s, at byte %d{index}"

        from 0 false

    /// What `vsnprintf` stores of `text` in a buffer of `size` bytes: as much as fits before a NUL, or nothing
    /// in a buffer of none.
    let stored (size : int) (text : ImmutableArray<byte>) : ImmutableArray<byte> =
        if size = 0 then
            ImmutableArray.Empty
        else
            ImmutableArray.Create(text, 0, min text.Length (size - 1)).Add 0uy
