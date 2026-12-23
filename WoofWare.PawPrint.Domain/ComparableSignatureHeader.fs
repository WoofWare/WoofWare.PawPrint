namespace WoofWare.PawPrint

open System
open System.Reflection.Metadata

[<CustomEquality>]
[<CustomComparison>]
type ComparableSignatureHeader =
    private
        {
            _Inner : SignatureHeader
        }

    member this.Get = this._Inner

    override this.Equals (other : obj) =
        match other with
        | :? ComparableSignatureHeader as other -> this._Inner.RawValue = other._Inner.RawValue
        | _ -> false

    override this.GetHashCode () = this._Inner.RawValue.GetHashCode ()

    interface IComparable<ComparableSignatureHeader> with
        member this.CompareTo (other : ComparableSignatureHeader) =
            this._Inner.RawValue.CompareTo other._Inner.RawValue

    interface IComparable with
        member this.CompareTo (other : obj) =
            match other with
            | :? ComparableSignatureHeader as other -> (this :> IComparable<ComparableSignatureHeader>).CompareTo other
            | _ -> failwith "invalid comparison"

    static member Make x : ComparableSignatureHeader =
        {
            _Inner = x
        }

    /// The header by which a function pointer spelled with this one is identified as a *type*.
    ///
    /// The C, STDCALL, THISCALL and FASTCALL conventions all become UNMANAGED, so
    /// `delegate* unmanaged[Cdecl]<void>` and `delegate* unmanaged[Stdcall]<void>` are one type. Every
    /// other convention, and every flag, is unchanged; a managed function pointer stays distinct. This
    /// is CoreCLR's `NormalizeFnPtrCallingConvention` (vm/siginfo.cpp).
    ///
    /// Only for a type's identity: a signature compared as metadata, or a call site whose convention is
    /// to be obeyed, needs the header as spelled.
    member this.ForFunctionPointerType : ComparableSignatureHeader =
        match this._Inner.CallingConvention with
        | SignatureCallingConvention.CDecl
        | SignatureCallingConvention.StdCall
        | SignatureCallingConvention.ThisCall
        | SignatureCallingConvention.FastCall ->
            let flags = this._Inner.RawValue &&& ~~~SignatureHeader.CallingConventionOrKindMask

            SignatureHeader (flags ||| byte SignatureCallingConvention.Unmanaged)
            |> ComparableSignatureHeader.Make
        | _ -> this
