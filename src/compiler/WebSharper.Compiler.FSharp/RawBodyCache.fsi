module WebSharper.Compiler.FSharp.RawBodyCache

open WebSharper.Core.AST

type SourceSnapshot =
    { FileName: string
      ContentHash: string }

type Statistics =
    { Hits: int
      Misses: int
      Captured: int
      Rejected: int }

type internal BodyKey =
    { DeclaringType: TypeDefinition
      Method: Method }

[<Sealed>]
type Attempt =
    member Statistics: Statistics
    member Commit: unit -> unit
    member Discard: unit -> unit
    member internal TryReplay: fileName: string * key: BodyKey * parameters: Id list -> Expression option
    member internal Capture: fileName: string * key: BodyKey * parameters: Id list * body: Expression -> bool
    member internal Reject: unit -> unit

type Session =
    new: unit -> Session
    member BeginAttempt: contextKey: string * sources: SourceSnapshot list * unchangedPrefixLength: int -> Attempt
