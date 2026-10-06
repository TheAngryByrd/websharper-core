module SourceAttributeGate

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open FSharp.Compiler.Text
open FSharp.Compiler.Tokenization

type Profile =
    private {
        attributeFingerprint: string
        sourceFingerprint: string
        hasRestrictedDeclarations: bool
    }
    member this.AttributeFingerprint = this.attributeFingerprint
    member this.SourceFingerprint = this.sourceFingerprint
    member this.HasRestrictedDeclarations = this.hasRestrictedDeclarations

let private hash (text: string) =
    UTF8Encoding(false, true).GetBytes text |> SHA256.HashData |> Convert.ToHexString

let captureWithOptions langVersion strictIndentation defines fileName (text: string) : Result<Profile, string> =
    try
        if isNull text then invalidArg "text" "The source text must not be null."
        if String.IsNullOrWhiteSpace fileName then invalidArg "fileName" "The source file name must not be empty."
        let lineStarts = ResizeArray<int>()
        lineStarts.Add 0
        text |> Seq.iteri (fun index character -> if character = '\n' then lineStarts.Add(index + 1))
        let offset line column =
            if line < 1 || line > lineStarts.Count || column < 0 then
                invalidOp "The lexer returned a source position outside the file."
            let index = lineStarts[line - 1] + column
            let lineEnd = if line < lineStarts.Count then lineStarts[line] - 1 else text.Length
            if index > lineEnd then invalidOp "The lexer returned a column outside its source line."
            index
        let attributes = StringBuilder()
        let append (value: string) =
            attributes.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';') |> ignore
        let mutable depth = 0
        let mutable restricted = false
        let onToken (token: FSharpToken) =
            let kind = token.Kind
            match kind with
            | FSharpTokenKind.Abstract
            | FSharpTokenKind.Interface
            | FSharpTokenKind.Delegate -> restricted <- true
            | _ -> ()
            match kind with
            | FSharpTokenKind.CommentTrivia
            | FSharpTokenKind.LineCommentTrivia
            | FSharpTokenKind.WhitespaceTrivia
            | FSharpTokenKind.InactiveCode -> ()
            | _ ->
                if kind = FSharpTokenKind.LeftBracketLess then depth <- depth + 1
                if depth > 0 then
                    let range = token.Range
                    let first = offset range.StartLine range.StartColumn
                    let last = offset range.EndLine range.EndColumn
                    if last < first then invalidOp "The lexer returned a reversed source range."
                    append (string kind)
                    append (text.Substring(first, last - first))
                    if kind = FSharpTokenKind.GreaterRightBracket then depth <- depth - 1
        // FSharpLexer suppresses diagnostics, so callers must also require a successful project check.
        FSharpLexer.Tokenize(
            SourceText.ofString text,
            onToken,
            langVersion = langVersion,
            ?strictIndentation = strictIndentation,
            conditionalDefines = defines,
            filePath = fileName,
            flags = FSharpLexerFlags.SkipTrivia)
        if depth <> 0 then Error $"{fileName}: An attribute span is not closed."
        else
            Ok {
                attributeFingerprint = hash (attributes.ToString())
                sourceFingerprint = hash text
                hasRestrictedDeclarations = restricted
            }
    with error -> Error $"{fileName}: The source profile could not be captured: {error.GetType().Name}: {error.Message}"

let capture defines fileName text = captureWithOptions "latestmajor" None defines fileName text

let comparePair (baseline: Map<string, Profile>) (current: Map<string, Profile>) : Result<unit, string> =
    if Map.isEmpty baseline || Map.isEmpty current then
        Error "The source pair must contain at least one project member."
    elif (baseline |> Map.keys |> Set.ofSeq) <> (current |> Map.keys |> Set.ofSeq) then
        Error "The source pair membership changed. A full build is required."
    else
        let restricted =
            Seq.append (Map.values baseline) (Map.values current)
            |> Seq.exists _.HasRestrictedDeclarations
        let changedText =
            baseline |> Map.exists (fun path profile -> profile.SourceFingerprint <> current[path].SourceFingerprint)
        let changedAttributes =
            baseline |> Map.exists (fun path profile -> profile.AttributeFingerprint <> current[path].AttributeFingerprint)
        if restricted && changedText then
            Error "A source pair with abstract, interface, or delegate declarations changed. A full build is required."
        elif changedAttributes then
            Error "Source attribute tokens changed. A full build is required."
        else Ok ()
