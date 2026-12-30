using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModContractVerifier;

internal sealed record PatchEvaluationResult(
    string PatchId,
    string SourceFile,
    bool Optional,
    bool Passed,
    string? MatchedVariant,
    List<string> Errors);

internal sealed record ModEvaluationResult(
    string ModName,
    string DisplayName,
    string? Version,
    bool Present,
    string? LoadError,
    List<PatchEvaluationResult> Patches);

internal static class ContractEvaluator
{
    public static ModEvaluationResult EvaluateMod(ModContract contract, IReadOnlyList<AssemblyDefinition> assemblies, string? modVersion)
    {
        Dictionary<string, List<TypeDefinition>> typesByName = new(StringComparer.Ordinal);
        List<TypeDefinition> allTypes = new();

        foreach (AssemblyDefinition asm in assemblies)
        {
            foreach (ModuleDefinition module in asm.Modules)
            {
                foreach (TypeDefinition top in module.Types)
                {
                    IndexTypeRecursive(top, typesByName, allTypes);
                }
            }
        }

        List<PatchEvaluationResult> patchResults = new(contract.Patches.Count);
        foreach (PatchContract patch in contract.Patches)
        {
            patchResults.Add(EvaluatePatch(patch, typesByName, allTypes));
        }

        return new ModEvaluationResult(
            contract.ModName,
            string.IsNullOrWhiteSpace(contract.DisplayName) ? contract.ModName : contract.DisplayName,
            modVersion,
            Present: true,
            LoadError: null,
            Patches: patchResults);
    }

    private static void IndexTypeRecursive(
        TypeDefinition type,
        Dictionary<string, List<TypeDefinition>> byName,
        List<TypeDefinition> all)
    {
        all.Add(type);
        string normalized = NormalizeTypeName(type.FullName);
        if (!byName.TryGetValue(normalized, out List<TypeDefinition>? list))
        {
            list = new List<TypeDefinition>();
            byName[normalized] = list;
        }
        list.Add(type);

        if (type.HasNestedTypes)
        {
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                IndexTypeRecursive(nested, byName, all);
            }
        }
    }

    private static PatchEvaluationResult EvaluatePatch(
        PatchContract patch,
        Dictionary<string, List<TypeDefinition>> typesByName,
        List<TypeDefinition> allTypes)
    {
        List<string> errors = new();

        if (patch.Checks != null)
        {
            foreach (SymbolCheck check in patch.Checks)
            {
                EvaluateSymbolCheck(check, typesByName, allTypes, errors);
            }
        }

        string? matchedVariant = null;
        if (patch.AnyOf != null && patch.AnyOf.Count > 0)
        {
            List<string> variantSummaries = new();
            bool anyMatched = false;

            foreach (VariantCheck variant in patch.AnyOf)
            {
                List<string> vErrors = new();
                foreach (SymbolCheck check in variant.Checks)
                {
                    EvaluateSymbolCheck(check, typesByName, allTypes, vErrors);
                }

                if (vErrors.Count == 0)
                {
                    anyMatched = true;
                    matchedVariant = variant.Label;
                    break;
                }

                variantSummaries.Add($"[{variant.Label}: {string.Join("; ", vErrors)}]");
            }

            if (!anyMatched)
            {
                errors.Add("None of the version variants matched: " + string.Join(" | ", variantSummaries));
            }
        }

        return new PatchEvaluationResult(
            patch.Id,
            patch.SourceFile,
            patch.Optional,
            Passed: errors.Count == 0,
            MatchedVariant: matchedVariant,
            Errors: errors);
    }

    private static void EvaluateSymbolCheck(
        SymbolCheck check,
        Dictionary<string, List<TypeDefinition>> typesByName,
        List<TypeDefinition> allTypes,
        List<string> errors)
    {
        if (check.TypeScan != null)
        {
            EvaluateTypeScan(check.TypeScan, check.Assembly, allTypes, errors);
            return;
        }

        if (string.IsNullOrWhiteSpace(check.Type))
        {
            errors.Add("Invalid contract check: neither 'type' nor 'typeScan' was specified.");
            return;
        }

        string targetName = NormalizeTypeName(check.Type);
        TypeDefinition? td = FindType(targetName, check.Assembly, typesByName);
        if (td == null)
        {
            string asmNote = string.IsNullOrWhiteSpace(check.Assembly) ? "" : $" in assembly '{check.Assembly}'";
            errors.Add($"Type '{check.Type}' not found{asmNote}.");
            return;
        }

        if (check.Methods != null)
        {
            foreach (MethodCheck mc in check.Methods)
            {
                EvaluateMethodCheck(td, mc, typesByName, errors);
            }
        }

        if (check.Fields != null)
        {
            foreach (FieldCheck fc in check.Fields)
            {
                EvaluateFieldCheck(td, fc, typesByName, errors);
            }
        }

        if (check.Properties != null)
        {
            foreach (PropertyCheck pc in check.Properties)
            {
                EvaluatePropertyCheck(td, pc, typesByName, errors);
            }
        }
    }

    private static void EvaluateTypeScan(
        TypeScanCheck scan,
        string? assemblyFilter,
        List<TypeDefinition> allTypes,
        List<string> errors)
    {
        int matches = 0;
        foreach (TypeDefinition t in allTypes)
        {
            if (!AssemblyMatches(t, assemblyFilter))
                continue;
            if (t.IsAbstract && !string.IsNullOrEmpty(scan.MethodName))
                continue;

            string normFull = NormalizeTypeName(t.FullName);
            if (!string.IsNullOrEmpty(scan.NamespacePrefix) &&
                !normFull.StartsWith(scan.NamespacePrefix, StringComparison.Ordinal))
                continue;

            if (!string.IsNullOrEmpty(scan.NameContains) &&
                !t.Name.Contains(scan.NameContains, StringComparison.Ordinal))
                continue;

            if (!string.IsNullOrEmpty(scan.BaseTypeContains))
            {
                string? baseName = t.BaseType != null ? NormalizeTypeName(t.BaseType.FullName) : null;
                if (baseName == null || !baseName.Contains(scan.BaseTypeContains, StringComparison.Ordinal))
                    continue;
            }

            if (!string.IsNullOrEmpty(scan.MethodName))
            {
                bool hasMethod = t.Methods.Any(m =>
                    m.Name == scan.MethodName &&
                    (!scan.ParamCount.HasValue || m.Parameters.Count == scan.ParamCount.Value) &&
                    (string.IsNullOrEmpty(scan.ReturnType) || TypeMatches(m.ReturnType, scan.ReturnType)));
                if (!hasMethod)
                    continue;
            }

            if (!string.IsNullOrEmpty(scan.FieldName))
            {
                bool hasField = t.Fields.Any(f => f.Name == scan.FieldName);
                if (!hasField)
                    continue;
            }

            matches++;
        }

        if (matches < scan.MinMatches)
        {
            errors.Add(
                $"TypeScan (ns='{scan.NamespacePrefix ?? "*"}', base~='{scan.BaseTypeContains ?? "*"}', name~='{scan.NameContains ?? "*"}', method='{scan.MethodName ?? "*"}', field='{scan.FieldName ?? "*"}') matched {matches} type(s), expected >= {scan.MinMatches}.");
        }
    }

    private static void EvaluateMethodCheck(
        TypeDefinition startType,
        MethodCheck mc,
        Dictionary<string, List<TypeDefinition>> typesByName,
        List<string> errors)
    {
        List<MethodDefinition> candidates = CollectMethods(startType, mc.Name, mc.DeclaredOnly, mc.IncludeNestedTypes, typesByName);
        if (candidates.Count == 0)
        {
            errors.Add($"Method '{startType.FullName}::{mc.Name}' not found.");
            return;
        }

        List<MethodDefinition> signatureMatches = new();
        foreach (MethodDefinition m in candidates)
        {
            if (mc.IsStatic.HasValue && m.IsStatic != mc.IsStatic.Value)
                continue;

            if (mc.ReturnType != null && !TypeMatches(m.ReturnType, mc.ReturnType))
                continue;

            if (mc.ParamCount.HasValue && m.Parameters.Count != mc.ParamCount.Value)
                continue;

            if (mc.Params != null)
            {
                if (m.Parameters.Count != mc.Params.Count)
                    continue;

                bool allParamsMatch = true;
                for (int i = 0; i < mc.Params.Count; i++)
                {
                    if (!TypeMatches(m.Parameters[i].ParameterType, mc.Params[i]))
                    {
                        allParamsMatch = false;
                        break;
                    }
                }
                if (!allParamsMatch)
                    continue;
            }

            signatureMatches.Add(m);
        }

        if (signatureMatches.Count == 0)
        {
            string actual = string.Join("; ", candidates.Select(FormatMethodSignature));
            string expectedParams = mc.Params != null
                ? "(" + string.Join(", ", mc.Params) + ")"
                : (mc.ParamCount.HasValue ? $"(argc={mc.ParamCount.Value})" : "(*)");
            string expectedRet = mc.ReturnType ?? "*";
            string staticTag = mc.IsStatic.HasValue ? (mc.IsStatic.Value ? "static " : "instance ") : "";
            errors.Add($"Method signature mismatch for '{startType.FullName}::{mc.Name}': expected {staticTag}{expectedRet} {mc.Name}{expectedParams}, found: {actual}");
            return;
        }

        if (mc.IlCalls != null && mc.IlCalls.Count > 0)
        {
            List<string> ilFailures = new();
            bool anyIlMatched = false;
            foreach (MethodDefinition m in signatureMatches)
            {
                string? ilError = CheckIlCalls(m, mc.IlCalls, mc.IlOrdered);
                if (ilError == null)
                {
                    anyIlMatched = true;
                    break;
                }
                ilFailures.Add($"{m.DeclaringType.Name}.{m.Name}: {ilError}");
            }

            if (!anyIlMatched)
            {
                string summary = ilFailures.Count <= 3
                    ? string.Join(" | ", ilFailures)
                    : $"checked {ilFailures.Count} method(s), first failure: {ilFailures[0]}";
                errors.Add($"IL pattern mismatch in '{startType.FullName}::{mc.Name}': {summary}");
            }
        }
    }

    private static string? CheckIlCalls(MethodDefinition method, List<IlMemberCheck> checks, bool ordered)
    {
        if (!method.HasBody)
            return "method has no IL body";

        var instructions = method.Body.Instructions;
        int searchStart = 0;

        foreach (IlMemberCheck check in checks)
        {
            int foundIndex = -1;
            int start = ordered ? searchStart : 0;

            for (int i = start; i < instructions.Count; i++)
            {
                Instruction ins = instructions[i];
                if (!OpcodeMatches(ins.OpCode, check.Opcode))
                    continue;

                if (ins.OpCode.Code == Code.Newarr)
                {
                    if (ins.Operand is not TypeReference tr)
                        continue;
                    string typeNorm = NormalizeTypeName(tr.FullName);
                    string targetType = !string.IsNullOrEmpty(check.DeclaringType) ? check.DeclaringType : check.MemberName;
                    if (!string.IsNullOrEmpty(targetType) &&
                        !typeNorm.Contains(NormalizeTypeName(targetType), StringComparison.Ordinal))
                        continue;

                    foundIndex = i;
                    break;
                }

                if (ins.Operand is not MemberReference mr)
                    continue;
                if (!string.IsNullOrEmpty(check.MemberName) &&
                    !string.Equals(mr.Name, check.MemberName, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(check.DeclaringType))
                {
                    string declName = mr.DeclaringType != null ? NormalizeTypeName(mr.DeclaringType.FullName) : "";
                    if (!declName.Contains(NormalizeTypeName(check.DeclaringType), StringComparison.Ordinal))
                        continue;
                }

                foundIndex = i;
                break;
            }

            if (foundIndex < 0)
            {
                return $"expected {check.Opcode} '{check.DeclaringType ?? "*"}::{check.MemberName}' not found{(ordered && searchStart > 0 ? " in order" : "")}";
            }

            if (ordered)
                searchStart = foundIndex + 1;
        }

        return null;
    }

    private static bool OpcodeMatches(OpCode op, string expected)
    {
        return expected.ToLowerInvariant() switch
        {
            "call" => op.Code == Code.Call,
            "callvirt" => op.Code == Code.Callvirt,
            "newobj" => op.Code == Code.Newobj,
            "newarr" => op.Code == Code.Newarr,
            "anycall" => op.Code is Code.Call or Code.Callvirt or Code.Newobj,
            "ldfld" => op.Code == Code.Ldfld,
            "stfld" => op.Code == Code.Stfld,
            "ldsfld" => op.Code == Code.Ldsfld,
            "stsfld" => op.Code == Code.Stsfld,
            "anyfield" => op.Code is Code.Ldfld or Code.Stfld or Code.Ldsfld or Code.Stsfld or Code.Ldflda or Code.Ldsflda,
            "any" => true,
            _ => string.Equals(op.Name, expected, StringComparison.OrdinalIgnoreCase),
        };
    }

    private static void EvaluateFieldCheck(
        TypeDefinition startType,
        FieldCheck fc,
        Dictionary<string, List<TypeDefinition>> typesByName,
        List<string> errors)
    {
        FieldDefinition? found = FindField(startType, fc.Name, typesByName);
        if (found == null)
        {
            errors.Add($"Field '{startType.FullName}.{fc.Name}' not found.");
            return;
        }

        if (fc.IsStatic.HasValue && found.IsStatic != fc.IsStatic.Value)
        {
            errors.Add($"Field '{startType.FullName}.{fc.Name}' static mismatch: expected isStatic={fc.IsStatic.Value}, found isStatic={found.IsStatic}.");
        }

        if (fc.FieldType != null && !TypeMatches(found.FieldType, fc.FieldType))
        {
            errors.Add($"Field '{startType.FullName}.{fc.Name}' type mismatch: expected '{fc.FieldType}', found '{NormalizeTypeName(found.FieldType.FullName)}'.");
        }
    }

    private static void EvaluatePropertyCheck(
        TypeDefinition startType,
        PropertyCheck pc,
        Dictionary<string, List<TypeDefinition>> typesByName,
        List<string> errors)
    {
        PropertyDefinition? found = FindProperty(startType, pc.Name, typesByName);
        if (found == null)
        {
            errors.Add($"Property '{startType.FullName}.{pc.Name}' not found.");
            return;
        }

        if (pc.HasGetter.HasValue && (found.GetMethod != null) != pc.HasGetter.Value)
        {
            errors.Add($"Property '{startType.FullName}.{pc.Name}' getter mismatch: expected hasGetter={pc.HasGetter.Value}.");
        }

        if (pc.HasSetter.HasValue && (found.SetMethod != null) != pc.HasSetter.Value)
        {
            errors.Add($"Property '{startType.FullName}.{pc.Name}' setter mismatch: expected hasSetter={pc.HasSetter.Value}.");
        }

        if (pc.PropertyType != null && !TypeMatches(found.PropertyType, pc.PropertyType))
        {
            errors.Add($"Property '{startType.FullName}.{pc.Name}' type mismatch: expected '{pc.PropertyType}', found '{NormalizeTypeName(found.PropertyType.FullName)}'.");
        }
    }

    private static TypeDefinition? FindType(
        string normalizedName,
        string? assemblyFilter,
        Dictionary<string, List<TypeDefinition>> typesByName)
    {
        if (!typesByName.TryGetValue(normalizedName, out List<TypeDefinition>? list))
            return null;

        foreach (TypeDefinition t in list)
        {
            if (AssemblyMatches(t, assemblyFilter))
                return t;
        }

        return null;
    }

    private static bool AssemblyMatches(TypeDefinition type, string? assemblyFilter)
    {
        if (string.IsNullOrWhiteSpace(assemblyFilter))
            return true;
        string asmName = type.Module.Assembly.Name.Name;
        return string.Equals(asmName, assemblyFilter, StringComparison.OrdinalIgnoreCase);
    }

    private static List<MethodDefinition> CollectMethods(
        TypeDefinition startType,
        string methodName,
        bool declaredOnly,
        bool includeNestedTypes,
        Dictionary<string, List<TypeDefinition>> typesByName)
    {
        List<MethodDefinition> results = new();
        bool wildcard = methodName == "*";
        TypeDefinition? current = startType;
        HashSet<string> visited = new(StringComparer.Ordinal);

        while (current != null && visited.Add(NormalizeTypeName(current.FullName)))
        {
            foreach (MethodDefinition m in current.Methods)
            {
                if (wildcard || m.Name == methodName)
                    results.Add(m);
            }

            if (declaredOnly || current.BaseType == null)
                break;

            string baseName = StripGenericArgs(NormalizeTypeName(current.BaseType.FullName));
            current = FindType(baseName, assemblyFilter: null, typesByName);
        }

        if (includeNestedTypes)
        {
            CollectNestedMethods(startType, methodName, wildcard, results);
        }

        return results;
    }

    private static void CollectNestedMethods(
        TypeDefinition parent,
        string methodName,
        bool wildcard,
        List<MethodDefinition> results)
    {
        if (!parent.HasNestedTypes)
            return;

        foreach (TypeDefinition nested in parent.NestedTypes)
        {
            foreach (MethodDefinition m in nested.Methods)
            {
                if (wildcard || m.Name == methodName)
                    results.Add(m);
            }
            CollectNestedMethods(nested, methodName, wildcard, results);
        }
    }

    private static FieldDefinition? FindField(
        TypeDefinition startType,
        string fieldName,
        Dictionary<string, List<TypeDefinition>> typesByName)
    {
        TypeDefinition? current = startType;
        HashSet<string> visited = new(StringComparer.Ordinal);

        while (current != null && visited.Add(NormalizeTypeName(current.FullName)))
        {
            foreach (FieldDefinition f in current.Fields)
            {
                if (f.Name == fieldName)
                    return f;
            }

            if (current.BaseType == null)
                break;

            string baseName = StripGenericArgs(NormalizeTypeName(current.BaseType.FullName));
            current = FindType(baseName, assemblyFilter: null, typesByName);
        }

        return null;
    }

    private static PropertyDefinition? FindProperty(
        TypeDefinition startType,
        string propName,
        Dictionary<string, List<TypeDefinition>> typesByName)
    {
        TypeDefinition? current = startType;
        HashSet<string> visited = new(StringComparer.Ordinal);

        while (current != null && visited.Add(NormalizeTypeName(current.FullName)))
        {
            foreach (PropertyDefinition p in current.Properties)
            {
                if (p.Name == propName)
                    return p;
            }

            if (current.BaseType == null)
                break;

            string baseName = StripGenericArgs(NormalizeTypeName(current.BaseType.FullName));
            current = FindType(baseName, assemblyFilter: null, typesByName);
        }

        return null;
    }

    internal static bool TypeMatches(TypeReference actual, string expectedPattern)
    {
        if (expectedPattern == "*")
            return true;

        string actualNorm = NormalizeTypeName(actual.FullName);
        string expectedNorm = NormalizeTypeName(expectedPattern);

        if (string.Equals(actualNorm, expectedNorm, StringComparison.Ordinal))
            return true;

        // Allow matching open generic definition name when expected omits generic args, e.g. System.Collections.Generic.List`1
        if (expectedNorm.EndsWith("`1", StringComparison.Ordinal) ||
            expectedNorm.EndsWith("`2", StringComparison.Ordinal) ||
            expectedNorm.EndsWith("`3", StringComparison.Ordinal))
        {
            if (StripGenericArgs(actualNorm) == expectedNorm)
                return true;
        }

        // Support prefix wildcard e.g. "*SpriteBatch" or suffix wildcard e.g. "System.Collections.Generic.List`1*"
        if (expectedNorm.StartsWith("*", StringComparison.Ordinal) && expectedNorm.Length > 1)
        {
            return actualNorm.EndsWith(expectedNorm[1..], StringComparison.Ordinal);
        }
        if (expectedNorm.EndsWith("*", StringComparison.Ordinal) && expectedNorm.Length > 1)
        {
            return actualNorm.StartsWith(expectedNorm[..^1], StringComparison.Ordinal);
        }

        return false;
    }

    internal static string NormalizeTypeName(string name)
    {
        return name.Replace('/', '+').Replace(", ", ",");
    }

    private static string StripGenericArgs(string name)
    {
        int lt = name.IndexOf('<');
        return lt >= 0 ? name[..lt] : name;
    }

    private static string FormatMethodSignature(MethodDefinition m)
    {
        string staticTag = m.IsStatic ? "static " : "instance ";
        string p = string.Join(", ", m.Parameters.Select(x =>
            string.IsNullOrEmpty(x.Name)
                ? NormalizeTypeName(x.ParameterType.FullName)
                : $"{NormalizeTypeName(x.ParameterType.FullName)} {x.Name}"));
        return $"{staticTag}{NormalizeTypeName(m.ReturnType.FullName)} {m.Name}({p})";
    }
}
