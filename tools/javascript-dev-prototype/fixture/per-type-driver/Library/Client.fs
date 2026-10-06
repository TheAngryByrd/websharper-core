namespace PerTypeLibrary

open WebSharper

[<JavaScript>]
type Greeting =
    static member Message() : string = "baseline-message"
