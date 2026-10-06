namespace BundleLibrary

open WebSharper

type PublicState = { Text: string }

[<JavaScript>]
type Greeting =
    static member Message() : string = "baseline-message"
