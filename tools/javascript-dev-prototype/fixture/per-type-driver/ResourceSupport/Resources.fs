namespace PerTypeResourceSupport

open WebSharper

module R = WebSharper.Core.Resources

type AlphaResource() =
    interface R.IResource with
        member _.Render _ =
            fun writer ->
                (writer R.Meta).Write("<meta name=\"per-type-resource\" content=\"alpha\" />")

type BetaResource() =
    interface R.IResource with
        member _.Render _ =
            fun writer ->
                (writer R.Meta).Write("<meta name=\"per-type-resource\" content=\"beta\" />")

[<JavaScript; Require(typeof<AlphaResource>)>]
type Alpha =
    static member Value() = "-resource"

[<JavaScript; Require(typeof<BetaResource>)>]
type Beta =
    static member Value() = "-resource"
