namespace WoofWare.PawPrint

/// How far back deflate data may refer: a power of two of bytes, from 256 to 32,768.
type WindowBits =
    private
        {
            Exponent : int
        }

    override this.ToString () : string = $"%d{1 <<< this.Exponent} bytes"

[<RequireQualifiedAccess>]
module WindowBits =
    /// The window of `1 <<< exponent` bytes, or `None` if `exponent` is not from 8 to 15.
    let tryCreate (exponent : int) : WindowBits option =
        if exponent >= 8 && exponent <= 15 then
            Some
                {
                    Exponent = exponent
                }
        else
            None

    /// The smallest, of 256 bytes.
    let smallest : WindowBits =
        {
            Exponent = 8
        }

    /// The largest, of 32,768 bytes, which can read any deflate data.
    let largest : WindowBits =
        {
            Exponent = 15
        }

    /// The base-two logarithm of the window's size.
    let exponent (window : WindowBits) : int = window.Exponent
