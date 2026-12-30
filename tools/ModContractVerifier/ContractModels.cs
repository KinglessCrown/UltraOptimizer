using System.Text.Json.Serialization;

namespace ModContractVerifier;

internal sealed class ContractManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("mods")]
    public List<ModContract> Mods { get; set; } = new();
}

internal sealed class ModContract
{
    [JsonPropertyName("modName")]
    public string ModName { get; set; } = "";

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("workshopId")]
    public string? WorkshopId { get; set; }

    [JsonPropertyName("githubReleaseRepo")]
    public string? GithubReleaseRepo { get; set; }

    [JsonPropertyName("patches")]
    public List<PatchContract> Patches { get; set; } = new();
}

internal sealed class PatchContract
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("sourceFile")]
    public string SourceFile { get; set; } = "";

    [JsonPropertyName("optional")]
    public bool Optional { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("checks")]
    public List<SymbolCheck>? Checks { get; set; }

    [JsonPropertyName("anyOf")]
    public List<VariantCheck>? AnyOf { get; set; }
}

internal sealed class VariantCheck
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonPropertyName("checks")]
    public List<SymbolCheck> Checks { get; set; } = new();
}

internal sealed class SymbolCheck
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("assembly")]
    public string? Assembly { get; set; }

    [JsonPropertyName("typeScan")]
    public TypeScanCheck? TypeScan { get; set; }

    [JsonPropertyName("methods")]
    public List<MethodCheck>? Methods { get; set; }

    [JsonPropertyName("fields")]
    public List<FieldCheck>? Fields { get; set; }

    [JsonPropertyName("properties")]
    public List<PropertyCheck>? Properties { get; set; }
}

internal sealed class TypeScanCheck
{
    [JsonPropertyName("namespacePrefix")]
    public string? NamespacePrefix { get; set; }

    [JsonPropertyName("baseTypeContains")]
    public string? BaseTypeContains { get; set; }

    [JsonPropertyName("nameContains")]
    public string? NameContains { get; set; }

    [JsonPropertyName("methodName")]
    public string? MethodName { get; set; }

    [JsonPropertyName("paramCount")]
    public int? ParamCount { get; set; }

    [JsonPropertyName("returnType")]
    public string? ReturnType { get; set; }

    [JsonPropertyName("fieldName")]
    public string? FieldName { get; set; }

    [JsonPropertyName("minMatches")]
    public int MinMatches { get; set; } = 1;
}

internal sealed class MethodCheck
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("isStatic")]
    public bool? IsStatic { get; set; }

    [JsonPropertyName("declaredOnly")]
    public bool DeclaredOnly { get; set; }

    [JsonPropertyName("includeNestedTypes")]
    public bool IncludeNestedTypes { get; set; }

    [JsonPropertyName("returnType")]
    public string? ReturnType { get; set; }

    [JsonPropertyName("params")]
    public List<string>? Params { get; set; }

    [JsonPropertyName("paramCount")]
    public int? ParamCount { get; set; }

    [JsonPropertyName("ilOrdered")]
    public bool IlOrdered { get; set; } = true;

    [JsonPropertyName("ilCalls")]
    public List<IlMemberCheck>? IlCalls { get; set; }
}

internal sealed class IlMemberCheck
{
    [JsonPropertyName("opcode")]
    public string Opcode { get; set; } = "anyCall";

    [JsonPropertyName("declaringType")]
    public string? DeclaringType { get; set; }

    [JsonPropertyName("memberName")]
    public string MemberName { get; set; } = "";
}

internal sealed class FieldCheck
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("isStatic")]
    public bool? IsStatic { get; set; }

    [JsonPropertyName("fieldType")]
    public string? FieldType { get; set; }
}

internal sealed class PropertyCheck
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("hasGetter")]
    public bool? HasGetter { get; set; }

    [JsonPropertyName("hasSetter")]
    public bool? HasSetter { get; set; }

    [JsonPropertyName("propertyType")]
    public string? PropertyType { get; set; }
}
