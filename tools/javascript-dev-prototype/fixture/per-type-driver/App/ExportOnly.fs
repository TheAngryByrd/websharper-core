namespace PerTypeApp

open WebSharper
open PerTypeLibrary

[<JavaScript>]
module Client =
    let exported () = Greeting.Message()
