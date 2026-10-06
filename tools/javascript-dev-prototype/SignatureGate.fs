module SignatureGate

open System
open System.Collections.Generic
open System.Globalization
open System.Security.Cryptography
open System.Text
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols

exception private UnsupportedSignature of string

let private captureCore trace (results: FSharpCheckProjectResults) : Result<string, string> =
    try
        let buffer = StringBuilder()
        let failures = ResizeArray<string>()
        let mutable declarationPath = "assembly"
        let failureMessage operation (error: exn) =
            match error with
            | UnsupportedSignature message -> message
            | error -> $"{declarationPath} [{operation}]: {error.GetType().Name}: {error.Message}"
        let read operation action =
            try action ()
            with error -> raise (UnsupportedSignature(failureMessage operation error))
        let within name action =
            let previousPath = declarationPath
            declarationPath <- declarationPath + "/" + name
            try read "capture" action
            finally declarationPath <- previousPath
        if read "FSharpCheckProjectResults.HasCriticalErrors" (fun () -> results.HasCriticalErrors)
           || (read "FSharpCheckProjectResults.Diagnostics" (fun () -> results.Diagnostics) |> Array.exists (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)) then
            raise (UnsupportedSignature "assembly [FSharpCheckProjectResults.Diagnostics]: The project must pass F# checking before its signature can be captured.")
        let token (value: string) =
            if isNull value then raise (UnsupportedSignature $"{declarationPath} [token]: A signature string is null.")
            match trace with
            | Some observe -> observe declarationPath value
            | None -> ()
            buffer.Append(value.Length).Append(':').Append(value).Append(';') |> ignore
        let number (value: int) = token (value.ToString(CultureInfo.InvariantCulture))
        let flag value = token (if value then "true" else "false")
        let items write values =
            let values = Seq.toArray values
            number values.Length
            for value in values do
                try write value
                with error -> failures.Add(failureMessage "collection item" error)
        let optional write value =
            match value with
            | None -> token "none"
            | Some value -> token "some"; write value
        let unsupportedAt operation message = raise (UnsupportedSignature $"{declarationPath} [{operation}]: {message}")
        let unsupported message = unsupportedAt "shape" message
        let accessibility (value: FSharpAccessibility) =
            token "accessibility"
            flag (read "FSharpAccessibility.IsPublic" (fun () -> value.IsPublic))
            flag (read "FSharpAccessibility.IsInternal" (fun () -> value.IsInternal))
            flag (read "FSharpAccessibility.IsPrivate" (fun () -> value.IsPrivate))
            flag (read "FSharpAccessibility.IsProtected" (fun () -> value.IsProtected))
            if not ((read "FSharpAccessibility.IsPublic" (fun () -> value.IsPublic)) || (read "FSharpAccessibility.IsInternal" (fun () -> value.IsInternal)) || (read "FSharpAccessibility.IsPrivate" (fun () -> value.IsPrivate)) || (read "FSharpAccessibility.IsProtected" (fun () -> value.IsProtected))) then
                unsupported "The accessibility shape is not supported."
        let entityIdentity (value: FSharpEntity) =
            if (read "FSharpEntity.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "An entity is unresolved."
            if (read "FSharpEntity.IsProvided" (fun () -> value.IsProvided)) then unsupported "Provided types require a full build."
            token (read "FSharpEntity.Assembly.QualifiedName" (fun () -> value.Assembly.QualifiedName))
            token (read "FSharpEntity.AccessPath" (fun () -> value.AccessPath))
            token (read "FSharpEntity.CompiledName" (fun () -> value.CompiledName))
        let entityKey (value: FSharpEntity) =
            read "FSharpEntity.Assembly.QualifiedName" (fun () -> value.Assembly.QualifiedName),
            read "FSharpEntity.AccessPath" (fun () -> value.AccessPath),
            read "FSharpEntity.CompiledName" (fun () -> value.CompiledName),
            read "FSharpEntity.GenericParameters.Count" (fun () -> value.GenericParameters.Count)
        let implementationFiles =
            read "FSharpCheckProjectResults.AssemblyContents.ImplementationFiles" (fun () -> results.AssemblyContents.ImplementationFiles)
            |> Seq.map (fun file ->
                let name = read "FSharpImplementationFileContents.QualifiedName" (fun () -> file.QualifiedName)
                let declarations =
                    within name (fun () -> read "FSharpImplementationFileContents.Declarations" (fun () -> file.Declarations))
                name, declarations)
            |> Seq.toArray
        let implementationEntities = Dictionary<_, FSharpEntity>()
        let rec indexDeclaration declaration =
            match declaration with
            | FSharpImplementationFileDeclaration.Entity (value, children) ->
                within ("implementation-index:" + read "FSharpEntity.CompiledName" (fun () -> value.CompiledName)) (fun () ->
                    let key = entityKey value
                    match implementationEntities.TryGetValue key with
                    | true, existing when not (read "FSharpEntity.IsEffectivelySameAs" (fun () -> existing.IsEffectivelySameAs value)) ->
                        unsupportedAt "implementation entity index" $"More than one implementation entity has identity {key}."
                    | true, _ -> ()
                    | false, _ -> implementationEntities.Add(key, value)
                    children |> List.iter indexDeclaration)
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue _ -> ()
            | FSharpImplementationFileDeclaration.InitAction _ -> ()
        for name, declarations in implementationFiles do
            within name (fun () -> declarations |> List.iter indexDeclaration)
        let bind scope (parameters: seq<FSharpGenericParameter>) =
            parameters
            |> Seq.fold (fun bindings parameter ->
                if bindings |> List.exists (fun (existing, _) -> existing.Equals parameter) then bindings
                else bindings @ [ parameter, List.length bindings ]) scope
        let genericIndex scope (parameter: FSharpGenericParameter) =
            match scope |> List.tryFind (fun (existing: FSharpGenericParameter, _) -> existing.Equals parameter) with
            | Some (_, index) -> number index
            | None -> unsupported "A generic parameter is outside its signature scope."
        let rec writeType depth scope (value: FSharpType) =
            if depth > 128 then unsupported "The signature type exceeds the supported nesting depth."
            if (read "FSharpType.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "A signature type is unresolved."
            if (read "FSharpType.IsMeasureType" (fun () -> value.IsMeasureType)) then unsupported "Measure types require a full build."
            token "type"
            flag (read "FSharpType.HasNullAnnotation" (fun () -> value.HasNullAnnotation))
            flag (read "FSharpType.IsNullAmbivalent" (fun () -> value.IsNullAmbivalent))
            if (read "FSharpType.IsGenericParameter" (fun () -> value.IsGenericParameter)) then
                token "generic"
                genericIndex scope (read "FSharpType.GenericParameter" (fun () -> value.GenericParameter))
            elif (read "FSharpType.IsAnonRecordType" (fun () -> value.IsAnonRecordType)) then
                let details = (read "FSharpType.AnonRecordTypeDetails" (fun () -> value.AnonRecordTypeDetails))
                let names = (read "FSharpAnonRecordTypeDetails.SortedFieldNames" (fun () -> details.SortedFieldNames))
                let types = (read "FSharpType.GenericArguments" (fun () -> value.GenericArguments)) |> Seq.toArray
                if names.Length <> types.Length then
                    unsupported "The anonymous record field names and types have different counts."
                if names |> Array.pairwise |> Array.exists (fun (left, right) -> StringComparer.Ordinal.Compare(left, right) >= 0) then
                    unsupported "The anonymous record field names are not in canonical order."
                token "anonymous-record"
                token (read "FSharpAnonRecordTypeDetails.Assembly.QualifiedName" (fun () -> details.Assembly.QualifiedName))
                items token (read "FSharpAnonRecordTypeDetails.EnclosingCompiledTypeNames" (fun () -> details.EnclosingCompiledTypeNames))
                token (read "FSharpAnonRecordTypeDetails.CompiledName" (fun () -> details.CompiledName))
                match (read "FSharpType.BaseType" (fun () -> value.BaseType)) with
                | Some baseType ->
                    let baseType = (read "FSharpType.StripAbbreviations()" (fun () -> baseType.StripAbbreviations()))
                    if not (read "FSharpType.HasTypeDefinition" (fun () -> baseType.HasTypeDefinition)) then
                        unsupported "The anonymous record base type is not a named type."
                    match (read "FSharpType.TypeDefinition.TryFullName" (fun () -> baseType.TypeDefinition.TryFullName)) with
                    | Some "System.Object" -> token "reference"
                    | Some "System.ValueType" -> token "struct"
                    | Some name -> unsupported $"The anonymous record base type is not supported: {name}."
                    | None -> unsupported "The anonymous record base type has no full name."
                    writeType (depth + 1) scope baseType
                | None -> unsupported "The anonymous record base type is unavailable."
                items (fun (name, fieldType) ->
                    token name
                    writeType (depth + 1) scope fieldType) (Array.zip names types)
            elif (read "FSharpType.IsTupleType" (fun () -> value.IsTupleType)) then
                token "tuple"
                flag (read "FSharpType.IsStructTupleType" (fun () -> value.IsStructTupleType))
                items (writeType (depth + 1) scope) (read "FSharpType.GenericArguments" (fun () -> value.GenericArguments))
            elif (read "FSharpType.IsFunctionType" (fun () -> value.IsFunctionType)) then
                token "function"
                items (writeType (depth + 1) scope) (read "FSharpType.GenericArguments" (fun () -> value.GenericArguments))
            elif (read "FSharpType.HasTypeDefinition" (fun () -> value.HasTypeDefinition)) then
                token "named"
                entityIdentity (read "FSharpType.TypeDefinition" (fun () -> value.TypeDefinition))
                items (writeType (depth + 1) scope) (read "FSharpType.GenericArguments" (fun () -> value.GenericArguments))
                flag (read "FSharpType.IsAbbreviation" (fun () -> value.IsAbbreviation))
                if (read "FSharpType.IsAbbreviation" (fun () -> value.IsAbbreviation)) then writeType (depth + 1) scope (read "FSharpType.AbbreviatedType" (fun () -> value.AbbreviatedType))
            else
                unsupported "The signature contains an unsupported type shape."
        let rec literal scope (value: obj) =
            match value with
            | null -> token "null"
            | :? string as value -> token "string"; token value
            | :? char as value -> token "char"; number (int value)
            | :? bool as value -> token "bool"; flag value
            | :? sbyte as value -> token "sbyte"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? byte as value -> token "byte"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? int16 as value -> token "int16"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? uint16 as value -> token "uint16"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? int32 as value -> token "int32"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? uint32 as value -> token "uint32"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? int64 as value -> token "int64"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? uint64 as value -> token "uint64"; token (value.ToString(CultureInfo.InvariantCulture))
            | :? single as value -> token "single"; number (BitConverter.SingleToInt32Bits value)
            | :? double as value -> token "double"; token ((BitConverter.DoubleToInt64Bits value).ToString(CultureInfo.InvariantCulture))
            | :? decimal as value -> token "decimal"; items number (Decimal.GetBits value)
            | :? FSharpType as value -> token "typeof"; writeType 0 scope value
            | :? Array as values when values.Rank = 1 && values.GetLowerBound(0) = 0 ->
                token "array"
                items (literal scope) (values |> Seq.cast<obj>)
            | value -> unsupported $"The signature contains an unsupported constant: {value.GetType().FullName}."
        let attributes scope values =
            items (fun (value: FSharpAttribute) ->
                if (read "FSharpAttribute.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "A signature attribute is unresolved."
                token "attribute"
                entityIdentity (read "FSharpAttribute.AttributeType" (fun () -> value.AttributeType))
                items (fun (argumentType, argument) ->
                    writeType 0 scope argumentType
                    literal scope argument) (read "FSharpAttribute.ConstructorArguments" (fun () -> value.ConstructorArguments))
                items (fun (argumentType, name, isField, argument) ->
                    writeType 0 scope argumentType
                    token name
                    flag isField
                    literal scope argument) (read "FSharpAttribute.NamedArguments" (fun () -> value.NamedArguments))) values
        let constraintShape scope (value: FSharpGenericParameterConstraint) =
            token "constraint"
            let kinds =
                [ (read "FSharpGenericParameterConstraint.IsCoercesToConstraint" (fun () -> value.IsCoercesToConstraint)); (read "FSharpGenericParameterConstraint.IsDefaultsToConstraint" (fun () -> value.IsDefaultsToConstraint)); (read "FSharpGenericParameterConstraint.IsDelegateConstraint" (fun () -> value.IsDelegateConstraint))
                  (read "FSharpGenericParameterConstraint.IsEnumConstraint" (fun () -> value.IsEnumConstraint)); (read "FSharpGenericParameterConstraint.IsMemberConstraint" (fun () -> value.IsMemberConstraint)); (read "FSharpGenericParameterConstraint.IsSimpleChoiceConstraint" (fun () -> value.IsSimpleChoiceConstraint))
                  (read "FSharpGenericParameterConstraint.IsComparisonConstraint" (fun () -> value.IsComparisonConstraint)); (read "FSharpGenericParameterConstraint.IsEqualityConstraint" (fun () -> value.IsEqualityConstraint)); (read "FSharpGenericParameterConstraint.IsNonNullableValueTypeConstraint" (fun () -> value.IsNonNullableValueTypeConstraint))
                  (read "FSharpGenericParameterConstraint.IsReferenceTypeConstraint" (fun () -> value.IsReferenceTypeConstraint)); (read "FSharpGenericParameterConstraint.IsRequiresDefaultConstructorConstraint" (fun () -> value.IsRequiresDefaultConstructorConstraint))
                  (read "FSharpGenericParameterConstraint.IsSupportsNullConstraint" (fun () -> value.IsSupportsNullConstraint)); (read "FSharpGenericParameterConstraint.IsNotSupportsNullConstraint" (fun () -> value.IsNotSupportsNullConstraint)); (read "FSharpGenericParameterConstraint.IsUnmanagedConstraint" (fun () -> value.IsUnmanagedConstraint))
                  (read "FSharpGenericParameterConstraint.IsAllowsRefStructConstraint" (fun () -> value.IsAllowsRefStructConstraint)) ]
            if (kinds |> List.filter id |> List.length) <> 1 then
                unsupported "The generic constraint shape is not supported."
            items flag kinds
            if (read "FSharpGenericParameterConstraint.IsCoercesToConstraint" (fun () -> value.IsCoercesToConstraint)) then writeType 0 scope (read "FSharpGenericParameterConstraint.CoercesToTarget" (fun () -> value.CoercesToTarget))
            elif (read "FSharpGenericParameterConstraint.IsDefaultsToConstraint" (fun () -> value.IsDefaultsToConstraint)) then
                number (read "FSharpGenericParameterConstraint.DefaultsToConstraintData.DefaultsToPriority" (fun () -> value.DefaultsToConstraintData.DefaultsToPriority))
                writeType 0 scope (read "FSharpGenericParameterConstraint.DefaultsToConstraintData.DefaultsToTarget" (fun () -> value.DefaultsToConstraintData.DefaultsToTarget))
            elif (read "FSharpGenericParameterConstraint.IsDelegateConstraint" (fun () -> value.IsDelegateConstraint)) then
                writeType 0 scope (read "FSharpGenericParameterConstraint.DelegateConstraintData.DelegateTupledArgumentType" (fun () -> value.DelegateConstraintData.DelegateTupledArgumentType))
                writeType 0 scope (read "FSharpGenericParameterConstraint.DelegateConstraintData.DelegateReturnType" (fun () -> value.DelegateConstraintData.DelegateReturnType))
            elif (read "FSharpGenericParameterConstraint.IsEnumConstraint" (fun () -> value.IsEnumConstraint)) then writeType 0 scope (read "FSharpGenericParameterConstraint.EnumConstraintTarget" (fun () -> value.EnumConstraintTarget))
            elif (read "FSharpGenericParameterConstraint.IsMemberConstraint" (fun () -> value.IsMemberConstraint)) then
                let memberData = (read "FSharpGenericParameterConstraint.MemberConstraintData" (fun () -> value.MemberConstraintData))
                token (read "FSharpGenericParameterMemberConstraint.MemberName" (fun () -> memberData.MemberName))
                flag (read "FSharpGenericParameterMemberConstraint.MemberIsStatic" (fun () -> memberData.MemberIsStatic))
                items (writeType 0 scope) (read "FSharpGenericParameterMemberConstraint.MemberSources" (fun () -> memberData.MemberSources))
                items (writeType 0 scope) (read "FSharpGenericParameterMemberConstraint.MemberArgumentTypes" (fun () -> memberData.MemberArgumentTypes))
                writeType 0 scope (read "FSharpGenericParameterMemberConstraint.MemberReturnType" (fun () -> memberData.MemberReturnType))
            elif (read "FSharpGenericParameterConstraint.IsSimpleChoiceConstraint" (fun () -> value.IsSimpleChoiceConstraint)) then items (writeType 0 scope) (read "FSharpGenericParameterConstraint.SimpleChoices" (fun () -> value.SimpleChoices))
        let genericParameters scope values =
            items (fun (value: FSharpGenericParameter) ->
                if (read "FSharpGenericParameter.IsMeasure" (fun () -> value.IsMeasure)) then unsupported "Measure parameters require a full build."
                token "generic-parameter"
                genericIndex scope value
                flag (read "FSharpGenericParameter.IsSolveAtCompileTime" (fun () -> value.IsSolveAtCompileTime))
                attributes scope (read "FSharpGenericParameter.Attributes" (fun () -> value.Attributes))
                items (constraintShape scope) (read "FSharpGenericParameter.Constraints" (fun () -> value.Constraints))) values
        let parameter scope (value: FSharpParameter) =
            token "parameter"
            optional token (read "FSharpParameter.Name" (fun () -> value.Name))
            writeType 0 scope (read "FSharpParameter.Type" (fun () -> value.Type))
            flag (read "FSharpParameter.IsInArg" (fun () -> value.IsInArg))
            flag (read "FSharpParameter.IsOutArg" (fun () -> value.IsOutArg))
            flag (read "FSharpParameter.IsOptionalArg" (fun () -> value.IsOptionalArg))
            flag (read "FSharpParameter.IsParamArrayArg" (fun () -> value.IsParamArrayArg))
            attributes scope (read "FSharpParameter.Attributes" (fun () -> value.Attributes))
        let abstractParameter scope (value: FSharpAbstractParameter) =
            token "abstract-parameter"
            optional token (read "FSharpAbstractParameter.Name" (fun () -> value.Name))
            writeType 0 scope (read "FSharpAbstractParameter.Type" (fun () -> value.Type))
            flag (read "FSharpAbstractParameter.IsInArg" (fun () -> value.IsInArg))
            flag (read "FSharpAbstractParameter.IsOutArg" (fun () -> value.IsOutArg))
            flag (read "FSharpAbstractParameter.IsOptionalArg" (fun () -> value.IsOptionalArg))
            attributes scope (read "FSharpAbstractParameter.Attributes" (fun () -> value.Attributes))
        let abstractSignature outerScope (value: FSharpAbstractSignature) =
            within ("slot:" + (read "FSharpAbstractSignature.Name" (fun () -> value.Name))) (fun () ->
                let scope = bind (bind outerScope (read "FSharpAbstractSignature.DeclaringTypeGenericParameters" (fun () -> value.DeclaringTypeGenericParameters))) (read "FSharpAbstractSignature.MethodGenericParameters" (fun () -> value.MethodGenericParameters))
                token "abstract-signature"
                token (read "FSharpAbstractSignature.Name" (fun () -> value.Name))
                genericParameters scope (read "FSharpAbstractSignature.DeclaringTypeGenericParameters" (fun () -> value.DeclaringTypeGenericParameters))
                genericParameters scope (read "FSharpAbstractSignature.MethodGenericParameters" (fun () -> value.MethodGenericParameters))
                writeType 0 scope (read "FSharpAbstractSignature.DeclaringType" (fun () -> value.DeclaringType))
                items (items (abstractParameter scope)) (read "FSharpAbstractSignature.AbstractArguments" (fun () -> value.AbstractArguments))
                writeType 0 scope (read "FSharpAbstractSignature.AbstractReturnType" (fun () -> value.AbstractReturnType)))
        let field scope (value: FSharpField) =
            within ("field:" + (read "FSharpField.Name" (fun () -> value.Name))) (fun () ->
                if (read "FSharpField.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "A signature field is unresolved."
                token "field"
                token (read "FSharpField.Name" (fun () -> value.Name))
                accessibility (read "FSharpField.Accessibility" (fun () -> value.Accessibility))
                writeType 0 scope (read "FSharpField.FieldType" (fun () -> value.FieldType))
                items flag [ (read "FSharpField.IsStatic" (fun () -> value.IsStatic)); (read "FSharpField.IsMutable" (fun () -> value.IsMutable)); (read "FSharpField.IsVolatile" (fun () -> value.IsVolatile)); (read "FSharpField.IsLiteral" (fun () -> value.IsLiteral)); (read "FSharpField.IsDefaultValue" (fun () -> value.IsDefaultValue)) ]
                optional (literal scope) (read "FSharpField.LiteralValue" (fun () -> value.LiteralValue))
                attributes scope (read "FSharpField.Attributes" (fun () -> value.Attributes))
                attributes scope (read "FSharpField.FieldAttributes" (fun () -> value.FieldAttributes))
                attributes scope (read "FSharpField.PropertyAttributes" (fun () -> value.PropertyAttributes)))
        let unionCase scope (value: FSharpUnionCase) =
            within ("union:" + (read "FSharpUnionCase.Name" (fun () -> value.Name))) (fun () ->
                if (read "FSharpUnionCase.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "A signature union case is unresolved."
                token "union-case"
                token (read "FSharpUnionCase.Name" (fun () -> value.Name))
                token (read "FSharpUnionCase.CompiledName" (fun () -> value.CompiledName))
                accessibility (read "FSharpUnionCase.Accessibility" (fun () -> value.Accessibility))
                attributes scope (read "FSharpUnionCase.Attributes" (fun () -> value.Attributes))
                writeType 0 scope (read "FSharpUnionCase.ReturnType" (fun () -> value.ReturnType))
                items (field scope) (read "FSharpUnionCase.Fields" (fun () -> value.Fields)))
        let rec memberShape implementationView depth outerScope (value: FSharpMemberOrFunctionOrValue) =
            let logicalName = read "FSharpMemberOrFunctionOrValue.LogicalName" (fun () -> value.LogicalName)
            let compiledIdentity =
                if implementationView
                   && read "FSharpMemberOrFunctionOrValue.IsCompilerGenerated" (fun () -> value.IsCompilerGenerated)
                   && not (read "FSharpMemberOrFunctionOrValue.IsMember" (fun () -> value.IsMember))
                   && read "FSharpMemberOrFunctionOrValue.IsModuleValueOrMember" (fun () -> value.IsModuleValueOrMember) then
                    logicalName
                else
                    read "FSharpMemberOrFunctionOrValue.CompiledName" (fun () -> value.CompiledName)
            within ("member:" + compiledIdentity) (fun () ->
                if depth > 8 then unsupported "The signature accessor exceeds the supported nesting depth."
                if (read "FSharpMemberOrFunctionOrValue.IsUnresolved" (fun () -> value.IsUnresolved)) then unsupported "A signature member is unresolved."
                let owner = read "FSharpMemberOrFunctionOrValue.DeclaringEntity" (fun () -> value.DeclaringEntity)
                let ownerScope =
                    match owner with
                    | Some owner -> bind outerScope (read "FSharpEntity.GenericParameters" (fun () -> owner.GenericParameters))
                    | None -> outerScope
                if (read "FSharpMemberOrFunctionOrValue.HasSignatureFile" (fun () -> value.HasSignatureFile)) then
                    match owner with
                    | Some owner when implementationEntities.ContainsKey(entityKey owner) -> ()
                    | _ -> unsupportedAt "FSharpMemberOrFunctionOrValue.HasSignatureFile" "The member has no matching implementation declaration owner."
                let scope = bind ownerScope (read "FSharpMemberOrFunctionOrValue.GenericParameters" (fun () -> value.GenericParameters))
                token "member"
                optional entityIdentity owner
                token logicalName
                token compiledIdentity
                flag (read "FSharpMemberOrFunctionOrValue.IsCompilerGenerated" (fun () -> value.IsCompilerGenerated))
                flag (read "FSharpMemberOrFunctionOrValue.IsModuleValueOrMember" (fun () -> value.IsModuleValueOrMember))
                accessibility (read "FSharpMemberOrFunctionOrValue.Accessibility" (fun () -> value.Accessibility))
                genericParameters scope (read "FSharpMemberOrFunctionOrValue.GenericParameters" (fun () -> value.GenericParameters))
                attributes scope (read "FSharpMemberOrFunctionOrValue.Attributes" (fun () -> value.Attributes))
                match (read "FSharpMemberOrFunctionOrValue.FullTypeSafe" (fun () -> value.FullTypeSafe)) with
                | Some fullType -> writeType 0 scope fullType
                | None -> unsupported "The complete member type is unavailable."
                items (items (parameter scope)) (read "FSharpMemberOrFunctionOrValue.CurriedParameterGroups" (fun () -> value.CurriedParameterGroups))
                parameter scope (read "FSharpMemberOrFunctionOrValue.ReturnParameter" (fun () -> value.ReturnParameter))
                items flag
                    [ (read "FSharpMemberOrFunctionOrValue.IsInstanceMember" (fun () -> value.IsInstanceMember)); (read "FSharpMemberOrFunctionOrValue.IsInstanceMemberInCompiledCode" (fun () -> value.IsInstanceMemberInCompiledCode)); (read "FSharpMemberOrFunctionOrValue.IsMutable" (fun () -> value.IsMutable))
                      (read "FSharpMemberOrFunctionOrValue.IsMember" (fun () -> value.IsMember)); (read "FSharpMemberOrFunctionOrValue.IsMethod" (fun () -> value.IsMethod)); (read "FSharpMemberOrFunctionOrValue.IsProperty" (fun () -> value.IsProperty)); (read "FSharpMemberOrFunctionOrValue.IsEvent" (fun () -> value.IsEvent)); (read "FSharpMemberOrFunctionOrValue.IsConstructor" (fun () -> value.IsConstructor))
                      (read "FSharpMemberOrFunctionOrValue.IsDispatchSlot" (fun () -> value.IsDispatchSlot)); (read "FSharpMemberOrFunctionOrValue.IsOverrideOrExplicitInterfaceImplementation" (fun () -> value.IsOverrideOrExplicitInterfaceImplementation))
                      (read "FSharpMemberOrFunctionOrValue.IsExplicitInterfaceImplementation" (fun () -> value.IsExplicitInterfaceImplementation)); (read "FSharpMemberOrFunctionOrValue.IsExtensionMember" (fun () -> value.IsExtensionMember)); (read "FSharpMemberOrFunctionOrValue.IsActivePattern" (fun () -> value.IsActivePattern))
                      (read "FSharpMemberOrFunctionOrValue.IsPropertyGetterMethod" (fun () -> value.IsPropertyGetterMethod)); (read "FSharpMemberOrFunctionOrValue.IsPropertySetterMethod" (fun () -> value.IsPropertySetterMethod)); (read "FSharpMemberOrFunctionOrValue.IsEventAddMethod" (fun () -> value.IsEventAddMethod))
                      (read "FSharpMemberOrFunctionOrValue.IsEventRemoveMethod" (fun () -> value.IsEventRemoveMethod)); (read "FSharpMemberOrFunctionOrValue.IsValCompiledAsMethod" (fun () -> value.IsValCompiledAsMethod)); (read "FSharpMemberOrFunctionOrValue.IsTypeFunction" (fun () -> value.IsTypeFunction)) ]
                token (string (read "FSharpMemberOrFunctionOrValue.InlineAnnotation" (fun () -> value.InlineAnnotation)))
                optional (literal scope) (read "FSharpMemberOrFunctionOrValue.LiteralValue" (fun () -> value.LiteralValue))
                items (abstractSignature scope) (read "FSharpMemberOrFunctionOrValue.ImplementedAbstractSignatures" (fun () -> value.ImplementedAbstractSignatures))
                flag (read "FSharpMemberOrFunctionOrValue.HasGetterMethod" (fun () -> value.HasGetterMethod))
                flag (read "FSharpMemberOrFunctionOrValue.HasSetterMethod" (fun () -> value.HasSetterMethod))
                if (read "FSharpMemberOrFunctionOrValue.IsProperty" (fun () -> value.IsProperty)) then
                    if (read "FSharpMemberOrFunctionOrValue.HasGetterMethod" (fun () -> value.HasGetterMethod)) then memberShape implementationView (depth + 1) scope (read "FSharpMemberOrFunctionOrValue.GetterMethod" (fun () -> value.GetterMethod))
                    if (read "FSharpMemberOrFunctionOrValue.HasSetterMethod" (fun () -> value.HasSetterMethod)) then memberShape implementationView (depth + 1) scope (read "FSharpMemberOrFunctionOrValue.SetterMethod" (fun () -> value.SetterMethod))
                if (read "FSharpMemberOrFunctionOrValue.IsEvent" (fun () -> value.IsEvent)) then
                    writeType 0 scope (read "FSharpMemberOrFunctionOrValue.EventDelegateType" (fun () -> value.EventDelegateType))
                    memberShape implementationView (depth + 1) scope (read "FSharpMemberOrFunctionOrValue.EventAddMethod" (fun () -> value.EventAddMethod))
                    memberShape implementationView (depth + 1) scope (read "FSharpMemberOrFunctionOrValue.EventRemoveMethod" (fun () -> value.EventRemoveMethod)))
        let rec entity publicView depth outerScope (value: FSharpEntity) =
            within ("entity:" + (read "FSharpEntity.AccessPath" (fun () -> value.AccessPath)) + "." + (read "FSharpEntity.CompiledName" (fun () -> value.CompiledName))) (fun () ->
                if depth > 128 then unsupported "The signature entity exceeds the supported nesting depth."
                if (read "FSharpEntity.IsMeasure" (fun () -> value.IsMeasure)) then
                    unsupportedAt "FSharpEntity.IsMeasure" "Measure declarations require a full build."
                let opaque =
                    (read "FSharpEntity.IsOpaque" (fun () -> value.IsOpaque))
                    && not ((read "FSharpEntity.IsNamespace" (fun () -> value.IsNamespace)) || (read "FSharpEntity.IsFSharpModule" (fun () -> value.IsFSharpModule)))
                if opaque then
                    match publicView, implementationEntities.TryGetValue(entityKey value) with
                    | true, (true, implementation) when not (read "FSharpEntity.IsOpaque" (fun () -> implementation.IsOpaque)) -> ()
                    | _ -> unsupportedAt "implementation representation" "The opaque type has no matching concrete implementation representation."
                if (read "FSharpEntity.HasAssemblyCodeRepresentation" (fun () -> value.HasAssemblyCodeRepresentation)) then unsupported "Assembly-code type representations require a full build."
                let scope = bind outerScope (read "FSharpEntity.GenericParameters" (fun () -> value.GenericParameters))
                token "entity"
                entityIdentity value
                token (read "FSharpEntity.LogicalName" (fun () -> value.LogicalName))
                accessibility (read "FSharpEntity.Accessibility" (fun () -> value.Accessibility))
                genericParameters scope (read "FSharpEntity.GenericParameters" (fun () -> value.GenericParameters))
                attributes scope (read "FSharpEntity.Attributes" (fun () -> value.Attributes))
                if (read "FSharpEntity.IsFSharpAbbreviation" (fun () -> value.IsFSharpAbbreviation)) then
                    token "abbreviation"
                    writeType 0 scope (read "FSharpEntity.AbbreviatedType" (fun () -> value.AbbreviatedType))
                elif opaque then
                    token "opaque"
                    items (memberShape (not publicView) 0 scope) (read "FSharpEntity.MembersFunctionsAndValues" (fun () -> value.MembersFunctionsAndValues))
                else
                    token "definition"
                    accessibility (read "FSharpEntity.RepresentationAccessibility" (fun () -> value.RepresentationAccessibility))
                    items flag
                        [ (read "FSharpEntity.IsNamespace" (fun () -> value.IsNamespace)); (read "FSharpEntity.IsFSharpModule" (fun () -> value.IsFSharpModule)); (read "FSharpEntity.IsFSharpRecord" (fun () -> value.IsFSharpRecord)); (read "FSharpEntity.IsFSharpUnion" (fun () -> value.IsFSharpUnion))
                          (read "FSharpEntity.IsFSharpExceptionDeclaration" (fun () -> value.IsFSharpExceptionDeclaration)); (read "FSharpEntity.IsValueType" (fun () -> value.IsValueType)); (read "FSharpEntity.IsInterface" (fun () -> value.IsInterface)); (read "FSharpEntity.IsClass" (fun () -> value.IsClass))
                          (read "FSharpEntity.IsDelegate" (fun () -> value.IsDelegate)); (read "FSharpEntity.IsEnum" (fun () -> value.IsEnum)); (read "FSharpEntity.IsAbstractClass" (fun () -> value.IsAbstractClass)); (read "FSharpEntity.IsByRef" (fun () -> value.IsByRef))
                          (read "FSharpEntity.IsArrayType" (fun () -> value.IsArrayType)); (read "FSharpEntity.HasFSharpModuleSuffix" (fun () -> value.HasFSharpModuleSuffix)) ]
                    optional (writeType 0 scope) (read "FSharpEntity.BaseType" (fun () -> value.BaseType))
                    items (writeType 0 scope) (read "FSharpEntity.DeclaredInterfaces" (fun () -> value.DeclaredInterfaces))
                    if (read "FSharpEntity.IsArrayType" (fun () -> value.IsArrayType)) then number (read "FSharpEntity.ArrayRank" (fun () -> value.ArrayRank))
                    if (read "FSharpEntity.IsDelegate" (fun () -> value.IsDelegate)) then
                        items (fun (name, argumentType) ->
                            optional token name
                            writeType 0 scope argumentType) (read "FSharpEntity.FSharpDelegateSignature.DelegateArguments" (fun () -> value.FSharpDelegateSignature.DelegateArguments))
                        writeType 0 scope (read "FSharpEntity.FSharpDelegateSignature.DelegateReturnType" (fun () -> value.FSharpDelegateSignature.DelegateReturnType))
                    items (field scope) (read "FSharpEntity.FSharpFields" (fun () -> value.FSharpFields))
                    items (unionCase scope) (read "FSharpEntity.UnionCases" (fun () -> value.UnionCases))
                    items (memberShape (not publicView) 0 scope) (read "FSharpEntity.MembersFunctionsAndValues" (fun () -> value.MembersFunctionsAndValues))
                    if publicView then
                        items (entity publicView (depth + 1) scope) (read "FSharpEntity.NestedEntities" (fun () -> value.NestedEntities)))
        let rec implementationDeclaration declaration =
            match declaration with
            | FSharpImplementationFileDeclaration.Entity (value, children) ->
                entity false 0 [] value
                items implementationDeclaration children
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue (value, _, _) -> memberShape true 0 [] value
            | FSharpImplementationFileDeclaration.InitAction _ -> token "initialization"
        token "checked-signature-v5"
        within "public-signature" (fun () ->
            attributes [] (read "FSharpCheckProjectResults.AssemblySignature.Attributes" (fun () -> results.AssemblySignature.Attributes))
            items (entity true 0 []) (read "FSharpCheckProjectResults.AssemblySignature.Entities" (fun () -> results.AssemblySignature.Entities)))
        within "implementation-declarations" (fun () ->
            items (fun (name, declarations) ->
                within name (fun () ->
                    token name
                    items implementationDeclaration declarations)) implementationFiles)
        if failures.Count > 0 then
            failures |> Seq.distinct |> String.concat "\n" |> Error
        else
            buffer.ToString()
            |> Encoding.UTF8.GetBytes
            |> SHA256.HashData
            |> Convert.ToHexString
            |> Ok
    with
    | UnsupportedSignature message -> Error message
    | error -> Error $"assembly [capture]: {error.GetType().Name}: {error.Message}"

let capture results = captureCore None results

let captureWithTrace observe results = captureCore (Some observe) results
