module PackedOutput

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json

type File =
    {
        path: string
        sha256: string
        bytes: int
    }

type Limits =
    {
        MaximumFiles: int
        MaximumPathBytes: int
        MaximumHeaderBytes: int
        MaximumPackBytes: int
    }

type Pack = private { Data: byte[]; Manifest: File list }

let defaultLimits =
    {
        MaximumFiles = 100000
        MaximumPathBytes = 4096
        MaximumHeaderBytes = 64 * 1024 * 1024
        MaximumPackBytes = 1024 * 1024 * 1024
    }

exception private PackingFailure of string

let private reject message = raise (PackingFailure message)
let private utf8 = UTF8Encoding(false, true)

let private validatePath limits (path: string) =
    if String.IsNullOrWhiteSpace path || not (path.StartsWith("bundle/modules/", StringComparison.Ordinal)) then
        reject "Packed paths must be below bundle/modules/."
    if utf8.GetByteCount path > limits.MaximumPathBytes then
        reject $"The packed path '{path}' exceeds the path length limit."
    let reservedName (segment: string) =
        let stem = (segment.Split('.') |> Array.head).ToUpperInvariant()
        ([| "CON"; "PRN"; "AUX"; "NUL" |] |> Array.contains stem)
        || (stem.Length = 4 && (stem.StartsWith "COM" || stem.StartsWith "LPT") && stem[3] >= '1' && stem[3] <= '9')
    for segment in path.Split '/' do
        if String.IsNullOrWhiteSpace segment || segment = "." || segment = ".."
            || segment.EndsWith('.') || segment.EndsWith(' ') || reservedName segment
            || (segment |> Seq.exists (fun character -> Char.IsControl character || "\\:<>\"|?*".Contains character)) then
            reject $"The packed path '{path}' contains an invalid segment."

let create limits (resources: (string * byte[])[]) =
    try
        if limits.MaximumFiles < 0 || limits.MaximumPathBytes <= 0 || limits.MaximumHeaderBytes <= 0
            || limits.MaximumPackBytes < 4 || limits.MaximumPackBytes > Array.MaxLength then
            reject "The packed output limits are invalid."
        if isNull resources then reject "The packed resource collection is null."
        if resources.Length > limits.MaximumFiles then reject "The packed output exceeds the file count limit."
        let ordered = Array.copy resources
        let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let mutable bodyLength = 0L
        for path, bytes in ordered do
            validatePath limits path
            if not (names.Add path) then reject $"The packed path '{path}' occurs more than once."
            if isNull bytes then reject $"The packed file '{path}' has null content."
            bodyLength <- bodyLength + int64 bytes.Length
            if bodyLength + 4L > int64 limits.MaximumPackBytes then reject "The packed output exceeds the byte limit."
        for path in names do
            let mutable endIndex = path.LastIndexOf '/'
            while endIndex >= 0 do
                if names.Contains(path.Substring(0, endIndex)) then
                    reject $"The packed path '{path}' has a file as its parent."
                endIndex <- path.LastIndexOf('/', endIndex - 1)
        Array.sortInPlaceWith (fun (left, _) (right, _) -> StringComparer.Ordinal.Compare(left, right)) ordered
        let entries =
            ordered
            |> Array.map (fun (path, source) ->
                let bytes = Array.copy source
                { path = path; sha256 = SHA256.HashData bytes |> Convert.ToHexString; bytes = bytes.Length }, bytes)
        use header = new MemoryStream()
        let writeHeader (bytes: byte[]) =
            if header.Length + int64 bytes.Length > int64 limits.MaximumHeaderBytes then
                reject "The packed output exceeds the header length limit."
            if 4L + bodyLength + header.Length + int64 bytes.Length > int64 limits.MaximumPackBytes then
                reject "The packed output exceeds the byte limit."
            header.Write(bytes, 0, bytes.Length)
        writeHeader (utf8.GetBytes "{\"version\":1,\"files\":[")
        for index in 0 .. entries.Length - 1 do
            if index > 0 then writeHeader [| byte ',' |]
            writeHeader (JsonSerializer.SerializeToUtf8Bytes(fst entries[index]))
        writeHeader (utf8.GetBytes "]}")
        let length = 4L + header.Length + bodyLength
        if length > int64 limits.MaximumPackBytes then reject "The packed output exceeds the byte limit."
        let data = Array.zeroCreate<byte> (int length)
        let headerBytes = header.ToArray()
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), uint32 headerBytes.Length)
        Buffer.BlockCopy(headerBytes, 0, data, 4, headerBytes.Length)
        let mutable offset = 4 + headerBytes.Length
        for _, bytes in entries do
            Buffer.BlockCopy(bytes, 0, data, offset, bytes.Length)
            offset <- offset + bytes.Length
        Ok { Data = data; Manifest = entries |> Array.map fst |> Array.toList }
    with
    | PackingFailure message -> Error message
    | :? EncoderFallbackException -> Error "Packed paths must contain valid Unicode text."

let files pack = pack.Manifest
let content pack = Array.copy pack.Data
