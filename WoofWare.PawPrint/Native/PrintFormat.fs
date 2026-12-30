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

/// What a format reads of the argument after it.
[<RequireQualifiedAccess>]
type PrintOperand =
    /// It has no conversion.
    | Nothing
    | Integer
    /// A string, up to its terminator or to `limit` bytes, whichever is first.
    | Text of limit : int option

type private PrintConversion =
    {
        LeftJustified : bool
        Signed : bool
        Spaced : bool
        Alternative : bool
        ZeroPadded : bool
        Width : int
        Precision : int option
        /// One of `d`, `i`, `u`, `o`, `x`, `X` and `s`.
        Specifier : char
    }

/// A format with at most one conversion.
type ParsedPrintFormat =
    private
        {
            Before : ImmutableArray<byte>
            Conversion : PrintConversion option
            /// Empty if there is no conversion.
            After : ImmutableArray<byte>
        }

/// `vsnprintf`, of a format with at most one conversion.
///
/// CoreLib's callers format what a terminfo string asks for, which has the conversions `d`, `o`, `x`, `X`
/// and `s` alone; `i` and `u` are here beside them.
[<RequireQualifiedAccess>]
module PrintFormat =

    /// The largest width or precision answered.
    let private largest : int = 65535

    let private ascii (text : string) : byte array = Encoding.ASCII.GetBytes text

    /// `body` after `prefix`, padded to the width.
    let private padded
        (conversion : PrintConversion)
        (zeros : bool)
        (prefix : byte array)
        (body : byte array)
        : byte array
        =
        let missing = max 0 (conversion.Width - prefix.Length - body.Length)

        if conversion.LeftJustified then
            Array.concat [ prefix ; body ; Array.create missing (byte ' ') ]
        elif zeros then
            Array.concat [ prefix ; Array.create missing (byte '0') ; body ]
        else
            Array.concat [ Array.create missing (byte ' ') ; prefix ; body ]

    let private ofInteger (conversion : PrintConversion) (value : int) : byte array =
        let specifier = conversion.Specifier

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
        (conversion : PrintConversion)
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

    /// `format`, without its terminator; or why this has no answer for it: a second conversion, which would
    /// read an argument that was not passed; and a conversion, a width, a precision or a length modifier
    /// outside what this handles.
    let parse (format : ImmutableArray<byte>) : Result<ParsedPrintFormat, string> =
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

        let rec flags (index : int) (conversion : PrintConversion) : PrintConversion * int =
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

        /// The text from `index` to the next conversion, with the index of that conversion's `%`, or of the end.
        let text (index : int) : ImmutableArray<byte> * int =
            let found = ImmutableArray.CreateBuilder<byte> ()

            let rec from (index : int) : int =
                if index = format.Length then
                    index
                elif at index <> '%' then
                    found.Add format.[index]
                    from (index + 1)
                elif at (index + 1) = '%' then
                    found.Add (byte '%')
                    from (index + 2)
                else
                    index

            let index = from index
            found.ToImmutable (), index

        let before, index = text 0

        if index = format.Length then
            Ok
                {
                    Before = before
                    Conversion = None
                    After = ImmutableArray.Empty
                }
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
                    Specifier = '\000'
                }

        let width, index = number index 0

        let precision, index =
            if at index = '.' then
                let precision, index = number (index + 1) 0
                Some precision, index
            else
                None, index

        if width > largest || Option.defaultValue 0 precision > largest then
            Error $"it has a width or a precision of more than %d{largest}"
        else

        match at index with
        | 'd'
        | 'i'
        | 'u'
        | 'o'
        | 'x'
        | 'X'
        | 's' ->
            let after, ending = text (index + 1)

            if ending <> format.Length then
                Error "it has a second conversion, and the call passes one argument"
            else
                Ok
                    {
                        Before = before
                        Conversion =
                            Some
                                { conversion with
                                    Width = width
                                    Precision = precision
                                    Specifier = at index
                                }
                        After = after
                    }
        | _ -> Error $"it has a conversion that is not d, i, u, o, x, X or s, at byte %d{index}"

    let operand (format : ParsedPrintFormat) : PrintOperand =
        match format.Conversion with
        | None -> PrintOperand.Nothing
        | Some conversion when conversion.Specifier = 's' -> PrintOperand.Text conversion.Precision
        | Some _ -> PrintOperand.Integer

    /// All that `format` and `argument` come to, before it is cut to a buffer; or why this has no answer:
    /// `argument` is not of the type that `format` converts.
    let render
        (flavour : SimulatedUnixFlavour)
        (format : ParsedPrintFormat)
        (argument : PrintArgument)
        : Result<ImmutableArray<byte>, string>
        =
        match format.Conversion, argument with
        | None, _ -> Ok format.Before
        | Some conversion, PrintArgument.Text bytes when conversion.Specifier = 's' ->
            Ok (format.Before.AddRange(ofText flavour conversion bytes).AddRange format.After)
        | Some conversion, PrintArgument.Integer value when conversion.Specifier <> 's' ->
            Ok (format.Before.AddRange(ofInteger conversion value).AddRange format.After)
        | Some _, PrintArgument.Text _ -> Error "it converts an integer, and the call passes a string"
        | Some _, PrintArgument.Integer _ -> Error "it converts a string, and the call passes an integer"

    /// What `vsnprintf` stores of `text` in a buffer of `size` bytes: as much as fits before a NUL, or nothing
    /// in a buffer of none.
    let stored (size : int) (text : ImmutableArray<byte>) : ImmutableArray<byte> =
        if size = 0 then
            ImmutableArray.Empty
        else
            ImmutableArray.Create(text, 0, min text.Length (size - 1)).Add 0uy
