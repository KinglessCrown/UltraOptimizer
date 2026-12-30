using System.Text;
using System.Text.Json.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModContractVerifier;

internal sealed class HotPathRulesManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("targets")]
    public List<HotPathTargetRule> Targets { get; set; } = new();
}

internal sealed class HotPathTargetRule
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("methods")]
    public List<string> Methods { get; set; } = new();

    [JsonPropertyName("allowRules")]
    public List<string>? AllowRules { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

internal sealed record HotPathViolation(
    string TypeName,
    string MethodName,
    string RuleId,
    int IlOffset,
    string Detail);

internal sealed record HotPathMethodReport(
    string TypeName,
    string MethodName,
    bool Found,
    List<HotPathViolation> Violations);

internal static class HotPathAuditor
{
    private static readonly HashSet<string> KnownValueTypes = new(StringComparer.Ordinal)
    {
        "Microsoft.Xna.Framework.Vector2",
        "Microsoft.Xna.Framework.Vector3",
        "Microsoft.Xna.Framework.Vector4",
        "Microsoft.Xna.Framework.Color",
        "Microsoft.Xna.Framework.Rectangle",
        "Microsoft.Xna.Framework.Point",
        "Microsoft.Xna.Framework.Matrix",
        "Microsoft.Xna.Framework.Quaternion",
        "Terraria.DataStructures.Point16",
        "Terraria.DataStructures.DrawData",
        "Terraria.DataStructures.PlayerDrawSet",
        "Terraria.Audio.SoundStyle",
        "Terraria.NPC+HitInfo",
        "Terraria.NPC+HitModifiers",
        "ReLogic.Utilities.SlotId",
        "System.Nullable`1",
        "System.Guid",
        "System.TimeSpan",
        "System.DateTime",
        "System.Span`1",
        "System.ReadOnlySpan`1",
        "System.ValueTuple`2",
        "System.ValueTuple`3",
        "System.ValueTuple`4",
    };

    private static readonly HashSet<string> StringAllocMethods = new(StringComparer.Ordinal)
    {
        "Concat",
        "Format",
        "Join",
        "Replace",
        "Substring",
        "Split",
        "ToLower",
        "ToLowerInvariant",
        "ToUpper",
        "ToUpperInvariant",
    };

    public static List<HotPathMethodReport> AuditAssembly(
        IReadOnlyList<AssemblyDefinition> assemblies,
        HotPathRulesManifest manifest)
    {
        Dictionary<string, TypeDefinition> typesByName = new(StringComparer.Ordinal);
        foreach (AssemblyDefinition asm in assemblies)
        {
            foreach (ModuleDefinition module in asm.Modules)
            {
                foreach (TypeDefinition t in module.Types)
                {
                    IndexTypeRecursive(t, typesByName);
                }
            }
        }

        List<HotPathMethodReport> reports = new();
        foreach (HotPathTargetRule target in manifest.Targets)
        {
            string normType = ContractEvaluator.NormalizeTypeName(target.Type);
            HashSet<string> allowed = target.AllowRules != null
                ? new HashSet<string>(target.AllowRules, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!typesByName.TryGetValue(normType, out TypeDefinition? td))
            {
                foreach (string methodName in target.Methods)
                {
                    reports.Add(new HotPathMethodReport(
                        target.Type,
                        methodName,
                        Found: false,
                        Violations: new List<HotPathViolation>
                        {
                            new(target.Type, methodName, "TARGET_NOT_FOUND", 0, $"Type '{target.Type}' not found in assembly.")
                        }));
                }
                continue;
            }

            foreach (string methodName in target.Methods)
            {
                List<MethodDefinition> matches = td.Methods.Where(m => m.Name == methodName).ToList();
                if (matches.Count == 0)
                {
                    reports.Add(new HotPathMethodReport(
                        target.Type,
                        methodName,
                        Found: false,
                        Violations: new List<HotPathViolation>
                        {
                            new(target.Type, methodName, "TARGET_NOT_FOUND", 0, $"Method '{target.Type}::{methodName}' not found.")
                        }));
                    continue;
                }

                List<HotPathViolation> violations = new();
                foreach (MethodDefinition method in matches)
                {
                    AnalyzeMethod(target.Type, method, typesByName, allowed, violations);
                }

                reports.Add(new HotPathMethodReport(target.Type, methodName, Found: true, Violations: violations));
            }
        }

        return reports;
    }

    private static void AnalyzeMethod(
        string displayType,
        MethodDefinition method,
        Dictionary<string, TypeDefinition> localTypes,
        HashSet<string> allowedRules,
        List<HotPathViolation> violations)
    {
        if (!method.HasBody)
            return;

        // Collect instruction offsets inside cold catch/filter blocks so one-time RecordRuntimeTrip
        // error reporting inside catch handlers never triggers false positives.
        HashSet<int> coldOffsets = CollectCatchHandlerOffsets(method.Body);

        var instructions = method.Body.Instructions;
        for (int i = 0; i < instructions.Count; i++)
        {
            Instruction ins = instructions[i];
            if (coldOffsets.Contains(ins.Offset))
                continue;

            switch (ins.OpCode.Code)
            {
                case Code.Box:
                    if (!allowedRules.Contains("NO_BOX"))
                    {
                        // C# emits `box T` for null checks / virtual calls on `where T : class` generic
                        // parameters, which the CLR JIT elides completely for reference types.
                        if (ins.Operand is GenericParameter gp && gp.HasReferenceTypeConstraint)
                            break;

                        string boxedType = ins.Operand is TypeReference tr ? ContractEvaluator.NormalizeTypeName(tr.FullName) : "?";
                        violations.Add(new HotPathViolation(displayType, method.Name, "NO_BOX", ins.Offset, $"Boxes value type '{boxedType}'"));
                    }
                    break;

                case Code.Newarr:
                    if (!allowedRules.Contains("NO_NEWARR"))
                    {
                        string elemType = ins.Operand is TypeReference tr ? ContractEvaluator.NormalizeTypeName(tr.FullName) : "?";
                        violations.Add(new HotPathViolation(displayType, method.Name, "NO_NEWARR", ins.Offset, $"Allocates array '{elemType}[]'"));
                    }
                    break;

                case Code.Newobj:
                    if (!allowedRules.Contains("NO_HEAP_NEWOBJ") && ins.Operand is MethodReference ctorRef && ctorRef.DeclaringType != null)
                    {
                        string declNorm = ContractEvaluator.NormalizeTypeName(ctorRef.DeclaringType.FullName);
                        string stripped = StripGenericArgs(declNorm);

                        // Skip value types (stack-allocated, zero heap allocation).
                        if (ctorRef.DeclaringType.IsValueType ||
                            KnownValueTypes.Contains(stripped) ||
                            (localTypes.TryGetValue(stripped, out TypeDefinition? localTd) && localTd.IsValueType))
                        {
                            break;
                        }

                        // Skip exception construction immediately before throw.
                        if (stripped.EndsWith("Exception", StringComparison.Ordinal) ||
                            (i + 1 < instructions.Count && instructions[i + 1].OpCode.Code == Code.Throw))
                        {
                            break;
                        }

                        violations.Add(new HotPathViolation(displayType, method.Name, "NO_HEAP_NEWOBJ", ins.Offset, $"Heap allocation 'new {declNorm}(...)'"));
                    }
                    break;

                case Code.Call:
                case Code.Callvirt:
                    if (ins.Operand is MethodReference callRef && callRef.DeclaringType != null)
                    {
                        string declNorm = ContractEvaluator.NormalizeTypeName(callRef.DeclaringType.FullName);
                        string stripped = StripGenericArgs(declNorm);

                        if (!allowedRules.Contains("NO_LINQ") && stripped == "System.Linq.Enumerable")
                        {
                            violations.Add(new HotPathViolation(displayType, method.Name, "NO_LINQ", ins.Offset, $"LINQ call 'Enumerable.{callRef.Name}'"));
                        }
                        else if (!allowedRules.Contains("NO_REFLECTION_INVOKE") && IsForbiddenReflectionCall(stripped, callRef.Name))
                        {
                            violations.Add(new HotPathViolation(displayType, method.Name, "NO_REFLECTION_INVOKE", ins.Offset, $"Reflection call '{stripped}.{callRef.Name}'"));
                        }
                        else if (!allowedRules.Contains("NO_STRING_BUILD") && IsForbiddenStringAlloc(stripped, callRef.Name))
                        {
                            violations.Add(new HotPathViolation(displayType, method.Name, "NO_STRING_BUILD", ins.Offset, $"String allocation '{stripped}.{callRef.Name}'"));
                        }
                    }
                    break;
            }
        }
    }

    internal static HashSet<int> CollectCatchHandlerOffsets(MethodBody body)
    {
        HashSet<int> cold = new();
        if (!body.HasExceptionHandlers)
            return cold;

        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.HandlerType is not (ExceptionHandlerType.Catch or ExceptionHandlerType.Filter))
                continue;

            int start = eh.HandlerStart?.Offset ?? int.MaxValue;
            int end = eh.HandlerEnd?.Offset ?? int.MaxValue;
            foreach (Instruction ins in body.Instructions)
            {
                if (ins.Offset >= start && ins.Offset < end)
                    cold.Add(ins.Offset);
            }
        }

        return cold;
    }

    private static bool IsForbiddenReflectionCall(string declType, string methodName)
    {
        return (declType is "System.Reflection.MethodBase" or "System.Reflection.MethodInfo" && methodName == "Invoke") ||
               (declType == "System.Reflection.FieldInfo" && methodName is "GetValue" or "SetValue") ||
               (declType == "System.Reflection.PropertyInfo" && methodName is "GetValue" or "SetValue") ||
               (declType == "System.Type" && methodName is "GetMethod" or "GetField" or "GetProperty" or "GetType");
    }

    private static bool IsForbiddenStringAlloc(string declType, string methodName)
    {
        if (declType == "System.String" && StringAllocMethods.Contains(methodName))
            return true;
        if (declType == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler")
            return true;
        return false;
    }

    public static string BuildMarkdownReport(List<HotPathMethodReport> reports, string targetLabel)
    {
        StringBuilder sb = new();
        int totalMethods = reports.Count;
        int passedMethods = reports.Count(r => r.Found && r.Violations.Count == 0);
        int totalViolations = reports.Sum(r => r.Violations.Count);

        sb.AppendLine($"## UltraOptimizer Hot-Path IL Guard ({targetLabel})");
        sb.AppendLine();
        sb.AppendLine($"- Guarded hot-path methods: **{passedMethods}/{totalMethods}** clean ({totalViolations} violation(s))");
        sb.AppendLine();

        if (totalViolations > 0)
        {
            sb.AppendLine("| Type | Method | Rule | IL Offset | Detail |");
            sb.AppendLine("| --- | --- | --- | ---: | --- |");
            foreach (HotPathMethodReport r in reports)
            {
                foreach (HotPathViolation v in r.Violations)
                {
                    sb.AppendLine($"| `{v.TypeName}` | `{v.MethodName}` | `{v.RuleId}` | `IL_{v.IlOffset:X4}` | {v.Detail} |");
                }
            }
        }

        return sb.ToString();
    }

    private static void IndexTypeRecursive(TypeDefinition type, Dictionary<string, TypeDefinition> byName)
    {
        string norm = ContractEvaluator.NormalizeTypeName(type.FullName);
        byName[norm] = type;
        if (type.HasNestedTypes)
        {
            foreach (TypeDefinition nested in type.NestedTypes)
                IndexTypeRecursive(nested, byName);
        }
    }

    private static string StripGenericArgs(string name)
    {
        int lt = name.IndexOf('<');
        return lt >= 0 ? name[..lt] : name;
    }
}
