module WebSharper.Compiler.FSharp.RawBodyCache

open System
open System.IO
open System.Collections.Generic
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

exception private Unsupported of string

let private unsupported message = raise (Unsupported message)

let private pathKey path =
    let path = Path.GetFullPath path
    if Path.DirectorySeparatorChar = '\\' then path.ToUpperInvariant() else path

let private metadata (id: Id) =
    id.Name, id.IsMutable, id.HasStrongName, id.IsOptional, id.IsRest, id.VarType

let rec private checkType typ =
    match typ with
    | ConcreteType concrete -> concrete.Generics |> List.iter checkType
    | ArrayType (element, _) | ByRefType element -> checkType element
    | TupleType (elements, _) -> elements |> List.iter checkType
    | FSharpFuncType (argument, result) -> checkType argument; checkType result
    | TypeParameter _ | StaticTypeParameter _ | LocalTypeParameter _ | VoidType -> ()
    | TSType _ -> unsupported "TypeScript metadata is not supported."

let private checkMethod (method: Method) =
    method.Value.Parameters |> List.iter checkType
    checkType method.Value.ReturnType

let private checkAddress address =
    match address.Module with
    | ImportedModule _ -> unsupported "Imported identifiers are not supported."
    | StandardLibrary | ImportedFile _ | JavaScriptModule _ | DotNetType _ | NpmPackage _ -> ()

type private BodyValidator(parameters: Id list) =
    inherit Visitor()

    let metadataById = Dictionary<Id, _>()
    let mutable scope = Set.empty<Id>

    let checkId (id: Id) =
        if compare id (Id.Global()) <= 0 then unsupported "Reserved identifiers are not supported."
        id.VarType |> Option.iter checkType
        let current = metadata id
        match metadataById.TryGetValue id with
        | true, previous when previous <> current -> unsupported "Equal identifiers have different metadata."
        | true, _ -> ()
        | false, _ -> metadataById.Add(id, current)

    let bind identifiers action =
        let previous = scope
        try
            for id in identifiers do
                checkId id
                if scope.Contains id then unsupported "An identifier is bound more than once."
                scope <- scope.Add id
            action()
        finally scope <- previous

    override _.VisitId id =
        checkId id
        if not (scope.Contains id) then unsupported "The body contains a free identifier."

    override this.VisitFunction(parameters, thisVar, returnType, body) =
        if Option.isSome thisVar then unsupported "A this binding is not supported."
        returnType |> Option.iter checkType
        bind parameters (fun () -> this.VisitStatement body)

    override this.VisitLet(id, value, body) =
        this.VisitExpression value
        bind [id] (fun () -> this.VisitExpression body)

    override this.VisitLetRec(bindings, body) =
        bind (bindings |> List.map fst) (fun () ->
            bindings |> List.iter (snd >> this.VisitExpression)
            this.VisitExpression body)

    override this.VisitTryWith(body, variable, handler) =
        this.VisitStatement body
        bind (Option.toList variable) (fun () -> this.VisitStatement handler)

    override this.VisitExpression expression =
        match expression with
        | Undefined | Var _ | VarSet _ | Sequential _ | Conditional _
        | ItemGet _ | ItemSet _ | Binary _ | MutatingBinary _ | Unary _ | MutatingUnary _
        | ExprSourcePos _ | Let _ | LetRec _ | Function _ | CurriedApplication _
        | OptimizedFSharpArg _ | Object _ -> ()
        | Value (ByteArray _ | UInt16Array _) -> unsupported "Array literals are not supported."
        | Value _ -> ()
        | Application (_, _, info) ->
            if not (List.isEmpty info.Params) then unsupported "TypeScript application arguments are not supported."
        | NewTuple (_, types) -> types |> List.iter checkType
        | Call (_, declaringType, method, _) ->
            declaringType.Generics |> List.iter checkType
            method.Generics |> List.iter checkType
            checkMethod method.Entity
        | Ctor (declaringType, constructor, _) ->
            declaringType.Generics |> List.iter checkType
            constructor.Value.CtorParameters |> List.iter checkType
        | CopyCtor _ -> ()
        | FieldGet (_, declaringType, _) | FieldSet (_, declaringType, _, _)
        | NewRecord (declaringType, _) | NewUnionCase (declaringType, _, _)
        | UnionCaseTest (_, declaringType, _) | UnionCaseGet (_, declaringType, _, _)
        | UnionCaseTag (_, declaringType) -> declaringType.Generics |> List.iter checkType
        | TypeCheck (_, typ) -> checkType typ
        | Coerce (_, sourceType, targetType) -> checkType sourceType; checkType targetType
        | GlobalAccess address | GlobalAccessSet (address, _) -> checkAddress address
        | StatementExpr (_, None) -> ()
        | _ -> unsupported "The expression shape is not supported."
        base.VisitExpression expression

    override this.VisitStatement statement =
        match statement with
        | Empty | ExprStatement _ | Return _ | Block _ | If _ | Throw _
        | TryWith _ | TryFinally _ | StatementSourcePos _ -> base.VisitStatement statement
        | _ -> unsupported "The statement shape is not supported."

    member this.Check body = bind parameters (fun () -> this.VisitExpression body)

type private BodyCloner(seeds: (Id * Id) list) =
    inherit Transformer()

    let identifiers = Dictionary<Id, Id>()
    do
        for original, replacement in seeds do
            identifiers.Add(original, replacement)

    override _.TransformId id =
        match identifiers.TryGetValue id with
        | true, replacement -> replacement
        | false, _ ->
            let replacement = id.Clone()
            identifiers.Add(id, replacement)
            replacement

type internal Snapshot =
    { Parameters: Id list
      Body: Expression }

let private capture parameters body =
    BodyValidator(parameters).Check body
    let copy = BodyCloner([])
    let parameters = parameters |> List.map copy.TransformId
    { Parameters = parameters; Body = copy.TransformExpression body }

let private replay (parameters: Id list) (snapshot: Snapshot) =
    if parameters.Length <> snapshot.Parameters.Length then unsupported "The parameter count changed."
    List.iter2 (fun original current ->
        if metadata original <> metadata current then unsupported "The parameter metadata changed.") snapshot.Parameters parameters
    BodyValidator(parameters).Check Undefined
    BodyCloner(List.zip snapshot.Parameters parameters).TransformExpression snapshot.Body

type internal Entries = Dictionary<string * BodyKey, Snapshot>

[<Sealed>]
type Attempt internal (sources: SourceSnapshot array, reusable: HashSet<string>, accepted: Entries, finish: Entries option -> unit) =
    let candidates = Entries()
    let sourceNames = HashSet<string>(sources |> Seq.map _.FileName)
    let mutable closed = false
    let mutable statistics = { Hits = 0; Misses = 0; Captured = 0; Rejected = 0 }
    let requireOpen() = if closed then invalidOp "The raw-body cache attempt is closed."

    member _.Statistics = statistics

    member internal _.Reject() =
        requireOpen()
        statistics <- { statistics with Rejected = statistics.Rejected + 1 }

    member internal _.TryReplay(fileName, key, parameters) =
        requireOpen()
        let fileName = pathKey fileName
        let found =
            if reusable.Contains fileName then
                match accepted.TryGetValue((fileName, key)) with
                | true, snapshot ->
                    try
                        let body = replay parameters snapshot
                        candidates[(fileName, key)] <- snapshot
                        Some body
                    with Unsupported _ -> None
                | false, _ -> None
            else None
        match found with
        | Some _ -> statistics <- { statistics with Hits = statistics.Hits + 1 }
        | None -> statistics <- { statistics with Misses = statistics.Misses + 1 }
        found

    member internal _.Capture(fileName, key, parameters, body) =
        requireOpen()
        let fileName = pathKey fileName
        try
            if not (sourceNames.Contains fileName) then unsupported "The source is absent from the attempt snapshot."
            checkMethod key.Method
            let snapshot = capture parameters body
            if candidates.ContainsKey((fileName, key)) then unsupported "The body key occurs more than once."
            candidates.Add((fileName, key), snapshot)
            statistics <- { statistics with Captured = statistics.Captured + 1 }
            true
        with Unsupported _ ->
            candidates.Remove((fileName, key)) |> ignore
            statistics <- { statistics with Rejected = statistics.Rejected + 1 }
            false

    member _.Commit() =
        requireOpen()
        closed <- true
        finish (Some candidates)

    member _.Discard() =
        requireOpen()
        closed <- true
        finish None
        candidates.Clear()

type Session() =
    let mutable acceptedContext = ""
    let mutable acceptedSources: SourceSnapshot array = [||]
    let mutable accepted = Entries()
    let mutable active = false

    member _.BeginAttempt(contextKey, sources, unchangedPrefixLength) =
        if active then invalidOp "A raw-body cache attempt is already active."
        if String.IsNullOrEmpty contextKey then invalidArg "contextKey" "The fixed-input key must not be empty."
        let sources =
            sources |> List.map (fun source ->
                if String.IsNullOrEmpty source.ContentHash then invalidArg "sources" "A source content hash must not be empty."
                { source with FileName = pathKey source.FileName }) |> List.toArray
        if sources |> Array.map _.FileName |> Array.distinct |> Array.length <> sources.Length then
            invalidArg "sources" "Source paths must be unique."
        if unchangedPrefixLength < 0 || unchangedPrefixLength > sources.Length then
            invalidArg "unchangedPrefixLength" "The prefix length must be within the source list."
        let mutable prefix = 0
        if contextKey = acceptedContext then
            while prefix < unchangedPrefixLength && prefix < acceptedSources.Length && sources[prefix] = acceptedSources[prefix] do
                prefix <- prefix + 1
        let reusable = HashSet<string>(sources |> Seq.take prefix |> Seq.map _.FileName)
        active <- true
        Attempt(sources, reusable, accepted, fun candidate ->
            match candidate with
            | Some entries ->
                accepted <- entries
                acceptedContext <- contextKey
                acceptedSources <- sources
            | None -> ()
            active <- false)
